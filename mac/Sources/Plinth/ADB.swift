import Foundation

/// Watches for USB-connected Android devices and sets up `adb reverse` so the tablet
/// can reach this Mac at http://127.0.0.1:<port> over the cable — no Wi-Fi involved.
final class ADBBridge {
    static let shared = ADBBridge()
    static let package = "com.plinth.display"
    static let activity = "com.plinth.display/.MainActivity"

    struct Device {
        var serial: String
        var state: String
        var model: String
        var reversed: Bool
        var appInstalled: Bool?
        var lastMessage: String?
        /// adb transport the forward was created on. A new id means the adb server restarted or the
        /// cable was replugged, and any forward the tablet still lists is dead.
        var forwardedOn: String = ""
        /// adb's transport id. Commands go by transport rather than serial: after hours on some USB hubs macOS
        /// loses the device's serial string and adb lists it as "(no serial number)", which -s can't address.
        var transport: String = ""
    }

    private let queue = DispatchQueue(label: "plinth.adb")
    private let lock = NSLock()
    private var devices: [String: Device] = [:]
    private var timer: DispatchSourceTimer?
    private(set) var adbPath: String?
    var onChange: (() -> Void)?

    func start() {
        let t = DispatchSource.makeTimerSource(queue: queue)
        t.schedule(deadline: .now() + 0.5, repeating: 4.0)
        t.setEventHandler { [weak self] in self?.poll() }
        t.resume()
        timer = t
    }

    func locateADB() -> String? {
        var candidates: [String] = []
        let custom = ConfigStore.shared.string("adb.path", "")
        if !custom.isEmpty { candidates.append((custom as NSString).expandingTildeInPath) }
        let home = FileManager.default.homeDirectoryForCurrentUser.path
        candidates += ["/opt/homebrew/bin/adb", "/usr/local/bin/adb",
                       "\(home)/Library/Android/sdk/platform-tools/adb",
                       Bundle.main.resourceURL?.appendingPathComponent("adb").path ?? ""]
        return candidates.first { !$0.isEmpty && FileManager.default.isExecutableFile(atPath: $0) }
    }

    var status: [String: Any] {
        lock.lock(); defer { lock.unlock() }
        return [
            "tabletSeenAgo": everPolled ? Date().timeIntervalSince(lastTabletPoll) : NSNull(),
            "adbPath": adbPath ?? NSNull(),
            "devices": devices.values.sorted { $0.serial < $1.serial }.map {
                ["serial": $0.serial, "state": $0.state, "model": $0.model, "reversed": $0.reversed, "fire": ADBBridge.isFire($0), "eligible": ADBBridge.eligible($0),
                 "appInstalled": $0.appInstalled ?? NSNull(), "message": $0.lastMessage ?? NSNull()] as [String: Any]
            },
        ]
    }

    /// Amazon Fire tablets report model codes starting with "KF" (12th-gen Fire 7 = KFQUWI).
    static func isFire(_ d: Device) -> Bool { d.model.uppercased().hasPrefix("KF") }

    /// Which devices get set up: Fire tablets automatically, any other Android device once it's picked in the
    /// manager ("adb.allowed"), or everything with "adb.anyDevice". Other Android gear on this Mac
    /// (TV boxes, phones) is left alone.
    static func eligible(_ d: Device) -> Bool {
        if isFire(d) || ConfigStore.shared.bool("adb.anyDevice", false) { return true }
        return (ConfigStore.shared.value("adb.allowed") as? [Any] ?? []).contains { ($0 as? String) == d.serial }
    }

    private func targets() -> [Device] {
        lock.lock(); defer { lock.unlock() }
        return devices.values.filter { $0.state == "device" && ADBBridge.eligible($0) }
    }

    var connectedSummary: String {
        lock.lock(); defer { lock.unlock() }
        let ready = devices.values.filter { $0.state == "device" && $0.reversed && ADBBridge.eligible($0) }
        if let d = ready.first { return "USB: \(ADBBridge.friendlyModel(d.model)) connected" }
        if devices.values.contains(where: { $0.state == "unauthorized" }) { return "USB: tap “Allow” on the tablet" }
        if adbPath == nil { return "USB: adb not installed" }
        return "USB: no tablet"
    }

    static func friendlyModel(_ m: String) -> String {
        switch m {
        case "KFQUWI": return "Fire 7 (12th gen)"
        case "KFMUWI": return "Fire 7 (9th gen)"
        default: return m.isEmpty ? "Tablet" : m.replacingOccurrences(of: "_", with: " ")
        }
    }

    @discardableResult
    private func adb(_ args: [String], timeout: TimeInterval = 10) -> Shell.Result {
        guard let p = adbPath else { return Shell.Result(status: -1, stdout: "", stderr: "adb not found") }
        return Shell.run(p, args, timeout: timeout)
    }

    private var pollCount = 0
    private var serialByTransport: [String: String] = [:]

    /// One line of `adb devices -l`: "<serial> <state> usb:… product:… model:… transport_id:N". The serial can
    /// be "(no serial number)" (or contain spaces), so the state is found by name rather than by position.
    static func parseDeviceLine(_ line: String) -> (serial: String, state: String, model: String, transport: String)? {
        let states: Set<String> = ["device", "unauthorized", "offline", "authorizing", "connecting", "recovery", "sideload",
                                   "bootloader", "rescue", "host", "unknown"]
        let parts = line.split(separator: " ", omittingEmptySubsequences: true).map(String.init)
        guard parts.count >= 2, let i = parts.indices.dropFirst().first(where: { states.contains(parts[$0]) }) else { return nil }
        var serial = parts[..<i].joined(separator: " ")
        if serial == "(no serial number)" || serial.allSatisfy({ $0 == "?" }) { serial = "" }
        let model = parts.first { $0.hasPrefix("model:") }.map { String($0.dropFirst(6)) } ?? ""
        let transport = parts.first { $0.hasPrefix("transport_id:") }.map { String($0.dropFirst(13)) } ?? ""
        return (serial, parts[i], model, transport)
    }
    private var lastTabletPoll = Date()
    private var lastRepair = Date.distantPast
    private var offlineSince: Date?
    private var mdnsApplied: Bool?
    private var lastReconnect = Date.distantPast
    private var everPolled = false
    func tabletPolled() { lock.lock(); lastTabletPoll = Date(); everPolled = true; lock.unlock() }
    /// Seconds since the tablet app last fetched data (nil if never since launch).
    var tabletSeenAgo: Double? { lock.lock(); defer { lock.unlock() }; return everPolled ? Date().timeIntervalSince(lastTabletPoll) : nil }

    private func poll() {
        pollCount += 1
        adbPath = locateADB()
        // adb 37 can crash (SIGABRT in its Rust mDNS code) on some networks while it browses for Wi-Fi debugging
        // devices, taking the USB forward down with it; a tablet asleep at the time could come back "offline".
        // Unless the user wants wireless auto-connect, the adb server this app starts runs without mDNS.
        let mdns = ConfigStore.shared.bool("adb.mdns", false)
        if mdns != mdnsApplied {
            mdnsApplied = mdns
            if mdns { unsetenv("ADB_MDNS") } else { setenv("ADB_MDNS", "0", 1) }
        }
        guard adbPath != nil, ConfigStore.shared.bool("adb.autoReverse", true) else {
            lock.lock(); let changed = !devices.isEmpty; devices = [:]; lock.unlock()
            if changed { onChange?() }
            return
        }
        let port = ConfigStore.shared.int("port", 8787)
        var out = adb(["devices", "-l"]).stdout
        // A tablet that slept with the cable in can come back with its adb link stuck "offline", which leaves the
        // USB forward dead until it's replugged. After 30 s offline, ask adb to reconnect it (at most once a minute).
        if out.split(separator: "\n").dropFirst().contains(where: { $0.contains(" offline") || $0.contains("\toffline") }) {
            if offlineSince == nil { offlineSince = Date() }
            if let since = offlineSince, Date().timeIntervalSince(since) > 30, Date().timeIntervalSince(lastReconnect) > 60 {
                lastReconnect = Date()
                adb(["reconnect", "offline"])
                out = adb(["devices", "-l"]).stdout
            }
        } else { offlineSince = nil }
        var seen: [String: Device] = [:]
        var justConnected = false
        for line in out.split(separator: "\n").dropFirst() {
            guard let e = ADBBridge.parseDeviceLine(String(line)) else { continue }
            let state = e.state, model = e.model, transport = e.transport
            // A device whose serial went missing is identified by the serial Android reports for itself, so it
            // keeps its settings (chosen device, screen state) and the forward is rebuilt on its transport.
            var serial = e.serial
            if serial.isEmpty {
                guard state == "device", !transport.isEmpty else { continue }
                if let known = serialByTransport[transport] { serial = known }
                else {
                    let own = adb(["-t", transport, "shell", "getprop", "ro.serialno"]).stdout.trimmingCharacters(in: .whitespacesAndNewlines)
                    serial = own.isEmpty ? "transport-\(transport)" : own
                    serialByTransport[transport] = serial
                }
            }
            lock.lock(); let prev = devices[serial]; lock.unlock()
            var d = prev ?? Device(serial: serial, state: state, model: model, reversed: false)
            d.state = state
            d.transport = transport
            if !model.isEmpty { d.model = model }
            if state == "device" && !ADBBridge.eligible(d) {
                d.reversed = false
                d.lastMessage = "Not set up: choose Use This Device in the manager"
            } else if state == "device" {
                let list = adb(["-t", d.transport, "reverse", "--list"]).stdout
                let want = "tcp:\(port) tcp:\(port)"
                if list.contains(want) && d.forwardedOn == transport {
                    d.reversed = true
                } else {
                    // (Re)create the forward: either it's missing, or it's left over from an earlier adb
                    // server and silently goes nowhere.
                    adb(["-t", d.transport, "reverse", "--remove", "tcp:\(port)"])
                    let r = adb(["-t", d.transport, "reverse", "tcp:\(port)", "tcp:\(port)"])
                    d.reversed = r.status == 0
                    d.forwardedOn = r.status == 0 ? transport : ""
                    d.lastMessage = r.status == 0 ? "Port \(port) forwarded over USB" : r.stderr
                }
                if d.appInstalled == nil || prev?.state != "device" {
                    let pm = adb(["-t", d.transport, "shell", "pm", "path", ADBBridge.package]).stdout
                    d.appInstalled = pm.contains("package:")
                    if d.appInstalled == true { justConnected = true }   // bring an older tablet app up to date
                    // Just plugged in (or just authorized) — bring the display up.
                    if d.appInstalled == true, ConfigStore.shared.bool("adb.autoLaunch", true) {
                        adb(["-t", d.transport, "shell", "am", "start", "-n", ADBBridge.activity])
                    }
                }
                // Every ~12 s: if the display process was killed (crash, low memory, WebView update), bring it back.
                // Pressing Home doesn't kill the process, so you can still leave the display on purpose.
                // Never while the tablet's screen is off: the display shows over the lock screen, so Android still
                // calls it "in front" when the tablet is locked, and a locked, sleeping tablet stops polling. Restarting
                // it then (it used to, every 3 minutes) left it on a cached page saying "Can't reach the Mac".
                if pollCount % 3 == 0, d.appInstalled == true, prev?.state == "device", !screenOff.contains(serial),
                   ConfigStore.shared.bool("adb.autoLaunch", true), !panelOff(d) {
                    let pid = adb(["-t", d.transport, "shell", "pidof", ADBBridge.package]).stdout.trimmingCharacters(in: .whitespacesAndNewlines)
                    lock.lock(); let silent = Date().timeIntervalSince(lastTabletPoll); lock.unlock()
                    if pid.isEmpty {
                        adb(["-t", d.transport, "shell", "am", "start", "-n", ADBBridge.activity])
                        d.lastMessage = "Relaunched the display"
                    } else if silent > 60, Date().timeIntervalSince(lastRepair) > 180,
                              adb(["-t", d.transport, "shell", "dumpsys", "activity", "activities"]).stdout
                                .split(separator: "\n").contains(where: { $0.contains("ResumedActivity") && $0.contains(ADBBridge.package) }) {
                        // (Only when the display is in front — if you pressed Home, it's left alone.)
                        // Running but hasn't fetched data for a minute: the USB forward or the page is wedged.
                        // Rebuild the forward and restart the display cleanly.
                        lastRepair = Date()
                        adb(["-t", d.transport, "reverse", "--remove", "tcp:\(port)"])
                        adb(["-t", d.transport, "reverse", "tcp:\(port)", "tcp:\(port)"])
                        d.forwardedOn = transport
                        adb(["-t", d.transport, "shell", "am", "force-stop", ADBBridge.package])
                        adb(["-t", d.transport, "shell", "am", "start", "-n", ADBBridge.activity])
                        d.lastMessage = "Restarted the display (it had stopped updating)"
                        lock.lock(); lastTabletPoll = Date(); lock.unlock()   // give it a minute before trying again
                    }
                }
            } else {
                d.reversed = false
            }
            if state != "device" { screenOff.remove(serial); cameraGranted.remove(serial) }
            seen[serial] = d
        }
        if justConnected { updateOutdatedTablets() }
        syncCamera(seen.values.filter { $0.state == "device" && $0.appInstalled == true && ADBBridge.eligible($0) })
        lock.lock()
        let changed = Set(seen.keys) != Set(devices.keys)
            || seen.contains { devices[$0.key]?.state != $0.value.state || devices[$0.key]?.reversed != $0.value.reversed }
        devices = seen
        lock.unlock()
        if changed { onChange?() }
    }

    // MARK: Tablet camera

    /// Transport the camera forward (Mac 127.0.0.1:<camera.port> → tablet camera socket) was made on; empty = none.
    private var cameraTransport = ""
    private var cameraGranted = Set<String>()
    var cameraForwarded: Bool { lock.lock(); defer { lock.unlock() }; return !cameraTransport.isEmpty }

    /// While the camera feature is on, keeps a forward to the first tablet's camera socket and makes sure the app
    /// may use the camera. Turned off, the forward is removed (the permission is left alone: revoking it would
    /// kill the display app).
    private func syncCamera(_ ready: [Device]) {
        let port = CameraProxy.port
        let spec = "tcp:\(port)"
        let target = "localabstract:\(CameraProxy.socketName)"
        lock.lock(); let current = cameraTransport; lock.unlock()
        guard ConfigStore.shared.bool("camera.enabled", false), let d = ready.sorted(by: { $0.serial < $1.serial }).first else {
            if !current.isEmpty {
                adb(["forward", "--remove", spec])
                lock.lock(); cameraTransport = ""; lock.unlock()
            }
            return
        }
        if !cameraGranted.contains(d.serial) {
            let r = adb(["-t", d.transport, "shell", "pm", "grant", ADBBridge.package, "android.permission.CAMERA"])
            if r.status == 0 { cameraGranted.insert(d.serial) }
        }
        let list = adb(["forward", "--list"]).stdout
        if current != d.transport || !list.split(separator: "\n").contains(where: { $0.hasSuffix("\(spec) \(target)") }) {
            let r = adb(["-t", d.transport, "forward", spec, target])
            lock.lock(); cameraTransport = r.status == 0 ? d.transport : ""; lock.unlock()
            if r.status != 0 { NSLog("camera forward failed: \(r.stderr)") }
        }
    }

    // MARK: Screen off / on (screen timeout options)

    /// Tablets whose screen this Mac switched off. Only these are woken again, and the watchdog leaves them alone.
    private var screenOff = Set<String>()

    private func panelOff(_ d: Device) -> Bool {
        adb(["-t", d.transport, "shell", "dumpsys", "power"]).stdout.contains("Display Power: state=OFF")
    }

    private func displayInFront(_ d: Device) -> Bool {
        adb(["-t", d.transport, "shell", "dumpsys", "activity", "activities"]).stdout
            .split(separator: "\n").contains { $0.contains("ResumedActivity") && $0.contains(ADBBridge.package) }
    }

    /// Off: the tablet released its keep-awake and asked; over USB the screen goes dark right away instead of
    /// waiting for the tablet's own timeout. On: wakes tablets this Mac turned off (the screen saver ended).
    /// `force`: also wake a tablet this Mac didn't switch off, if its screen is off with the display in front
    /// (switching to Always On, e.g. after this app restarted while the tablet was asleep).
    func setScreen(on: Bool, fromTablet: Bool = false, force: Bool = false) {
        queue.async { [weak self] in
            guard let self, self.adbPath != nil else { return }
            for d in self.targets() {
                if on {
                    let ours = self.screenOff.remove(d.serial) != nil
                    guard !fromTablet, ours || (force && self.panelOff(d) && self.displayInFront(d)) else { continue }
                    self.adb(["-t", d.transport, "shell", "input", "keyevent", "KEYCODE_WAKEUP"])
                    // Waking brings up the tablet's lock screen; dismiss it (works when there's no PIN or password).
                    self.adb(["-t", d.transport, "shell", "wm", "dismiss-keyguard"])
                    self.adb(["-t", d.transport, "shell", "am", "start", "-n", ADBBridge.activity])
                } else if CameraProxy.shared.active {
                    continue   // the tablet is being used as a webcam: leave its screen (and camera) on
                } else if !self.screenOff.contains(d.serial), self.displayInFront(d) {
                    self.adb(["-t", d.transport, "shell", "input", "keyevent", "KEYCODE_SLEEP"])
                    self.screenOff.insert(d.serial)
                }
            }
        }
    }

    /// Installs the bundled tablet APK on every connected device.
    func installApp(completion: @escaping (String) -> Void) {
        queue.async { [weak self] in
            guard let self else { return }
            guard let apk = Bundle.main.url(forResource: "MatchboxDashboard", withExtension: "apk")?.path
                    ?? AppPaths.devAPK else { return completion("Tablet APK not bundled with this build.") }
            self.adbPath = self.locateADB()
            guard self.adbPath != nil else { return completion("adb not found — install with: brew install android-platform-tools") }
            let targets = self.targets()
            if targets.isEmpty { return completion("No authorized tablet connected over USB.") }
            var msgs: [String] = []
            for d in targets {
                let r = self.adb(["-t", d.transport, "install", "-r", apk], timeout: 120)
                let ok = r.stdout.contains("Success")
                msgs.append("\(ADBBridge.friendlyModel(d.model)): \(ok ? "installed" : (r.stderr.isEmpty ? r.stdout : r.stderr))")
                if ok {
                    self.lock.lock(); self.devices[d.serial]?.appInstalled = true; self.lock.unlock()
                    // Lets the display relaunch itself after a reboot (background activity start).
                    self.adb(["-t", d.transport, "shell", "appops", "set", ADBBridge.package, "SYSTEM_ALERT_WINDOW", "allow"])
                    self.adb(["-t", d.transport, "shell", "am", "start", "-n", ADBBridge.activity])
                }
            }
            completion(msgs.joined(separator: "\n"))
        }
    }

    /// After the Mac app updates itself: reinstall the bundled tablet app on USB tablets running an older one.
    func updateOutdatedTablets() {
        guard let want = Updater.bundledTabletVersion else { return }
        queue.async { [weak self] in
            guard let self, self.adbPath != nil else { return }
            let old = self.targets().filter { d in
                let out = self.adb(["-t", d.transport, "shell", "dumpsys", "package", ADBBridge.package]).stdout
                guard let line = out.split(separator: "\n").first(where: { $0.contains("versionName=") }) else { return false }
                let have = String(line.split(separator: "=").last ?? "").trimmingCharacters(in: .whitespaces)
                return Updater.isNewer(want, than: have)
            }
            if !old.isEmpty { self.installApp { msg in NSLog("Tablet app update: \(msg)") } }
        }
    }

    func launchApp() {
        queue.async { [weak self] in
            guard let self else { return }
            for d in self.targets() { self.adb(["-t", d.transport, "shell", "am", "start", "-n", ADBBridge.activity]) }
        }
    }
}
