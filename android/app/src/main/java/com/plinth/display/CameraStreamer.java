package com.plinth.display;

import android.content.Context;
import android.graphics.ImageFormat;
import android.graphics.Rect;
import android.graphics.YuvImage;
import android.hardware.camera2.CameraAccessException;
import android.hardware.camera2.CameraCaptureSession;
import android.hardware.camera2.CameraCharacteristics;
import android.hardware.camera2.CameraDevice;
import android.hardware.camera2.CameraManager;
import android.hardware.camera2.CaptureRequest;
import android.hardware.camera2.params.StreamConfigurationMap;
import android.media.Image;
import android.media.ImageReader;
import android.net.Credentials;
import android.net.LocalServerSocket;
import android.net.LocalSocket;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.Process;
import android.os.SystemClock;
import android.util.Range;
import android.util.Size;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashMap;
import java.util.Map;

/**
 * Streams the tablet's camera to the Mac as MJPEG, so the Mac app can offer it as a webcam source.
 *
 * The server listens on a local abstract socket ("plinth_camera") that the Mac reaches with
 * `adb forward tcp:8788 localabstract:plinth_camera`. Only adb (the shell user) and this app may connect —
 * other apps on the tablet can't use it to get at the camera. Nothing is ever reachable over Wi-Fi.
 *
 * The camera runs only while at least one client is connected, and the activity shows a "Camera on" badge
 * for exactly that time.
 */
final class CameraStreamer {
    static final String SOCKET = "plinth_camera";
    private static final int SHELL_UID = 2000;   // adbd forwards connect as the shell user

    interface Host {
        boolean hasPermission();
        void requestPermission();
        void onActiveChanged(boolean active);
        /** Display rotation in degrees (0/90/180/270), for keeping the picture upright. */
        int displayRotation();
    }

    private final Context ctx;
    private final Host host;
    private final CameraManager cams;
    private LocalServerSocket server;
    private volatile boolean running;

    // Camera state (camera thread only, except where noted)
    private HandlerThread camThread;
    private Handler cam;
    private CameraDevice device;
    private CameraCaptureSession session;
    private ImageReader reader;
    private String openKey = "";          // facing|WxH|fps the camera is configured for
    private String wantKey = "";
    private int sensorOrientation;
    private boolean frontFacing;
    private long lastFrameAt;
    private volatile long sessionStartedAt;   // when frames started flowing, for letting exposure settle
    private int frameIntervalMs = 66;
    private int quality = 75;
    private byte[] nv21, rot;
    private final ByteArrayOutputStream jpegOut = new ByteArrayOutputStream(256 * 1024);

    // Latest frame, shared with client threads
    private final Object frameLock = new Object();
    private byte[] frame;
    private long frameSeq;
    private String lastError;
    private int clients;
    private String facingNow = "", sizeNow = "";

    CameraStreamer(Context ctx, Host host) {
        this.ctx = ctx.getApplicationContext();
        this.host = host;
        this.cams = (CameraManager) ctx.getSystemService(Context.CAMERA_SERVICE);
    }

    void start() {
        if (running) return;
        running = true;
        Thread t = new Thread(this::acceptLoop, "plinth-camera-server");
        t.setDaemon(true);
        t.start();
    }

    void stop() {
        running = false;
        try { if (server != null) server.close(); } catch (Exception ignored) {}
        server = null;
        synchronized (frameLock) { clients = 0; frameLock.notifyAll(); }
        closeCamera();
    }

    boolean isActive() { synchronized (frameLock) { return clients > 0; } }

    // ---------- Server ----------

    private void acceptLoop() {
        while (running) {
            try {
                if (server == null) server = new LocalServerSocket(SOCKET);
                final LocalSocket s = server.accept();
                Thread t = new Thread(() -> serve(s), "plinth-camera-client");
                t.setDaemon(true);
                t.start();
            } catch (Exception e) {
                if (!running) return;
                try { if (server != null) server.close(); } catch (Exception ignored) {}
                server = null;
                SystemClock.sleep(2000);
            }
        }
    }

    private void serve(LocalSocket s) {
        try {
            Credentials c = s.getPeerCredentials();
            if (c == null || (c.getUid() != SHELL_UID && c.getUid() != Process.myUid())) { s.close(); return; }
            s.setSoTimeout(10000);
            String reqLine = readHead(s.getInputStream());
            if (reqLine == null) { s.close(); return; }
            String[] parts = reqLine.split(" ");
            String target = parts.length > 1 ? parts[1] : "/";
            String path = target, query = "";
            int q = target.indexOf('?');
            if (q >= 0) { path = target.substring(0, q); query = target.substring(q + 1); }
            Map<String, String> args = parseQuery(query);
            OutputStream out = s.getOutputStream();
            switch (path) {
                case "/status": writeJson(out, 200, statusJson()); break;
                case "/camera.mjpg": stream(s, out, args, false); break;
                case "/snapshot.jpg": stream(s, out, args, true); break;
                default: writeJson(out, 404, "{\"error\":\"not found\"}");
            }
        } catch (Exception ignored) {
        } finally {
            try { s.close(); } catch (Exception ignored) {}
        }
    }

    private static String readHead(InputStream in) throws Exception {
        ByteArrayOutputStream b = new ByteArrayOutputStream();
        int state = 0, ch;
        while ((ch = in.read()) != -1) {
            b.write(ch);
            if (b.size() > 8192) return null;
            state = (ch == '\r' && (state == 0 || state == 2)) ? state + 1 : (ch == '\n' && (state == 1 || state == 3)) ? state + 1 : 0;
            if (state == 4) break;
        }
        String head = b.toString("ISO-8859-1");
        int nl = head.indexOf("\r\n");
        return nl > 0 ? head.substring(0, nl) : null;
    }

    private static Map<String, String> parseQuery(String q) {
        Map<String, String> m = new HashMap<>();
        for (String kv : q.split("&")) {
            int i = kv.indexOf('=');
            if (i > 0) m.put(kv.substring(0, i), kv.substring(i + 1));
        }
        return m;
    }

    private static void writeJson(OutputStream out, int status, String json) throws Exception {
        byte[] body = json.getBytes(StandardCharsets.UTF_8);
        out.write(("HTTP/1.0 " + status + (status == 200 ? " OK" : " Error") + "\r\nContent-Type: application/json\r\n"
                + "Cache-Control: no-store\r\nContent-Length: " + body.length + "\r\nConnection: close\r\n\r\n").getBytes(StandardCharsets.US_ASCII));
        out.write(body);
        out.flush();
    }

    private String statusJson() {
        boolean front = false, back = false;
        try {
            for (String id : cams.getCameraIdList()) {
                Integer f = cams.getCameraCharacteristics(id).get(CameraCharacteristics.LENS_FACING);
                if (f != null && f == CameraCharacteristics.LENS_FACING_FRONT) front = true;
                if (f != null && f == CameraCharacteristics.LENS_FACING_BACK) back = true;
            }
        } catch (Exception ignored) {}
        synchronized (frameLock) {
            return "{\"ok\":true,\"permission\":" + host.hasPermission() + ",\"front\":" + front + ",\"back\":" + back
                    + ",\"active\":" + (clients > 0) + ",\"clients\":" + clients
                    + ",\"facing\":\"" + facingNow + "\",\"size\":\"" + sizeNow + "\""
                    + ",\"error\":" + (lastError == null ? "null" : "\"" + lastError.replace("\\", "\\\\").replace("\"", "'") + "\"") + "}";
        }
    }

    private void stream(LocalSocket s, OutputStream out, Map<String, String> args, boolean single) throws Exception {
        if (!host.hasPermission()) {
            host.requestPermission();
            writeJson(out, 403, "{\"error\":\"Camera permission not granted on the tablet\"}");
            return;
        }
        String facing = "back".equals(args.get("facing")) ? "back" : "front";
        int w = 1280, h = 720;
        String sz = args.get("size");
        if (sz != null && sz.matches("\\d{2,4}x\\d{2,4}")) {
            String[] p = sz.split("x"); w = Integer.parseInt(p[0]); h = Integer.parseInt(p[1]);
        }
        int fps = clampInt(args.get("fps"), 1, 30, 15);
        int ql = clampInt(args.get("quality"), 30, 95, 75);

        long seen;
        synchronized (frameLock) {
            clients++;
            if (clients == 1) { host.onActiveChanged(true); lastError = null; }
            seen = frameSeq;   // only send frames captured from now on
        }
        final String key = facing + "|" + w + "x" + h + "|" + fps;
        ensureCamera(key, facing, w, h, fps, ql);
        try {
            if (!single) {
                out.write(("HTTP/1.0 200 OK\r\nContent-Type: multipart/x-mixed-replace; boundary=plinthframe\r\n"
                        + "Cache-Control: no-store\r\nPragma: no-cache\r\nConnection: close\r\n\r\n").getBytes(StandardCharsets.US_ASCII));
                out.flush();
            }
            s.setSoTimeout(0);
            while (running) {
                byte[] f = null;
                String err = null;
                synchronized (frameLock) {
                    long deadline = SystemClock.elapsedRealtime() + 10000;
                    while (running && frameSeq == seen && lastError == null && SystemClock.elapsedRealtime() < deadline) frameLock.wait(500);
                    if (frameSeq != seen) { seen = frameSeq; f = frame; }
                    else err = lastError != null ? lastError : "The camera stopped sending pictures";
                }
                if (err != null) {
                    if (single) writeJson(out, 503, "{\"error\":\"" + err.replace("\"", "'") + "\"}");
                    return;   // ends the stream; the Mac shows why from /status
                }
                if (f == null) continue;
                // A single picture skips the first ~0.8 s of a freshly started camera, while exposure and focus settle.
                if (single && SystemClock.elapsedRealtime() - sessionStartedAt < 800) continue;
                if (single) {
                    out.write(("HTTP/1.0 200 OK\r\nContent-Type: image/jpeg\r\nCache-Control: no-store\r\nContent-Length: " + f.length
                            + "\r\nConnection: close\r\n\r\n").getBytes(StandardCharsets.US_ASCII));
                    out.write(f);
                    out.flush();
                    return;
                }
                out.write(("--plinthframe\r\nContent-Type: image/jpeg\r\nContent-Length: " + f.length + "\r\n\r\n").getBytes(StandardCharsets.US_ASCII));
                out.write(f);
                out.write("\r\n".getBytes(StandardCharsets.US_ASCII));
                out.flush();
            }
        } finally {
            boolean last;
            synchronized (frameLock) { clients = Math.max(0, clients - 1); last = clients == 0; }
            if (last) {
                // Give a quick reconnect (OBS reloading its source, a preview switching size) a moment before
                // the camera powers down.
                SystemClock.sleep(1500);
                synchronized (frameLock) { last = clients == 0; }
                if (last) { closeCamera(); host.onActiveChanged(false); }
            }
        }
    }

    private static int clampInt(String v, int lo, int hi, int def) {
        try { return Math.max(lo, Math.min(hi, Integer.parseInt(v))); } catch (Exception e) { return def; }
    }

    // ---------- Camera ----------

    private synchronized void ensureThread() {
        if (camThread == null) {
            camThread = new HandlerThread("plinth-camera", Process.THREAD_PRIORITY_DISPLAY);
            camThread.start();
            cam = new Handler(camThread.getLooper());
        }
    }

    /** Opens (or reconfigures) the camera. The most recent request's settings win. */
    private void ensureCamera(String key, String facing, int w, int h, int fps, int ql) {
        ensureThread();
        cam.post(() -> {
            quality = ql;
            frameIntervalMs = Math.max(30, 1000 / fps - 3);
            wantKey = key;
            if (key.equals(openKey) && device != null) return;
            closeCameraOnThread();
            synchronized (frameLock) { lastError = null; frame = null; }
            try {
                String id = null;
                int want = "back".equals(facing) ? CameraCharacteristics.LENS_FACING_BACK : CameraCharacteristics.LENS_FACING_FRONT;
                for (String c : cams.getCameraIdList()) {
                    Integer f = cams.getCameraCharacteristics(c).get(CameraCharacteristics.LENS_FACING);
                    if (f != null && f == want) { id = c; break; }
                }
                if (id == null && cams.getCameraIdList().length > 0) id = cams.getCameraIdList()[0];
                if (id == null) { fail("This tablet has no camera"); return; }
                CameraCharacteristics ch = cams.getCameraCharacteristics(id);
                Integer so = ch.get(CameraCharacteristics.SENSOR_ORIENTATION);
                sensorOrientation = so == null ? 0 : so;
                Integer lf = ch.get(CameraCharacteristics.LENS_FACING);
                frontFacing = lf != null && lf == CameraCharacteristics.LENS_FACING_FRONT;
                StreamConfigurationMap map = ch.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP);
                Size size = pickSize(map == null ? null : map.getOutputSizes(ImageFormat.YUV_420_888), w, h);
                Range<Integer> range = pickFps(ch.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES), fps);

                reader = ImageReader.newInstance(size.getWidth(), size.getHeight(), ImageFormat.YUV_420_888, 3);
                reader.setOnImageAvailableListener(this::onImage, cam);
                synchronized (frameLock) {
                    facingNow = frontFacing ? "front" : "back";
                    sizeNow = size.getWidth() + "x" + size.getHeight();
                }
                final String camId = id;
                final ImageReader r = reader;
                cams.openCamera(camId, new CameraDevice.StateCallback() {
                    @Override public void onOpened(CameraDevice d) {
                        if (r != reader) { d.close(); return; }
                        device = d;
                        openKey = key;
                        try {
                            //noinspection deprecation (the List<Surface> form works on every API level this app supports)
                            d.createCaptureSession(Collections.singletonList(r.getSurface()), new CameraCaptureSession.StateCallback() {
                                @Override public void onConfigured(CameraCaptureSession s) {
                                    if (device != d) { s.close(); return; }
                                    session = s;
                                    sessionStartedAt = SystemClock.elapsedRealtime();
                                    try {
                                        CaptureRequest.Builder b = d.createCaptureRequest(CameraDevice.TEMPLATE_RECORD);
                                        b.addTarget(r.getSurface());
                                        b.set(CaptureRequest.CONTROL_MODE, CaptureRequest.CONTROL_MODE_AUTO);
                                        b.set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_VIDEO);
                                        if (range != null) b.set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, range);
                                        s.setRepeatingRequest(b.build(), null, cam);
                                    } catch (Exception e) { fail("Couldn’t start the camera: " + e.getMessage()); }
                                }
                                @Override public void onConfigureFailed(CameraCaptureSession s) { fail("The camera rejected the stream settings"); }
                            }, cam);
                        } catch (Exception e) { fail("Couldn’t start the camera: " + e.getMessage()); }
                    }
                    @Override public void onDisconnected(CameraDevice d) {
                        d.close();
                        if (device == d) { device = null; openKey = ""; fail("Another app took the camera, or the display left the screen"); }
                    }
                    @Override public void onError(CameraDevice d, int error) {
                        d.close();
                        if (device == d || device == null) { device = null; openKey = ""; fail(error == ERROR_CAMERA_IN_USE || error == ERROR_MAX_CAMERAS_IN_USE
                                ? "The camera is in use by another app" : error == ERROR_CAMERA_DISABLED ? "The camera is disabled on this tablet"
                                : "The camera stopped (error " + error + ")"); }
                    }
                }, cam);
            } catch (SecurityException e) {
                fail("Camera permission not granted on the tablet");
            } catch (CameraAccessException e) {
                fail("The camera isn’t available: " + e.getMessage());
            } catch (Exception e) {
                fail("Couldn’t open the camera: " + e);
            }
        });
    }

    private void fail(String msg) {
        synchronized (frameLock) { lastError = msg; frameLock.notifyAll(); }
    }

    private static Size pickSize(Size[] sizes, int w, int h) {
        if (sizes == null || sizes.length == 0) return new Size(640, 480);
        double want = (double) w / h;
        Size best = sizes[0];
        double bestScore = Double.MAX_VALUE;
        for (Size s : sizes) {
            // Prefer the requested aspect ratio, then the closest size that isn't smaller than asked for.
            double aspect = Math.abs((double) s.getWidth() / s.getHeight() - want);
            double area = (double) s.getWidth() * s.getHeight(), wantArea = (double) w * h;
            double score = aspect * 10 + Math.abs(Math.log(area / wantArea)) + (area < wantArea ? 0.3 : 0);
            if (score < bestScore) { bestScore = score; best = s; }
        }
        return best;
    }

    private static Range<Integer> pickFps(Range<Integer>[] ranges, int fps) {
        if (ranges == null || ranges.length == 0) return null;
        Range<Integer> best = null;
        for (Range<Integer> r : ranges) {
            if (r.getUpper() < fps) continue;
            // Let exposure drop the frame rate in dim rooms rather than show a dark picture.
            if (best == null || r.getUpper() < best.getUpper() || (r.getUpper().equals(best.getUpper()) && r.getLower() < best.getLower())) best = r;
        }
        if (best == null) best = Collections.max(Arrays.asList(ranges), (a, b) -> a.getUpper() - b.getUpper());
        return best;
    }

    private void onImage(ImageReader r) {
        Image img = null;
        try {
            img = r.acquireLatestImage();
            if (img == null) return;
            long now = SystemClock.elapsedRealtime();
            if (now - lastFrameAt < frameIntervalMs) return;
            lastFrameAt = now;
            int w = img.getWidth(), h = img.getHeight();
            int need = w * h * 3 / 2;
            if (nv21 == null || nv21.length != need) { nv21 = new byte[need]; rot = new byte[need]; }
            toNV21(img, nv21, w, h);
            img.close(); img = null;

            // Keep the picture upright: the display is landscape either way up, so the image needs 0° or 180°.
            int dev = (360 - host.displayRotation()) % 360;
            int turn = frontFacing ? (sensorOrientation - dev + 360) % 360 : (sensorOrientation + dev) % 360;
            byte[] src = nv21;
            if (turn == 180) { rotate180(nv21, rot, w, h); src = rot; }

            jpegOut.reset();
            new YuvImage(src, ImageFormat.NV21, w, h, null).compressToJpeg(new Rect(0, 0, w, h), quality, jpegOut);
            byte[] jpg = jpegOut.toByteArray();
            synchronized (frameLock) { frame = jpg; frameSeq++; lastError = null; frameLock.notifyAll(); }
        } catch (Exception e) {
            fail("Frame error: " + e);
        } finally {
            if (img != null) img.close();
        }
    }

    private byte[] rowU, rowV;

    private void toNV21(Image img, byte[] out, int w, int h) {
        Image.Plane[] p = img.getPlanes();
        ByteBuffer y = p[0].getBuffer();
        int yRow = p[0].getRowStride();
        int pos = 0;
        if (yRow == w) { y.position(0); y.get(out, 0, w * h); pos = w * h; }
        else for (int r = 0; r < h; r++) { y.position(r * yRow); y.get(out, pos, w); pos += w; }

        ByteBuffer u = p[1].getBuffer(), v = p[2].getBuffer();
        int uvRow = p[1].getRowStride(), px = p[1].getPixelStride();
        int cw = w / 2, ch = h / 2;
        int rowLen = (cw - 1) * px + 1;
        if (rowU == null || rowU.length < rowLen) { rowU = new byte[rowLen]; rowV = new byte[rowLen]; }
        for (int r = 0; r < ch; r++) {
            int off = r * uvRow;
            u.position(off); u.get(rowU, 0, Math.min(rowLen, u.capacity() - off));
            v.position(off); v.get(rowV, 0, Math.min(rowLen, v.capacity() - off));
            for (int c = 0, i = 0; c < cw; c++, i += px) { out[pos++] = rowV[i]; out[pos++] = rowU[i]; }
        }
    }

    private static void rotate180(byte[] in, byte[] out, int w, int h) {
        int ySize = w * h;
        for (int i = 0; i < ySize; i++) out[i] = in[ySize - 1 - i];
        int pairs = ySize / 4;
        for (int i = 0; i < pairs; i++) {
            int s = ySize + (pairs - 1 - i) * 2, d = ySize + i * 2;
            out[d] = in[s]; out[d + 1] = in[s + 1];
        }
    }

    private void closeCamera() {
        Handler h = cam;
        if (h != null) h.post(this::closeCameraOnThread);
    }

    private void closeCameraOnThread() {
        try { if (session != null) session.close(); } catch (Exception ignored) {}
        try { if (device != null) device.close(); } catch (Exception ignored) {}
        try { if (reader != null) reader.close(); } catch (Exception ignored) {}
        session = null; device = null; reader = null; openKey = "";
        synchronized (frameLock) { facingNow = ""; sizeNow = ""; }
    }
}
