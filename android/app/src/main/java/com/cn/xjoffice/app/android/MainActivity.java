package com.cn.xjoffice.app.android;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.ClipData;
import android.content.ContentValues;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.database.Cursor;
import android.os.Environment;
import android.provider.MediaStore;
import android.provider.OpenableColumns;
import android.graphics.Color;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.util.Log;
import android.view.View;
import android.webkit.PermissionRequest;
import android.webkit.MimeTypeMap;
import android.webkit.ValueCallback;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.FrameLayout;
import android.widget.Toast;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

import org.json.JSONArray;
import org.json.JSONObject;

/** Android WebView 宿主：复用 Windows 版同一套 chat-demo 资源。 */
public class MainActivity extends Activity {
    private static final String APP_URL = "https://app.deepseek/index.html";
    private static final String TAG = "DsCeAndroid";
    private static final int REQUEST_FILE = 1001;

    private WebView webView;
    private Bridge bridge;
    private ValueCallback<Uri[]> fileCallback;
    private PermissionRequest pendingPermissionRequest;
    private Uri pendingCameraUri;
    private int pendingPickMode = 0;
    private static final int REQUEST_WEB_MEDIA = 1002;

    /** 从其他 App 分享进来的文件；URL 通过 /shared/<index> 提供给页面读取。 */
    private static final class SharedFile {
        final Uri uri;
        final String name;
        final String mime;

        SharedFile(Uri uri, String name, String mime) {
            this.uri = uri;
            this.name = name;
            this.mime = mime;
        }
    }

    private volatile List<SharedFile> sharedFiles = Collections.emptyList();
    private String pendingShareText = "";
    private boolean pendingShare = false;
    /** 本次待注入分享在 sharedFiles 中的起始下标；sharedFiles 只增不减以保证已交付 URL 稳定。 */
    private int pendingShareFileStart = 0;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        getWindow().setStatusBarColor(Color.parseColor("#151517"));
        getWindow().setNavigationBarColor(Color.parseColor("#151517"));
        getWindow().setSoftInputMode(android.view.WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE);
        if (Build.VERSION.SDK_INT >= 23) {
            getWindow().getDecorView().setSystemUiVisibility(0);
        }

        webView = new WebView(this);
        webView.setBackgroundColor(Color.parseColor("#151517"));
        FrameLayout container = new FrameLayout(this);
        container.setBackgroundColor(Color.parseColor("#151517"));
        container.addView(webView, new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT));
        setContentView(container);

        WebSettings settings = webView.getSettings();
        settings.setJavaScriptEnabled(true);
        settings.setDomStorageEnabled(true);
        settings.setDatabaseEnabled(true);
        settings.setAllowFileAccess(false);
        settings.setAllowContentAccess(true);
        settings.setJavaScriptCanOpenWindowsAutomatically(true);
        settings.setSupportMultipleWindows(true);
        settings.setMediaPlaybackRequiresUserGesture(false);
        settings.setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);
        settings.setCacheMode(WebSettings.LOAD_DEFAULT);
        settings.setTextZoom(100);
        settings.setUserAgentString(settings.getUserAgentString() + " DeepSeekCE/0.1.0 Android");

        if ((getApplicationInfo().flags & android.content.pm.ApplicationInfo.FLAG_DEBUGGABLE) != 0) {
            WebView.setWebContentsDebuggingEnabled(true);
        }

        SecureStore secure = new SecureStore(this);
        bridge = new Bridge(this, webView, secure);
        webView.addJavascriptInterface(bridge, "DsNative");
        webView.setWebViewClient(new AssetClient());
        webView.setWebChromeClient(new ChromeClient());
        handleShareIntent(getIntent());
        loadApp();
    }

    public void loadApp() {
        webView.loadUrl(APP_URL);
    }

    public void loadPlatform(String url) {
        webView.loadUrl(url);
    }

    public String currentUrl() {
        return webView.getUrl() == null ? "" : webView.getUrl();
    }

    public boolean isAppPage() {
        return currentUrl().startsWith("https://app.deepseek/");
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        Log.d(TAG, "onNewIntent: " + intent);
        if (!handleShareIntent(intent)) {
            return;
        }
        if (isAppPage() && webView != null) {
            webView.postDelayed(this::deliverPendingShare, 250);
        } else {
            loadApp();
        }
    }

    /** 解析系统分享 Intent（ACTION_SEND / ACTION_SEND_MULTIPLE），返回是否有可注入内容。 */
    private boolean handleShareIntent(Intent intent) {
        if (intent == null || webView == null) {
            return false;
        }
        String action = intent.getAction();
        if (!Intent.ACTION_SEND.equals(action) && !Intent.ACTION_SEND_MULTIPLE.equals(action)) {
            return false;
        }
        String text = "";
        CharSequence extraText = intent.getCharSequenceExtra(Intent.EXTRA_TEXT);
        if (extraText != null) {
            text = extraText.toString();
        }
        List<Uri> uris = new ArrayList<>();
        if (Intent.ACTION_SEND.equals(action)) {
            Uri stream = streamExtra(intent);
            if (stream != null) {
                uris.add(stream);
            }
        } else {
            ArrayList<Uri> streams = streamListExtra(intent);
            if (streams != null) {
                for (Uri stream : streams) {
                    if (stream != null) {
                        uris.add(stream);
                    }
                }
            }
        }
        // 少数分享方只把 URI 放在 ClipData 里；避免遗漏
        if (uris.isEmpty()) {
            ClipData clip = intent.getClipData();
            if (clip != null) {
                for (int i = 0; i < clip.getItemCount(); i++) {
                    Uri uri = clip.getItemAt(i).getUri();
                    if (uri != null) {
                        uris.add(uri);
                    }
                }
            }
        }
        if (uris.isEmpty() && text.trim().isEmpty()) {
            return false;
        }
        pendingShareFileStart = sharedFiles.size();
        List<SharedFile> next = new ArrayList<>(sharedFiles);
        for (Uri uri : uris) {
            next.add(resolveSharedFile(uri));
        }
        sharedFiles = next;
        pendingShareText = text;
        pendingShare = true;
        Log.d(TAG, "handleShare: action=" + action + " uris=" + uris.size()
                + " text=" + (text.isEmpty() ? "no" : "yes") + " total=" + next.size());
        return true;
    }

    @SuppressWarnings("deprecation")
    private Uri streamExtra(Intent intent) {
        try {
            if (Build.VERSION.SDK_INT >= 33) {
                return intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri.class);
            }
            return intent.getParcelableExtra(Intent.EXTRA_STREAM);
        } catch (Exception error) {
            Log.w(TAG, "read stream extra failed", error);
            return null;
        }
    }

    @SuppressWarnings("deprecation")
    private ArrayList<Uri> streamListExtra(Intent intent) {
        try {
            if (Build.VERSION.SDK_INT >= 33) {
                return intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri.class);
            }
            return intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM);
        } catch (Exception error) {
            Log.w(TAG, "read stream list extra failed", error);
            return null;
        }
    }

    private SharedFile resolveSharedFile(Uri uri) {
        String mime = null;
        try {
            mime = getContentResolver().getType(uri);
        } catch (Exception ignored) {
        }
        String last = uri.getLastPathSegment();
        if (mime == null || mime.isEmpty()) {
            String ext = null;
            if (last != null) {
                int dot = last.lastIndexOf('.');
                if (dot >= 0 && dot < last.length() - 1) {
                    ext = last.substring(dot + 1);
                }
            }
            if (ext != null) {
                mime = MimeTypeMap.getSingleton().getMimeTypeFromExtension(ext.toLowerCase());
            }
        }
        if (mime == null || mime.isEmpty()) {
            mime = "application/octet-stream";
        }
        String name = null;
        try (Cursor cursor = getContentResolver().query(uri,
                new String[]{OpenableColumns.DISPLAY_NAME}, null, null, null)) {
            if (cursor != null && cursor.moveToFirst()) {
                int index = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME);
                if (index >= 0) {
                    name = cursor.getString(index);
                }
            }
        } catch (Exception ignored) {
        }
        if (name == null || name.trim().isEmpty()) {
            name = last == null || last.isEmpty() ? "shared" : last;
        }
        name = name.replace('/', '_').replace('\\', '_').trim();
        if (name.isEmpty()) {
            name = "shared";
        }
        // 文件名缺少扩展名时按 MIME 补一个，后续复用与选择文件相同的上传校验。
        if (name.lastIndexOf('.') <= 0) {
            String ext = MimeTypeMap.getSingleton().getExtensionFromMimeType(mime);
            if (ext != null && !ext.isEmpty()) {
                name = name + "." + ext;
            }
        }
        return new SharedFile(uri, name, mime);
    }

    /** 将待处理的分享内容交给页面 bridge；页面尚未就绪时稍后重试。 */
    private void deliverPendingShare() {
        if (!pendingShare || webView == null || !isAppPage()) {
            return;
        }
        try {
            List<SharedFile> files = sharedFiles;
            JSONObject payload = new JSONObject();
            payload.put("text", pendingShareText == null ? "" : pendingShareText);
            JSONArray array = new JSONArray();
            for (int i = pendingShareFileStart; i < files.size(); i++) {
                SharedFile file = files.get(i);
                JSONObject item = new JSONObject();
                item.put("name", file.name);
                item.put("mime", file.mime);
                item.put("url", "/shared/" + i);
                array.put(item);
            }
            payload.put("files", array);
            Log.d(TAG, "deliverShare: files=" + (files.size() - pendingShareFileStart)
                    + " text=" + (pendingShareText == null || pendingShareText.isEmpty() ? "no" : "yes"));
            pendingShare = false;
            String script = "window.__dsReceiveShare ? window.__dsReceiveShare("
                    + JSONObject.quote(payload.toString()) + ") : false";
            webView.evaluateJavascript(script, value -> {
                if (!"true".equals(value)) {
                    pendingShare = true;
                    if (isAppPage()) {
                        webView.postDelayed(this::deliverPendingShare, 400);
                    }
                }
            });
        } catch (Exception error) {
            Log.w(TAG, "deliver share failed", error);
            pendingShare = false;
        }
    }

    @Override
    public void onBackPressed() {
        String url = currentUrl();
        if (url.contains("platform.deepseek.com")) {
            loadApp();
            return;
        }
        webView.evaluateJavascript("(window.__dsAndroidBack && window.__dsAndroidBack()) || false", value -> {
            if ("true".equals(value)) {
                return;
            }
            if (webView.canGoBack()) {
                webView.goBack();
            } else {
                MainActivity.super.onBackPressed();
            }
        });
    }

    @Override
    protected void onDestroy() {
        if (bridge != null) {
            bridge.shutdown();
        }
        if (webView != null) {
            webView.removeJavascriptInterface("DsNative");
            webView.destroy();
        }
        super.onDestroy();
    }

    private final class AssetClient extends WebViewClient {
        @Override
        public WebResourceResponse shouldInterceptRequest(WebView view, WebResourceRequest request) {
            return intercept(request.getUrl());
        }

        @Override
        @SuppressWarnings("deprecation")
        public WebResourceResponse shouldInterceptRequest(WebView view, String url) {
            return intercept(Uri.parse(url));
        }

        private WebResourceResponse intercept(Uri uri) {
            if (!"https".equals(uri.getScheme()) || !"app.deepseek".equals(uri.getHost())) {
                return null;
            }
            try {
                String path = uri.getPath();
                if (path != null && path.startsWith("/shared/")) {
                    return interceptShared(path);
                }
                if (path == null || path.isEmpty() || "/".equals(path)) path = "/index.html";
                while (path.startsWith("/")) path = path.substring(1);
                if ("bridge.js".equals(path)) {
                    return new WebResourceResponse("application/javascript", "utf-8", getAssets().open("bridge.js"));
                }
                if ("index.html".equals(path)) {
                    String html = readText("demo/index.html");
                    String tag = "<script src=\"https://app.deepseek/bridge.js\"></script>";
                    int head = html.indexOf("<head>");
                    if (head >= 0) {
                        html = html.substring(0, head + 6) + tag + html.substring(head + 6);
                    } else {
                        html = tag + html;
                    }
                    Map<String, String> headers = new HashMap<>();
                    headers.put("Cache-Control", "no-cache");
                    return new WebResourceResponse("text/html", "utf-8", 200, "OK", headers,
                            new ByteArrayInputStream(html.getBytes(StandardCharsets.UTF_8)));
                }
                String assetPath = "demo/" + path;
                try {
                    InputStream stream = getAssets().open(assetPath);
                    return new WebResourceResponse(mimeOf(path), "utf-8", stream);
                } catch (IOException missing) {
                    return new WebResourceResponse("text/plain", "utf-8", 404, "Not Found", null,
                            new ByteArrayInputStream("Not found".getBytes(StandardCharsets.UTF_8)));
                }
            } catch (Exception error) {
                Log.w(TAG, "asset intercept failed", error);
                return null;
            }
        }

        private WebResourceResponse interceptShared(String path) {
            try {
                int id = Integer.parseInt(path.substring("/shared/".length()));
                List<SharedFile> files = sharedFiles;
                if (id < 0 || id >= files.size()) {
                    throw new IOException("shared index out of range: " + id);
                }
                SharedFile file = files.get(id);
                InputStream stream = getContentResolver().openInputStream(file.uri);
                if (stream == null) {
                    throw new IOException("shared stream unavailable: " + file.name);
                }
                Map<String, String> headers = new HashMap<>();
                headers.put("Cache-Control", "no-store");
                return new WebResourceResponse(file.mime, null, 200, "OK", headers, stream);
            } catch (Exception error) {
                Log.w(TAG, "shared file intercept failed: " + error);
                return new WebResourceResponse("text/plain", "utf-8", 404, "Not Found", null,
                        new ByteArrayInputStream("Not found".getBytes(StandardCharsets.UTF_8)));
            }
        }

        @Override
        public void onPageFinished(WebView view, String url) {
            super.onPageFinished(view, url);
            injectBridge();
            if (url != null && url.startsWith("https://app.deepseek/") && pendingShare) {
                deliverPendingShare();
            }
        }

        @Override
        public void onReceivedError(WebView view, WebResourceRequest request, android.webkit.WebResourceError error) {
            super.onReceivedError(view, request, error);
            Log.w(TAG, "web error: " + request.getUrl() + " " + error.getDescription());
        }
    }

    private final class ChromeClient extends WebChromeClient {
        @Override
        public void onPermissionRequest(PermissionRequest request) {
            runOnUiThread(() -> {
                if (!currentUrl().startsWith("https://app.deepseek/")) {
                    request.deny();
                    return;
                }
                boolean needAudio = false;
                boolean needVideo = false;
                for (String resource : request.getResources()) {
                    if (PermissionRequest.RESOURCE_AUDIO_CAPTURE.equals(resource)) needAudio = true;
                    if (PermissionRequest.RESOURCE_VIDEO_CAPTURE.equals(resource)) needVideo = true;
                }
                ArrayList<String> missing = new ArrayList<>();
                if (needAudio && checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                    missing.add(Manifest.permission.RECORD_AUDIO);
                }
                if (needVideo && checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) {
                    missing.add(Manifest.permission.CAMERA);
                }
                if (!missing.isEmpty()) {
                    pendingPermissionRequest = request;
                    requestPermissions(missing.toArray(new String[0]), REQUEST_WEB_MEDIA);
                    return;
                }
                request.grant(request.getResources());
            });
        }

        @Override
        public boolean onCreateWindow(WebView view, boolean isDialog, boolean isUserGesture, android.os.Message resultMsg) {
            WebView.HitTestResult result = view.getHitTestResult();
            String url = result == null ? null : result.getExtra();
            if (url != null && (url.startsWith("https://") || url.startsWith("http://"))) {
                view.loadUrl(url);
                return true;
            }
            return false;
        }

        @Override
        public boolean onShowFileChooser(WebView view, ValueCallback<Uri[]> callback, FileChooserParams params) {
            if (fileCallback != null) fileCallback.onReceiveValue(null);
            fileCallback = callback;
            final boolean allowMultiple = params != null && params.getMode() == FileChooserParams.MODE_OPEN_MULTIPLE;
            final String[] acceptTypes = params != null ? params.getAcceptTypes() : null;
            final boolean imageOnly = params != null && params.getMode() == FileChooserParams.MODE_OPEN &&
                    acceptTypes != null && acceptTypes.length == 1 &&
                    acceptTypes[0] != null && "image/*".equalsIgnoreCase(acceptTypes[0].trim());
            if (imageOnly) {
                // 仅选择图片（如识别相册里的同步二维码）：直接打开相册/图片选择器，不再弹上传类型选择。
                pendingPickMode = 2;
                try {
                    Intent pick = new Intent(Intent.ACTION_GET_CONTENT);
                    pick.addCategory(Intent.CATEGORY_OPENABLE);
                    pick.setType("image/*");
                    startActivityForResult(Intent.createChooser(pick, "选择二维码图片"), REQUEST_FILE);
                } catch (Exception error) {
                    Toast.makeText(MainActivity.this, "无法打开相册：" + error.getMessage(), Toast.LENGTH_SHORT).show();
                    if (fileCallback != null) {
                        fileCallback.onReceiveValue(null);
                        fileCallback = null;
                    }
                }
                return true;
            }
            final String[] options = new String[]{"拍照", "相册", "文件"};
            new AlertDialog.Builder(MainActivity.this)
                    .setTitle("上传")
                    .setItems(options, (dialog, which) -> {
                        try {
                            if (which == 0) {
                                pendingPickMode = 1;
                                ContentValues values = new ContentValues();
                                values.put(MediaStore.Images.Media.DISPLAY_NAME, "dsce_" + System.currentTimeMillis() + ".jpg");
                                values.put(MediaStore.Images.Media.MIME_TYPE, "image/jpeg");
                                values.put(MediaStore.Images.Media.RELATIVE_PATH, Environment.DIRECTORY_PICTURES + "/DeepSeek CE");
                                pendingCameraUri = getContentResolver().insert(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, values);
                                if (pendingCameraUri == null) throw new IllegalStateException("无法创建相机输出文件");
                                Intent capture = new Intent(MediaStore.ACTION_IMAGE_CAPTURE);
                                capture.putExtra(MediaStore.EXTRA_OUTPUT, pendingCameraUri);
                                startActivityForResult(capture, REQUEST_FILE);
                            } else if (which == 1) {
                                pendingPickMode = 2;
                                Intent pick = new Intent(Intent.ACTION_GET_CONTENT);
                                pick.addCategory(Intent.CATEGORY_OPENABLE);
                                pick.setType("image/*");
                                if (allowMultiple) pick.putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true);
                                startActivityForResult(Intent.createChooser(pick, "选择图片"), REQUEST_FILE);
                            } else {
                                pendingPickMode = 3;
                                Intent pick = new Intent(Intent.ACTION_OPEN_DOCUMENT);
                                pick.addCategory(Intent.CATEGORY_OPENABLE);
                                pick.setType("*/*");
                                if (allowMultiple) pick.putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true);
                                startActivityForResult(Intent.createChooser(pick, "选择文件"), REQUEST_FILE);
                            }
                        } catch (Exception error) {
                            Toast.makeText(MainActivity.this, "无法打开选择器：" + error.getMessage(), Toast.LENGTH_SHORT).show();
                            if (fileCallback != null) {
                                fileCallback.onReceiveValue(null);
                                fileCallback = null;
                            }
                        }
                    })
                    .setOnCancelListener(dialog -> {
                        if (fileCallback != null) {
                            fileCallback.onReceiveValue(null);
                            fileCallback = null;
                        }
                    })
                    .show();
            return true;
        }

        @Override
        public boolean onConsoleMessage(android.webkit.ConsoleMessage message) {
            Log.d(TAG, message.message() + " @" + message.lineNumber());
            return true;
        }
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == REQUEST_WEB_MEDIA && pendingPermissionRequest != null) {
            PermissionRequest request = pendingPermissionRequest;
            pendingPermissionRequest = null;
            boolean allGranted = grantResults.length > 0;
            for (int result : grantResults) {
                if (result != PackageManager.PERMISSION_GRANTED) {
                    allGranted = false;
                    break;
                }
            }
            if (allGranted) {
                request.grant(request.getResources());
            } else {
                request.deny();
            }
        }
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        if (requestCode == REQUEST_FILE) {
            Uri[] results = null;
            if (resultCode == RESULT_OK) {
                if (pendingPickMode == 1 && pendingCameraUri != null) {
                    results = new Uri[]{pendingCameraUri};
                } else if (data != null && data.getClipData() != null) {
                    int count = data.getClipData().getItemCount();
                    results = new Uri[count];
                    for (int i = 0; i < count; i++) results[i] = data.getClipData().getItemAt(i).getUri();
                } else if (data != null && data.getData() != null) {
                    results = new Uri[]{data.getData()};
                }
            }
            if (results == null && pendingPickMode == 1 && pendingCameraUri != null) {
                try { getContentResolver().delete(pendingCameraUri, null, null); } catch (Exception ignored) {}
            }
            pendingCameraUri = null;
            pendingPickMode = 0;
            if (fileCallback != null) {
                fileCallback.onReceiveValue(results);
                fileCallback = null;
            }
            return;
        }
        super.onActivityResult(requestCode, resultCode, data);
    }

    private void injectBridge() {
        try {
            String script = "if (!window.__dsAndroidBridge) {" + readText("bridge.js") + "}";
            webView.evaluateJavascript(script, null);
        } catch (Exception error) {
            Log.w(TAG, "bridge inject failed", error);
        }
    }

    private String readText(String name) throws IOException {
        try (InputStream in = getAssets().open(name)) {
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buffer = new byte[8192];
            int read;
            while ((read = in.read(buffer)) != -1) out.write(buffer, 0, read);
            return out.toString("UTF-8");
        }
    }

    private static String mimeOf(String path) {
        String lower = path.toLowerCase();
        if (lower.endsWith(".html") || lower.endsWith(".htm")) return "text/html";
        if (lower.endsWith(".js") || lower.endsWith(".mjs")) return "application/javascript";
        if (lower.endsWith(".css")) return "text/css";
        if (lower.endsWith(".json")) return "application/json";
        if (lower.endsWith(".svg")) return "image/svg+xml";
        if (lower.endsWith(".png")) return "image/png";
        if (lower.endsWith(".jpg") || lower.endsWith(".jpeg")) return "image/jpeg";
        if (lower.endsWith(".gif")) return "image/gif";
        if (lower.endsWith(".webp")) return "image/webp";
        if (lower.endsWith(".ico")) return "image/x-icon";
        if (lower.endsWith(".woff2")) return "font/woff2";
        if (lower.endsWith(".woff")) return "font/woff";
        if (lower.endsWith(".ttf")) return "font/ttf";
        if (lower.endsWith(".otf")) return "font/otf";
        if (lower.endsWith(".txt") || lower.endsWith(".md")) return "text/plain";
        return "application/octet-stream";
    }
}
