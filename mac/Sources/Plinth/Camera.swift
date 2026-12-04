import Foundation
import Network

/// Tablet as a webcam: relays the tablet's MJPEG camera stream to apps on this Mac.
///
/// The tablet app serves its camera on a local socket that only adb may open; ADBBridge forwards it to
/// 127.0.0.1:<camera.port> while the feature is on. This class re-serves it at http://127.0.0.1:8787/camera.mjpg
/// (and /camera.jpg for a single picture), loopback only — it is never offered to the network, even when
/// tablets on Wi-Fi are allowed. The tablet's camera runs only while something here is reading the stream.
final class CameraProxy {
    static let shared = CameraProxy()
    static let socketName = "plinth_camera"
    static var port: Int { ConfigStore.shared.int("camera.port", 8788) }

    private let lock = NSLock()
    private var streams = 0
    private let queue = DispatchQueue(label: "plinth.camera")

    /// True while any app on the Mac is reading the camera stream.
    var active: Bool { lock.lock(); defer { lock.unlock() }; return streams > 0 }
    var streamCount: Int { lock.lock(); defer { lock.unlock() }; return streams }

    // MARK: Status (for the manager)

    /// The tablet's own report: permission, cameras, whether it's streaming, last error.
    func tabletStatus() -> [String: Any]? {
        guard let url = URL(string: "http://127.0.0.1:\(CameraProxy.port)/status") else { return nil }
        var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 2)
        req.setValue("close", forHTTPHeaderField: "Connection")
        let sem = DispatchSemaphore(value: 0)
        var out: [String: Any]?
        URLSession.shared.dataTask(with: req) { d, _, _ in
            if let d { out = try? JSONSerialization.jsonObject(with: d) as? [String: Any] }
            sem.signal()
        }.resume()
        _ = sem.wait(timeout: .now() + 2.5)
        return out
    }

    var status: [String: Any] {
        let enabled = ConfigStore.shared.bool("camera.enabled", false)
        let forwarded = ADBBridge.shared.cameraForwarded
        let tablet = enabled && forwarded ? tabletStatus() : nil
        return [
            "enabled": enabled,
            "forwarded": forwarded,
            "tablet": tablet ?? NSNull(),
            "streams": streamCount,
            "url": "http://127.0.0.1:\(ConfigStore.shared.int("port", 8787))/camera.mjpg",
            "page": "http://127.0.0.1:\(ConfigStore.shared.int("port", 8787))/camera/",
        ]
    }

    // MARK: Relay

    /// HTTPServer stream hook: /camera.mjpg and /camera.jpg.
    func handle(_ req: HTTPRequest, _ client: NWConnection) -> Bool {
        guard req.method == "GET", req.path == "/camera.mjpg" || req.path == "/camera.jpg" else { return false }
        guard req.isLoopback else {
            respond(client, 403, "The tablet camera is only available to apps on this Mac.")
            return true
        }
        guard ConfigStore.shared.bool("camera.enabled", false) else {
            respond(client, 503, "The tablet camera is turned off. Turn it on in Matchbox Dashboard › Camera.")
            return true
        }
        guard ADBBridge.shared.cameraForwarded else {
            respond(client, 503, "No tablet connected over USB. The camera works over the USB cable only.")
            return true
        }

        // Settings come from the manager; a URL can override them (e.g. /camera.mjpg?facing=back&size=640x480).
        let c = ConfigStore.shared
        func pick(_ k: String, _ def: String) -> String {
            let v = req.query[k] ?? ""
            return v.range(of: "^[A-Za-z0-9x]{1,12}$", options: .regularExpression) != nil ? v : def
        }
        let q = "facing=\(pick("facing", c.string("camera.facing", "front")))&size=\(pick("size", c.string("camera.size", "1280x720")))"
            + "&fps=\(pick("fps", String(c.int("camera.fps", 15))))&quality=\(pick("quality", String(c.int("camera.quality", 75))))"
        let path = req.path == "/camera.jpg" ? "/snapshot.jpg" : "/camera.mjpg"

        guard let port = NWEndpoint.Port(rawValue: UInt16(clamping: CameraProxy.port)) else { respond(client, 500, "Bad camera port"); return true }
        let up = NWConnection(host: .ipv4(.loopback), port: port, using: .tcp)
        var closed = false, gotData = false
        lock.lock(); streams += 1; lock.unlock()

        func close(_ why: String? = nil) {
            guard !closed else { return }
            closed = true
            lock.lock(); streams -= 1; lock.unlock()
            up.cancel()
            if let why, !gotData { respond(client, 503, why) } else { client.cancel() }
        }
        let unreachable = "Couldn’t reach the tablet’s camera. Make sure the display app (version 1.5 or later) is open on the tablet — "
            + "click Install App on Tablet in the manager if it needs updating."

        func pump() {
            up.receive(minimumIncompleteLength: 1, maximumLength: 512 * 1024) { [weak self] data, _, done, err in
                guard self != nil, !closed else { return }
                if let data, !data.isEmpty {
                    gotData = true
                    // Wait for the client to take each chunk before reading more, so a slow viewer can't pile up memory.
                    client.send(content: data, completion: .contentProcessed { e in
                        self?.queue.async { if e != nil { close() } else if done { close() } else { pump() } }
                    })
                } else if done || err != nil {
                    close(unreachable)
                } else {
                    pump()
                }
            }
        }
        // The viewer going away (OBS source hidden, preview closed) ends the stream and lets the camera power down.
        func watchClient() {
            client.receive(minimumIncompleteLength: 1, maximumLength: 4096) { [weak self] _, _, done, err in
                self?.queue.async { if done || err != nil { close() } else if !closed { watchClient() } }
            }
        }

        up.stateUpdateHandler = { [weak self] st in
            guard let self else { return }
            switch st {
            case .ready:
                let head = "GET \(path)?\(q) HTTP/1.0\r\nHost: plinth\r\nConnection: close\r\n\r\n"
                up.send(content: Data(head.utf8), completion: .contentProcessed { _ in })
                pump()
                watchClient()
            case .failed, .waiting:
                self.queue.async { close(unreachable) }
            default: break
            }
        }
        up.start(queue: queue)
        return true
    }

    private func respond(_ c: NWConnection, _ status: Int, _ text: String) {
        let body = Data(text.utf8)
        let reason = status == 403 ? "Forbidden" : status == 500 ? "Internal Server Error" : "Service Unavailable"
        let head = "HTTP/1.1 \(status) \(reason)\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: \(body.count)\r\n"
            + "Cache-Control: no-store\r\nConnection: close\r\n\r\n"
        var out = Data(head.utf8); out.append(body)
        c.send(content: out, completion: .contentProcessed { _ in c.cancel() })
    }
}
