package com.cn.xjoffice.app.android;

import android.content.ContentValues;
import android.content.Context;
import android.content.SharedPreferences;
import android.net.Uri;
import android.os.Environment;
import android.provider.MediaStore;
import android.util.Base64;
import android.widget.Toast;
import android.util.Log;
import android.webkit.JavascriptInterface;
import android.webkit.WebView;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.File;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;
import java.util.TimeZone;

/** 通过 @JavascriptInterface 模拟 Windows 版 WebView2 的消息桥。 */
public final class Bridge {
    private static final String TAG = "DsCeBridge";
    private final MainActivity activity;
    private final WebView webView;
    private final SecureStore secure;
    private final SharedPreferences profile;
    private final LanSync lanSync;
    private Uri pendingDownloadUri;
    private OutputStream pendingDownloadStream;

    public Bridge(MainActivity activity, WebView webView, SecureStore secure) {
        this.activity = activity;
        this.webView = webView;
        this.secure = secure;
        this.profile = activity.getSharedPreferences("dsce_profile", Context.MODE_PRIVATE);
        this.lanSync = new LanSync(activity, (type, payload) -> reply(type, null, payload));
    }

    @JavascriptInterface
    public String getApiKey() {
        return secure.getApiKey();
    }

    @JavascriptInterface
    public void setApiKey(String value) {
        secure.setApiKey(value == null ? "" : value);
    }

    @JavascriptInterface
    public void clearApiKey() {
        secure.clearApiKey();
    }

    @JavascriptInterface
    public void toast(final String message) {
        if (message == null || message.isEmpty()) {
            return;
        }
        activity.runOnUiThread(() -> {
            Toast toast = Toast.makeText(activity, message, Toast.LENGTH_SHORT);
            // 分享反馈放顶部，避免默认底部 Toast 盖住输入框按钮
            toast.setGravity(android.view.Gravity.TOP | android.view.Gravity.CENTER_HORIZONTAL, 0, 150);
            toast.show();
        });
    }

    @JavascriptInterface
    public void postMessage(String json) {
        try {
            JSONObject message = new JSONObject(json);
            final String type = message.optString("type", "");
            final String id = message.has("id") && !message.isNull("id") ? message.optString("id") : null;
            final JSONObject payload = message.optJSONObject("payload");
            webView.post(() -> handle(type, id, payload));
        } catch (Exception error) {
            Log.w(TAG, "postMessage parse failed", error);
        }
    }

    @JavascriptInterface
    public void beginFile(String name, String mime) {
        cancelFile();
        try {
            String safeName = (name == null || name.trim().isEmpty() ? "download" : name.trim())
                    .replaceAll("[\\\\/:*?\"<>|]", "_");
            ContentValues values = new ContentValues();
            values.put(MediaStore.Downloads.DISPLAY_NAME, safeName);
            values.put(MediaStore.Downloads.MIME_TYPE, mime == null || mime.isEmpty() ? "application/octet-stream" : mime);
            values.put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/DeepSeek CE");
            values.put(MediaStore.Downloads.IS_PENDING, 1);
            pendingDownloadUri = activity.getContentResolver().insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values);
            if (pendingDownloadUri != null) {
                pendingDownloadStream = activity.getContentResolver().openOutputStream(pendingDownloadUri);
            }
        } catch (Exception error) {
            Log.w(TAG, "beginFile failed", error);
            cancelFile();
        }
    }

    @JavascriptInterface
    public void appendFileChunk(String base64) {
        if (pendingDownloadStream == null) return;
        try {
            pendingDownloadStream.write(Base64.decode(base64, Base64.DEFAULT));
        } catch (Exception error) {
            Log.w(TAG, "appendFileChunk failed", error);
            cancelFile();
        }
    }

    @JavascriptInterface
    public void finishFile() {
        Uri uri = pendingDownloadUri;
        try {
            if (pendingDownloadStream != null) pendingDownloadStream.close();
            if (uri != null) {
                ContentValues values = new ContentValues();
                values.put(MediaStore.Downloads.IS_PENDING, 0);
                activity.getContentResolver().update(uri, values, null, null);
                activity.runOnUiThread(() -> Toast.makeText(activity, "已保存到 下载/DeepSeek CE", Toast.LENGTH_SHORT).show());
            }
        } catch (Exception error) {
            Log.w(TAG, "finishFile failed", error);
        } finally {
            pendingDownloadUri = null;
            pendingDownloadStream = null;
        }
    }

    @JavascriptInterface
    public void cancelFile() {
        try {
            if (pendingDownloadStream != null) pendingDownloadStream.close();
        } catch (Exception ignored) {}
        pendingDownloadStream = null;
        if (pendingDownloadUri != null) {
            try { activity.getContentResolver().delete(pendingDownloadUri, null, null); } catch (Exception ignored) {}
        }
        pendingDownloadUri = null;
    }

    private void handle(String type, String id, JSONObject payload) {
        try {
            switch (type) {
                case "settings.key":
                    if (payload != null) {
                        String key = payload.optString("key", "");
                        if (key.isEmpty()) secure.clearApiKey(); else secure.setApiKey(key);
                    }
                    break;
                case "account.state":
                    reply("account.state", id, readState());
                    break;
                case "account.login":
                    activity.loadPlatform("https://platform.deepseek.com/sign_in");
                    break;
                case "account.open":
                    if (payload != null) {
                        String url = payload.optString("url", "");
                        if (url.startsWith("https://platform.deepseek.com")) activity.loadPlatform(url);
                    }
                    break;
                case "platform.back":
                    activity.loadApp();
                    break;
                case "account.profile":
                    if (payload != null) saveProfile(payload);
                    break;
                case "account.refresh": {
                    String token = secure.getPlatformToken();
                    if (token.isEmpty()) {
                        reply("account.refresh", id, new JSONObject().put("ok", false));
                    } else {
                        refreshBalance(id, token);
                    }
                    break;
                }
                case "account.logout":
                    logout();
                    reply("account.state", id, readState());
                    break;
                case "app.log":
                    if (payload != null) log(payload.optString("message", ""));
                    break;
                case "sync.host.begin":
                    reply("sync.host.begin", id, lanSync.beginHost());
                    break;
                case "sync.host.chunk":
                    if (payload != null) lanSync.appendHostChunk(payload.optString("data", ""));
                    break;
                case "sync.host.end":
                    reply("sync.host.end", id, lanSync.endHost());
                    break;
                case "sync.join.begin":
                    reply("sync.join.begin", id, lanSync.beginJoin());
                    break;
                case "sync.join.chunk":
                    if (payload != null) lanSync.appendJoinChunk(payload.optString("data", ""));
                    break;
                case "sync.join.end": {
                    String url = payload == null ? "" : payload.optString("url", "");
                    lanSync.join(url, result -> reply("sync.join.end", id, result));
                    break;
                }
                case "sync.cancel":
                    lanSync.stopAll();
                    reply("sync.cancel", id, new JSONObject().put("ok", true));
                    break;
                default:
                    break;
            }
        } catch (Exception error) {
            Log.w(TAG, "handle failed: " + type, error);
        }
    }

    private JSONObject readState() throws Exception {
        String token = secure.getPlatformToken();
        String name = profile.getString("name", "");
        String balance = profile.getString("balance", "");
        boolean loggedIn = !token.isEmpty() || !name.isEmpty();
        JSONObject state = new JSONObject();
        state.put("loggedIn", loggedIn);
        state.put("name", loggedIn ? name : JSONObject.NULL);
        state.put("phone", loggedIn ? profile.getString("phone", "") : JSONObject.NULL);
        state.put("email", loggedIn ? profile.getString("email", "") : JSONObject.NULL);
        state.put("avatar", loggedIn ? profile.getString("avatar", "") : JSONObject.NULL);
        if (loggedIn && !balance.isEmpty()) state.put("balance", balance);
        return state;
    }

    private void saveProfile(JSONObject payload) throws Exception {
        String token = payload.optString("token", "");
        if (!token.isEmpty()) secure.setPlatformToken(token);
        String name = payload.optString("name", "");
        String email = payload.optString("email", "");
        String phone = payload.optString("phone", "");
        if (name.isEmpty()) name = !email.isEmpty() ? email : phone;
        profile.edit()
                .putString("name", name)
                .putString("email", email)
                .putString("phone", phone)
                .putString("avatar", payload.optString("avatar", ""))
                .putString("balance", payload.optString("balance", ""))
                .apply();

        JSONObject broadcast = new JSONObject();
        broadcast.put("loggedIn", true);
        broadcast.put("name", name);
        broadcast.put("phone", phone);
        broadcast.put("email", email);
        broadcast.put("avatar", payload.optString("avatar", ""));
        broadcast.put("balance", payload.optString("balance", ""));
        dispatch("account.profile", null, broadcast);
    }

    private void logout() {
        secure.clearPlatformToken();
        profile.edit().clear().apply();
    }

    private void refreshBalance(String id, String token) {
        new Thread(() -> {
            try {
                String balance = fetchBalance(token);
                profile.edit().putString("balance", balance).apply();
                JSONObject result = new JSONObject();
                result.put("ok", true);
                result.put("balance", balance);
                reply("account.refresh", id, result);
            } catch (Exception error) {
                try {
                    JSONObject result = new JSONObject();
                    result.put("ok", false);
                    result.put("error", error.getMessage());
                    reply("account.refresh", id, result);
                } catch (Exception ignored) {}
            }
        }).start();
    }

    private static String fetchBalance(String token) throws Exception {
        HttpURLConnection connection = (HttpURLConnection) new URL(
                "https://platform.deepseek.com/api/v0/users/get_user_summary").openConnection();
        connection.setRequestMethod("GET");
        connection.setConnectTimeout(20000);
        connection.setReadTimeout(20000);
        connection.setRequestProperty("Authorization", "Bearer " + token);
        connection.setRequestProperty("Accept", "application/json");
        int code = connection.getResponseCode();
        InputStream stream = code >= 200 && code < 300 ? connection.getInputStream() : connection.getErrorStream();
        StringBuilder body = new StringBuilder();
        if (stream != null) {
            try (BufferedReader reader = new BufferedReader(new InputStreamReader(stream, StandardCharsets.UTF_8))) {
                String line;
                while ((line = reader.readLine()) != null) body.append(line);
            }
        }
        connection.disconnect();
        if (code < 200 || code >= 300) throw new IllegalStateException("HTTP " + code + ": " + body);

        JSONObject root = new JSONObject(body.toString());
        JSONObject data = root.getJSONObject("data").getJSONObject("biz_data");
        double total = 0;
        for (String name : new String[]{"normal_wallets", "bonus_wallets"}) {
            JSONArray wallets = data.optJSONArray(name);
            if (wallets == null) continue;
            for (int i = 0; i < wallets.length(); i++) {
                JSONObject wallet = wallets.optJSONObject(i);
                if (wallet == null || !"CNY".equals(wallet.optString("currency"))) continue;
                try { total += Double.parseDouble(wallet.optString("balance", "0")); } catch (Exception ignored) {}
            }
        }
        return String.format(Locale.US, "%.2f", total);
    }

    private void reply(String type, String id, JSONObject payload) {
        try {
            JSONObject message = new JSONObject();
            message.put("type", type);
            if (id != null) message.put("id", id);
            message.put("payload", payload == null ? JSONObject.NULL : payload);
            dispatch(message);
        } catch (Exception error) {
            Log.w(TAG, "reply failed", error);
        }
    }

    private void dispatch(String type, String id, JSONObject payload) {
        try {
            JSONObject message = new JSONObject();
            message.put("type", type);
            if (id != null) message.put("id", id);
            message.put("payload", payload == null ? JSONObject.NULL : payload);
            dispatch(message);
        } catch (Exception ignored) {}
    }

    private void dispatch(JSONObject message) {
        final String arg = JSONObject.quote(message.toString());
        webView.post(() -> webView.evaluateJavascript("window.__dsPostToPage(" + arg + ")", null));
    }

    private void log(String message) {
        try {
            File dir = new File(activity.getFilesDir(), "logs");
            if (!dir.exists()) dir.mkdirs();
            SimpleDateFormat format = new SimpleDateFormat("yyyy-MM-dd HH:mm:ss", Locale.US);
            format.setTimeZone(TimeZone.getDefault());
            String line = format.format(new Date()) + " " + message + "\n";
            try (FileOutputStream out = new FileOutputStream(new File(dir, "app.log"), true)) {
                out.write(line.getBytes(StandardCharsets.UTF_8));
            }
        } catch (Exception ignored) {}
    }

    public void shutdown() {
        lanSync.stopAll();
    }
}
