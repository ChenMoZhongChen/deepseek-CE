package com.cn.xjoffice.app.android;

import android.content.Context;
import android.util.Base64;
import android.util.Log;

import org.json.JSONObject;
import org.json.JSONArray;

import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.NetworkInterface;
import java.net.ServerSocket;
import java.net.Socket;
import java.net.SocketTimeoutException;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.security.SecureRandom;
import java.util.Collections;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;

/** 局域网扫码同步：本机作为被扫码端时开临时 HTTP 服务，作为扫码端时向对方 POST 同步包。 */
final class LanSync {
    interface Listener {
        void emit(String type, JSONObject payload);
    }

    interface JoinCallback {
        void done(JSONObject result);
    }

    private static final String TAG = "DsCeLanSync";
    private static final long MAX_BUNDLE_BYTES = 512L * 1024 * 1024;
    private static final int CHUNK_BYTES = 128 * 1024;
    private static final int CONNECT_TIMEOUT_MS = 10000;
    private static final int IO_TIMEOUT_MS = 60000;
    private static final SecureRandom RANDOM = new SecureRandom();

    private final Context context;
    private final Listener listener;
    private final File dir;
    private final Object lock = new Object();

    private long generation = 0;
    private File hostUploadFile;
    private FileOutputStream hostUploadOut;
    private boolean hostUploadFailed = false;
    private ServerSocket hostServer;
    private File joinUploadFile;
    private FileOutputStream joinUploadOut;
    private boolean joinUploadFailed = false;
    private Socket joinSocket;

    LanSync(Context context, Listener listener) {
        this.context = context;
        this.listener = listener;
        this.dir = new File(context.getCacheDir(), "lan-sync");
        if (!dir.exists()) {
            dir.mkdirs();
        }
        File[] stale = dir.listFiles();
        if (stale != null) {
            for (File file : stale) {
                file.delete();
            }
        }
    }

    private static JSONObject ok() {
        try {
            return new JSONObject().put("ok", true);
        } catch (Exception error) {
            return new JSONObject();
        }
    }

    private static JSONObject error(String code) {
        try {
            return new JSONObject().put("ok", false).put("error", code);
        } catch (Exception ignored) {
            return new JSONObject();
        }
    }

    JSONObject beginHost() {
        stopAll();
        synchronized (lock) {
            try {
                hostUploadFile = new File(dir, "host-upload-" + System.nanoTime() + ".zip");
                hostUploadOut = new FileOutputStream(hostUploadFile);
                hostUploadFailed = false;
                return ok();
            } catch (Exception err) {
                Log.w(TAG, "beginHost failed", err);
                hostUploadFailed = true;
                return error("io");
            }
        }
    }

    void appendHostChunk(String base64) {
        if (base64 == null || base64.isEmpty()) {
            return;
        }
        synchronized (lock) {
            if (hostUploadOut == null || hostUploadFailed) {
                return;
            }
            try {
                hostUploadOut.write(Base64.decode(base64, Base64.NO_WRAP));
            } catch (Exception err) {
                Log.w(TAG, "appendHostChunk failed", err);
                hostUploadFailed = true;
            }
        }
    }

    JSONObject endHost() {
        synchronized (lock) {
            try {
                if (hostUploadOut != null) {
                    hostUploadOut.close();
                    hostUploadOut = null;
                }
                if (hostUploadFailed || hostUploadFile == null || !hostUploadFile.exists()) {
                    return error("io");
                }
                if (hostUploadFile.length() <= 0) {
                    return error("io");
                }
                if (hostUploadFile.length() > MAX_BUNDLE_BYTES) {
                    return error("tooLarge");
                }
                List<String> ips = findLanIpv4s();
                if (ips.isEmpty()) {
                    return error("noNetwork");
                }
                String token = randomToken();
                ServerSocket server = new ServerSocket(0);
                server.setReuseAddress(true);
                hostServer = server;
                final long myGeneration = generation;
                final File bundle = hostUploadFile;
                final String expectedToken = token;
                Thread thread = new Thread(
                        () -> serveHost(myGeneration, server, bundle, expectedToken), "dsce-lan-host");
                thread.start();
                JSONArray urls = new JSONArray();
                for (String ip : ips) {
                    urls.put("http://" + ip + ":" + server.getLocalPort() + "/sync/" + token);
                }
                JSONObject result = ok();
                result.put("url", urls.getString(0));
                result.put("urls", urls);
                return result;
            } catch (Exception err) {
                Log.w(TAG, "endHost failed", err);
                return error("io");
            }
        }
    }

    JSONObject beginJoin() {
        stopAll();
        synchronized (lock) {
            try {
                joinUploadFile = new File(dir, "join-upload-" + System.nanoTime() + ".zip");
                joinUploadOut = new FileOutputStream(joinUploadFile);
                joinUploadFailed = false;
                return ok();
            } catch (Exception err) {
                Log.w(TAG, "beginJoin failed", err);
                joinUploadFailed = true;
                return error("io");
            }
        }
    }

    void appendJoinChunk(String base64) {
        if (base64 == null || base64.isEmpty()) {
            return;
        }
        synchronized (lock) {
            if (joinUploadOut == null || joinUploadFailed) {
                return;
            }
            try {
                joinUploadOut.write(Base64.decode(base64, Base64.NO_WRAP));
            } catch (Exception err) {
                Log.w(TAG, "appendJoinChunk failed", err);
                joinUploadFailed = true;
            }
        }
    }

    void join(final String rawUrl, final JoinCallback callback) {
        final File upload;
        final ParsedUrl target;
        final long myGeneration;
        synchronized (lock) {
            try {
                if (joinUploadOut != null) {
                    joinUploadOut.close();
                    joinUploadOut = null;
                }
            } catch (Exception ignored) {
            }
            if (joinUploadFailed || joinUploadFile == null || !joinUploadFile.exists()) {
                callback.done(error("io"));
                return;
            }
            if (joinUploadFile.length() <= 0) {
                callback.done(error("io"));
                return;
            }
            if (joinUploadFile.length() > MAX_BUNDLE_BYTES) {
                callback.done(error("tooLarge"));
                return;
            }
            target = parseSyncUrl(rawUrl);
            if (target == null) {
                callback.done(error("invalidUrl"));
                return;
            }
            upload = joinUploadFile;
            myGeneration = generation;
        }
        Thread thread = new Thread(
                () -> runJoin(myGeneration, target, upload, callback), "dsce-lan-join");
        thread.start();
    }

    private void runJoin(long myGeneration, ParsedUrl target, File upload, JoinCallback callback) {
        final boolean[] completed = new boolean[] {false};
        Socket socket = null;
        File incoming = null;
        try {
            if (!isCurrent(myGeneration)) {
                finish(callback, completed, error("canceled"));
                return;
            }
            socket = new Socket();
            synchronized (lock) {
                joinSocket = socket;
            }
            socket.connect(new InetSocketAddress(target.host, target.port), CONNECT_TIMEOUT_MS);
            socket.setSoTimeout(IO_TIMEOUT_MS);
            long length = upload.length();
            OutputStream out = new BufferedOutputStream(socket.getOutputStream());
            String head = "POST " + target.path + " HTTP/1.1\r\n"
                    + "Host: " + target.host + ":" + target.port + "\r\n"
                    + "Content-Type: application/zip\r\n"
                    + "Content-Length: " + length + "\r\n"
                    + "Connection: close\r\n\r\n";
            out.write(head.getBytes(StandardCharsets.US_ASCII));
            long sentBytes = 0;
            try (InputStream in = new BufferedInputStream(new FileInputStream(upload))) {
                byte[] buffer = new byte[CHUNK_BYTES];
                int read;
                while ((read = in.read(buffer)) > 0) {
                    if (!isCurrent(myGeneration)) {
                        finish(callback, completed, error("canceled"));
                        return;
                    }
                    out.write(buffer, 0, read);
                    sentBytes += read;
                }
            }
            out.flush();
            Log.i(TAG, "join request sent=" + sentBytes + "/" + length + " bytes");
            BufferedInputStream input = new BufferedInputStream(socket.getInputStream());
            String responseHead = readHttpHead(input);
            if (responseHead == null) {
                finish(callback, completed, error("io"));
                return;
            }
            String[] lines = responseHead.split("\r\n");
            String[] status = lines.length > 0 ? lines[0].split(" ") : new String[0];
            if (status.length < 2 || !"200".equals(status[1])) {
                finish(callback, completed, error("http"));
                return;
            }
            long contentLength = parseLength(parseHeaders(lines).get("content-length"));
            if (contentLength <= 0 || contentLength > MAX_BUNDLE_BYTES) {
                finish(callback, completed, error("io"));
                return;
            }
            Log.i(TAG, "join response head ok, content-length=" + contentLength);
            incoming = new File(dir, "join-incoming-" + System.nanoTime() + ".zip");
            copyExactly(input, incoming, contentLength, myGeneration);
            Log.i(TAG, "join response body complete, bytes=" + contentLength);
            closeQuietly(socket);
            synchronized (lock) {
                if (joinSocket == socket) {
                    joinSocket = null;
                }
            }
            socket = null;
            if (!isCurrent(myGeneration)) {
                finish(callback, completed, error("canceled"));
                return;
            }
            emitFile(myGeneration, incoming, "sync.data");
            finish(callback, completed, ok());
        } catch (SocketTimeoutException timeout) {
            finish(callback, completed, error("timeout"));
        } catch (Exception err) {
            Log.w(TAG, "join failed", err);
            finish(callback, completed, error(isCurrent(myGeneration) ? "unreachable" : "canceled"));
        } finally {
            Socket current = socket;
            closeQuietly(current);
            synchronized (lock) {
                if (joinSocket == current) {
                    joinSocket = null;
                }
            }
            if (incoming != null) {
                incoming.delete();
            }
            upload.delete();
        }
    }

    private static void finish(JoinCallback callback, boolean[] completed, JSONObject result) {
        if (completed[0]) {
            return;
        }
        completed[0] = true;
        if (callback != null) {
            callback.done(result);
        }
    }

    private void serveHost(long myGeneration, ServerSocket server, File bundle, String token) {
        boolean failed = false;
        try {
            server.setSoTimeout(60000);
            while (isCurrent(myGeneration)) {
                Socket client;
                try {
                    client = server.accept();
                } catch (SocketTimeoutException timeout) {
                    continue;
                } catch (Exception acceptError) {
                    break;
                }
                try {
                    client.setSoTimeout(IO_TIMEOUT_MS);
                    if (handleHostClient(myGeneration, client, bundle, token)) {
                        break;
                    }
                } catch (Exception clientError) {
                    Log.w(TAG, "host client failed", clientError);
                } finally {
                    closeQuietly(client);
                }
            }
        } catch (Exception err) {
            failed = true;
            Log.w(TAG, "host server failed", err);
        } finally {
            closeQuietly(server);
            synchronized (lock) {
                if (hostServer == server) {
                    hostServer = null;
                }
            }
            bundle.delete();
            if (failed && isCurrent(myGeneration)) {
                emit("sync.data.error", error("io"));
            }
        }
    }

    private boolean handleHostClient(long myGeneration, Socket client, File bundle, String token) throws IOException {
        InputStream input = new BufferedInputStream(client.getInputStream());
        OutputStream output = new BufferedOutputStream(client.getOutputStream());
        String head = readHttpHead(input);
        if (head == null) {
            respondText(output, 400, "Bad Request", "bad request");
            return false;
        }
        String[] lines = head.split("\r\n");
        String[] request = lines.length > 0 ? lines[0].split(" ") : new String[0];
        String method = request.length > 0 ? request[0] : "";
        String path = request.length > 1 ? request[1] : "";
        boolean expectedPath = path.equals("/sync/" + token);
        if (!expectedPath || !"POST".equals(method)) {
            respondText(output, expectedPath ? 405 : 404, expectedPath ? "Method Not Allowed" : "Not Found", "not found");
            return false;
        }
        long contentLength = parseLength(parseHeaders(lines).get("content-length"));
        if (contentLength <= 0) {
            respondText(output, 400, "Bad Request", "missing length");
            return false;
        }
        if (contentLength > MAX_BUNDLE_BYTES) {
            respondText(output, 413, "Payload Too Large", "too large");
            return false;
        }
        File incoming = new File(dir, "host-incoming-" + System.nanoTime() + ".zip");
        try {
            copyExactly(input, incoming, contentLength, myGeneration);
            String responseHead = "HTTP/1.1 200 OK\r\n"
                    + "Content-Type: application/zip\r\n"
                    + "Content-Length: " + bundle.length() + "\r\n"
                    + "Connection: close\r\n"
                    + "Cache-Control: no-store\r\n\r\n";
            output.write(responseHead.getBytes(StandardCharsets.US_ASCII));
            try (InputStream bundleIn = new BufferedInputStream(new FileInputStream(bundle))) {
                byte[] buffer = new byte[CHUNK_BYTES];
                int read;
                while ((read = bundleIn.read(buffer)) > 0) {
                    output.write(buffer, 0, read);
                }
            }
            output.flush();
            if (isCurrent(myGeneration)) {
                emitFile(myGeneration, incoming, "sync.data");
            }
            return true;
        } catch (Exception err) {
            Log.w(TAG, "handleHostClient failed", err);
            try {
                respondText(output, 400, "Bad Request", "io");
            } catch (Exception ignored) {
            }
            return false;
        } finally {
            incoming.delete();
        }
    }

    private void emitFile(long myGeneration, File file, String prefix) {
        long total = file.length();
        JSONObject begin = new JSONObject();
        try {
            begin.put("size", total);
        } catch (Exception ignored) {
        }
        emit(prefix + ".begin", begin);
        long sent = 0;
        try (InputStream in = new BufferedInputStream(new FileInputStream(file))) {
            byte[] buffer = new byte[CHUNK_BYTES];
            int read;
            while ((read = in.read(buffer)) > 0) {
                if (!isCurrent(myGeneration)) {
                    return;
                }
                JSONObject chunk = new JSONObject();
                chunk.put("data", Base64.encodeToString(buffer, 0, read, Base64.NO_WRAP));
                emit(prefix + ".chunk", chunk);
                sent += read;
            }
        } catch (Exception err) {
            Log.w(TAG, "emitFile failed", err);
            emit(prefix + ".error", error("io"));
            return;
        }
        if (!isCurrent(myGeneration)) {
            return;
        }
        JSONObject end = new JSONObject();
        try {
            end.put("size", sent);
        } catch (Exception ignored) {
        }
        emit(prefix + ".end", end);
    }

    private void emit(String type, JSONObject payload) {
        try {
            listener.emit(type, payload);
        } catch (Exception err) {
            Log.w(TAG, "emit failed", err);
        }
    }

    void stopAll() {
        ServerSocket server;
        Socket socket;
        File hostFile;
        File joinFile;
        synchronized (lock) {
            generation += 1;
            server = hostServer;
            hostServer = null;
            socket = joinSocket;
            joinSocket = null;
            closeQuietly(hostUploadOut);
            hostUploadOut = null;
            closeQuietly(joinUploadOut);
            joinUploadOut = null;
            hostUploadFailed = true;
            joinUploadFailed = true;
            hostFile = hostUploadFile;
            hostUploadFile = null;
            joinFile = joinUploadFile;
            joinUploadFile = null;
        }
        closeQuietly(server);
        closeQuietly(socket);
        if (hostFile != null) {
            hostFile.delete();
        }
        if (joinFile != null) {
            joinFile.delete();
        }
    }

    private boolean isCurrent(long myGeneration) {
        synchronized (lock) {
            return myGeneration == generation;
        }
    }

    private static void closeQuietly(Object closeable) {
        try {
            if (closeable instanceof ServerSocket) {
                ((ServerSocket) closeable).close();
            } else if (closeable instanceof Socket) {
                ((Socket) closeable).close();
            } else if (closeable instanceof OutputStream) {
                ((OutputStream) closeable).close();
            } else if (closeable instanceof InputStream) {
                ((InputStream) closeable).close();
            }
        } catch (Exception ignored) {
        }
    }

    private static String readHttpHead(InputStream input) throws IOException {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        int matched = 0;
        while (out.size() < 16384) {
            int value = input.read();
            if (value < 0) {
                return null;
            }
            out.write(value);
            if (value == '\r' && (matched == 0 || matched == 2)) {
                matched += 1;
            } else if (value == '\n' && (matched == 1 || matched == 3)) {
                matched += 1;
                if (matched == 4) {
                    return out.toString("ISO-8859-1");
                }
            } else {
                matched = value == '\r' ? 1 : 0;
            }
        }
        return null;
    }

    private static Map<String, String> parseHeaders(String[] lines) {
        Map<String, String> headers = new HashMap<>();
        for (int index = 1; index < lines.length; index += 1) {
            String line = lines[index];
            int colon = line.indexOf(':');
            if (colon <= 0) {
                continue;
            }
            headers.put(line.substring(0, colon).trim().toLowerCase(Locale.US), line.substring(colon + 1).trim());
        }
        return headers;
    }

    private static long parseLength(String value) {
        if (value == null) {
            return -1;
        }
        try {
            return Long.parseLong(value.trim());
        } catch (Exception error) {
            return -1;
        }
    }

    private void copyExactly(InputStream input, File target, long length, long myGeneration)
            throws IOException {
        try (OutputStream out = new BufferedOutputStream(new FileOutputStream(target))) {
            byte[] buffer = new byte[CHUNK_BYTES];
            long remaining = length;
            while (remaining > 0) {
                int want = (int) Math.min(buffer.length, remaining);
                int read = input.read(buffer, 0, want);
                if (read < 0) {
                    throw new IOException(
                            "unexpected end of stream: read=" + (length - remaining) + "/" + length);
                }
                if (!isCurrent(myGeneration)) {
                    throw new IOException("canceled");
                }
                out.write(buffer, 0, read);
                remaining -= read;
            }
        }
    }

    private static void respondText(OutputStream output, int code, String reason, String message) throws IOException {
        byte[] body = message.getBytes(StandardCharsets.UTF_8);
        String head = "HTTP/1.1 " + code + " " + reason + "\r\n"
                + "Content-Type: text/plain; charset=utf-8\r\n"
                + "Content-Length: " + body.length + "\r\n"
                + "Connection: close\r\n\r\n";
        output.write(head.getBytes(StandardCharsets.US_ASCII));
        output.write(body);
        output.flush();
    }

    private static String randomToken() {
        byte[] bytes = new byte[16];
        RANDOM.nextBytes(bytes);
        StringBuilder hex = new StringBuilder(bytes.length * 2);
        for (byte value : bytes) {
            hex.append(String.format(Locale.US, "%02x", value & 0xff));
        }
        return hex.toString();
    }

    /** 收集所有可能互通的本机 IPv4：优先 WLAN/以太网/USB 共享，其次 VPN/CGNAT 与其他地址。 */
    private static List<String> findLanIpv4s() {
        List<Candidate> candidates = new ArrayList<>();
        Set<String> seen = new HashSet<>();
        try {
            for (NetworkInterface network : Collections.list(NetworkInterface.getNetworkInterfaces())) {
                if (!network.isUp() || network.isLoopback()) {
                    continue;
                }
                String name = network.getName() == null ? "" : network.getName().toLowerCase(Locale.US);
                if (name.startsWith("rmnet") || name.startsWith("ccmni") || name.startsWith("dummy")) {
                    continue;
                }
                boolean local = name.startsWith("wlan") || name.startsWith("eth") ||
                        name.startsWith("rndis") || name.startsWith("usb") || name.startsWith("swlan");
                boolean vpn = name.startsWith("tun") || name.startsWith("ppp") || name.startsWith("wg") ||
                        name.startsWith("tailscale") || name.startsWith("zt");
                for (InetAddress address : Collections.list(network.getInetAddresses())) {
                    if (!(address instanceof Inet4Address) || address.isLoopbackAddress() ||
                            address.isMulticastAddress() || address.isAnyLocalAddress()) {
                        continue;
                    }
                    String ip = address.getHostAddress();
                    if (ip == null || ip.isEmpty() || !seen.add(ip)) {
                        continue;
                    }
                    boolean cgnat = isCgnatAddress(address);
                    int priority;
                    if (address.isLinkLocalAddress()) {
                        priority = local ? 2 : 4;
                    } else if (address.isSiteLocalAddress()) {
                        priority = local ? 0 : 1;
                    } else if (cgnat) {
                        priority = 1;
                    } else if (vpn) {
                        priority = 2;
                    } else {
                        priority = 3;
                    }
                    candidates.add(new Candidate(priority, ip));
                }
            }
        } catch (Exception error) {
            Log.w(TAG, "findLanIpv4s failed", error);
        }
        Collections.sort(candidates, (left, right) -> Integer.compare(left.priority, right.priority));
        List<String> ips = new ArrayList<>();
        for (Candidate candidate : candidates) {
            if (ips.size() >= 8) {
                break;
            }
            ips.add(candidate.address);
        }
        return ips;
    }

    private static boolean isCgnatAddress(InetAddress address) {
        byte[] bytes = address.getAddress();
        return bytes.length == 4 && (bytes[0] & 0xff) == 100 &&
                (bytes[1] & 0xff) >= 64 && (bytes[1] & 0xff) <= 127;
    }

    private static final class Candidate {
        final int priority;
        final String address;

        Candidate(int priority, String address) {
            this.priority = priority;
            this.address = address;
        }
    }

    private static boolean isAllowedLanHost(String host) {
        if (host == null || host.isEmpty()) {
            return false;
        }
        if ("localhost".equalsIgnoreCase(host)) {
            return true;
        }
        String[] parts = host.split("\\.");
        if (parts.length == 4) {
            int[] octets = new int[4];
            try {
                for (int index = 0; index < 4; index += 1) {
                    octets[index] = Integer.parseInt(parts[index]);
                    if (octets[index] < 0 || octets[index] > 255) {
                        return false;
                    }
                }
            } catch (Exception error) {
                return false;
            }
            int first = octets[0];
            // 不限定私网：USB 网络共享、VPN、CGNAT、端口映射/公网直连都允许；
            // 连接由用户扫码/手动输入触发，且路径带 128 位随机令牌。仅排除 0/8 与组播/保留段。
            return first != 0 && first < 224;
        }
        // 也支持主机名，方便 VPN 的 MagicDNS / 内网 DNS 名称。
        return host.length() <= 253 && host.matches(
                "(?i)[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*");
    }

    private static ParsedUrl parseSyncUrl(String raw) {
        if (raw == null) {
            return null;
        }
        try {
            URI uri = new URI(raw.trim());
            if (!"http".equalsIgnoreCase(uri.getScheme()) || uri.getUserInfo() != null) {
                return null;
            }
            String host = uri.getHost();
            int port = uri.getPort();
            String path = uri.getPath();
            if (host == null || port <= 0 || port > 65535 || path == null) {
                return null;
            }
            if (uri.getQuery() != null || uri.getFragment() != null) {
                return null;
            }
            if (path.endsWith("/")) {
                path = path.substring(0, path.length() - 1);
            }
            if (!path.startsWith("/sync/") || path.length() <= 6) {
                return null;
            }
            String token = path.substring(6);
            if (!token.matches("[A-Za-z0-9_-]{16,128}")) {
                return null;
            }
            if (!isAllowedLanHost(host)) {
                return null;
            }
            return new ParsedUrl(host, port, path);
        } catch (Exception error) {
            return null;
        }
    }

    private static final class ParsedUrl {
        final String host;
        final int port;
        final String path;

        ParsedUrl(String host, int port, String path) {
            this.host = host;
            this.port = port;
            this.path = path;
        }
    }
}
