using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DeepSeekChat.Core;

namespace DeepSeekChat.Bridge;

/// <summary>
/// 局域网扫码同步：本机作为被扫码端时启动临时 TCP/HTTP 服务，作为扫码端时向对方 POST 同步包。
/// 只传聊天记录/附件同步包，不接触 API Key、账号信息与设置。
/// </summary>
public sealed class LanSync
{
    private const long MaxBundleBytes = 512L * 1024 * 1024;
    private const int ChunkBytes = 128 * 1024;
    private static readonly Regex TokenPattern = new("^[A-Za-z0-9_-]{16,128}$", RegexOptions.Compiled);
    private static readonly Regex HostnamePattern = new(
        @"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$",
        RegexOptions.Compiled);

    private readonly Action<string, object?> _emit;
    private readonly string? _tempDir;
    private readonly object _gate = new();

    private long _generation;
    private FileStream? _hostUpload;
    private string? _hostUploadPath;
    private bool _hostFailed;
    private TcpListener? _hostListener;
    private CancellationTokenSource? _hostCts;
    private FileStream? _joinUpload;
    private string? _joinUploadPath;
    private bool _joinFailed;
    private TcpClient? _joinClient;
    private CancellationTokenSource? _joinCts;

    public LanSync(Action<string, object?> emit)
    {
        _emit = emit;
        _tempDir = ResolveTempDir();
        if (_tempDir is null)
        {
            MainWindow.Log("lan sync unavailable: no writable temp directory");
            return;
        }
        try
        {
            foreach (var file in Directory.EnumerateFiles(_tempDir))
            {
                File.Delete(file);
            }
        }
        catch
        {
            // 残留临时文件不影响使用
        }
    }

    public Dictionary<string, object?> BeginHost()
    {
        StopAll();
        lock (_gate)
        {
            try
            {
                if (_tempDir is null)
                {
                    return Err("io");
                }
                _hostUploadPath = NewTempPath("host-upload");
                _hostUpload = new FileStream(_hostUploadPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                _hostFailed = false;
                return Ok();
            }
            catch (Exception error)
            {
                MainWindow.Log("lan sync begin host failed: " + error.Message);
                _hostFailed = true;
                return Err("io");
            }
        }
    }

    public void AppendHostChunk(string base64)
    {
        if (string.IsNullOrEmpty(base64))
        {
            return;
        }
        lock (_gate)
        {
            if (_hostUpload is null || _hostFailed)
            {
                return;
            }
            try
            {
                _hostUpload.Write(Convert.FromBase64String(base64));
            }
            catch (Exception error)
            {
                MainWindow.Log("lan sync host chunk failed: " + error.Message);
                _hostFailed = true;
            }
        }
    }

    public Dictionary<string, object?> EndHost()
    {
        lock (_gate)
        {
            try
            {
                _hostUpload?.Dispose();
                _hostUpload = null;
                if (_hostFailed || _hostUploadPath is null || !File.Exists(_hostUploadPath))
                {
                    return Err("io");
                }
                long length = new FileInfo(_hostUploadPath).Length;
                if (length <= 0)
                {
                    return Err("io");
                }
                if (length > MaxBundleBytes)
                {
                    return Err("tooLarge");
                }
                List<string> ips = FindLanIpv4s();
                if (ips.Count == 0)
                {
                    return Err("noNetwork");
                }
                string token = RandomToken();
                var listener = new TcpListener(IPAddress.Any, 0);
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                _hostListener = listener;
                _hostCts = cts;
                long generation = _generation;
                string bundlePath = _hostUploadPath;
                _ = Task.Run(() => ServeHostAsync(generation, listener, bundlePath, token, cts.Token));
                var urls = ips.Select(ip => $"http://{ip}:{port}/sync/{token}").ToList();
                return new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["url"] = urls[0],
                    ["urls"] = urls,
                };
            }
            catch (Exception error)
            {
                MainWindow.Log("lan sync end host failed: " + error.Message);
                return Err("io");
            }
        }
    }

    public Dictionary<string, object?> BeginJoin()
    {
        StopAll();
        lock (_gate)
        {
            try
            {
                if (_tempDir is null)
                {
                    return Err("io");
                }
                _joinUploadPath = NewTempPath("join-upload");
                _joinUpload = new FileStream(_joinUploadPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                _joinFailed = false;
                return Ok();
            }
            catch (Exception error)
            {
                MainWindow.Log("lan sync begin join failed: " + error.Message);
                _joinFailed = true;
                return Err("io");
            }
        }
    }

    public void AppendJoinChunk(string base64)
    {
        if (string.IsNullOrEmpty(base64))
        {
            return;
        }
        lock (_gate)
        {
            if (_joinUpload is null || _joinFailed)
            {
                return;
            }
            try
            {
                _joinUpload.Write(Convert.FromBase64String(base64));
            }
            catch (Exception error)
            {
                MainWindow.Log("lan sync join chunk failed: " + error.Message);
                _joinFailed = true;
            }
        }
    }

    public async Task<Dictionary<string, object?>> JoinAsync(string rawUrl)
    {
        string uploadPath;
        long generation;
        (string Host, int Port, string Path)? target;
        lock (_gate)
        {
            try
            {
                _joinUpload?.Dispose();
            }
            catch
            {
                // 忽略关闭失败
            }
            _joinUpload = null;
            if (_joinFailed || _joinUploadPath is null || !File.Exists(_joinUploadPath))
            {
                return Err("io");
            }
            long length = new FileInfo(_joinUploadPath).Length;
            if (length <= 0)
            {
                return Err("io");
            }
            if (length > MaxBundleBytes)
            {
                return Err("tooLarge");
            }
            target = ParseSyncUrl(rawUrl);
            if (target is null)
            {
                return Err("invalidUrl");
            }
            uploadPath = _joinUploadPath;
            generation = _generation;
        }

        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var client = new TcpClient();
        string? incoming = null;
        lock (_gate)
        {
            _joinCts = cts;
            _joinClient = client;
        }
        try
        {
            if (!IsCurrent(generation))
            {
                return Err("canceled");
            }
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                connectCts.CancelAfter(TimeSpan.FromSeconds(10));
                await client.ConnectAsync(target.Value.Host, target.Value.Port, connectCts.Token).ConfigureAwait(false);
            }
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();
            long uploadLength = new FileInfo(uploadPath).Length;
            string head = $"POST {target.Value.Path} HTTP/1.1\r\nHost: {target.Value.Host}:{target.Value.Port}\r\nContent-Type: application/zip\r\nContent-Length: {uploadLength}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cts.Token).ConfigureAwait(false);
            await using (var upload = new FileStream(uploadPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await upload.CopyToAsync(stream, ChunkBytes, cts.Token).ConfigureAwait(false);
            }
            await stream.FlushAsync(cts.Token).ConfigureAwait(false);
            var reader = new NetReader(stream);
            string? responseHead = await reader.ReadHeadAsync(cts.Token).ConfigureAwait(false);
            if (responseHead is null)
            {
                return Err("io");
            }
            var response = ParseHttpHead(responseHead);
            if (response is null || !response.Value.Status.Equals("200", StringComparison.Ordinal))
            {
                return Err("http");
            }
            long contentLength = ParseLength(response.Value.Headers.GetValueOrDefault("content-length"));
            if (contentLength <= 0 || contentLength > MaxBundleBytes)
            {
                return Err("io");
            }
            incoming = NewTempPath("join-incoming");
            await using (var output = new FileStream(incoming, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await reader.CopyExactlyToAsync(output, contentLength, cts.Token).ConfigureAwait(false);
            }
            if (!IsCurrent(generation))
            {
                return Err("canceled");
            }
            await EmitFileAsync(generation, incoming, "sync.data", cts.Token).ConfigureAwait(false);
            return Ok();
        }
        catch (OperationCanceledException)
        {
            return Err(IsCurrent(generation) ? "timeout" : "canceled");
        }
        catch (SocketException)
        {
            return Err(IsCurrent(generation) ? "unreachable" : "canceled");
        }
        catch (Exception error)
        {
            MainWindow.Log("lan sync join failed: " + error.Message);
            return Err(IsCurrent(generation) ? "io" : "canceled");
        }
        finally
        {
            try
            {
                client.Close();
            }
            catch
            {
                // 忽略关闭失败
            }
            lock (_gate)
            {
                if (ReferenceEquals(_joinClient, client))
                {
                    _joinClient = null;
                }
                if (ReferenceEquals(_joinCts, cts))
                {
                    _joinCts = null;
                }
            }
            cts.Dispose();
            TryDelete(incoming);
            TryDelete(uploadPath);
        }
    }

    private async Task ServeHostAsync(long generation, TcpListener listener, string bundlePath, string token, CancellationToken ct)
    {
        bool failed = false;
        try
        {
            while (IsCurrent(generation) && !ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    acceptCts.CancelAfter(TimeSpan.FromSeconds(60));
                    client = await listener.AcceptTcpClientAsync(acceptCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    continue;
                }
                catch (Exception)
                {
                    break;
                }
                using (client)
                {
                    client.NoDelay = true;
                    try
                    {
                        if (await HandleHostClientAsync(generation, client.GetStream(), bundlePath, token, ct).ConfigureAwait(false))
                        {
                            break;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception error)
                    {
                        MainWindow.Log("lan sync host client failed: " + error.Message);
                    }
                }
            }
        }
        catch (Exception error)
        {
            failed = true;
            MainWindow.Log("lan sync host server failed: " + error.Message);
        }
        finally
        {
            try
            {
                listener.Stop();
            }
            catch
            {
                // 忽略关闭失败
            }
            lock (_gate)
            {
                if (ReferenceEquals(_hostListener, listener))
                {
                    _hostListener = null;
                }
            }
            TryDelete(bundlePath);
            if ((failed || ct.IsCancellationRequested) && IsCurrent(generation))
            {
                Emit("sync.data.error", new Dictionary<string, object?> { ["error"] = failed ? "io" : "timeout" });
            }
        }
    }

    private async Task<bool> HandleHostClientAsync(long generation, NetworkStream stream, string bundlePath, string token, CancellationToken ct)
    {
        var reader = new NetReader(stream);
        string? headText = await reader.ReadHeadAsync(ct).ConfigureAwait(false);
        if (headText is null)
        {
            await RespondTextAsync(stream, 400, "Bad Request", "bad request", ct).ConfigureAwait(false);
            return false;
        }
        var request = ParseRequestHead(headText);
        if (request is null)
        {
            await RespondTextAsync(stream, 400, "Bad Request", "bad request", ct).ConfigureAwait(false);
            return false;
        }
        bool expectedPath = request.Value.Path.Equals("/sync/" + token, StringComparison.Ordinal);
        if (!expectedPath || !request.Value.Method.Equals("POST", StringComparison.Ordinal))
        {
            await RespondTextAsync(stream, expectedPath ? 405 : 404, expectedPath ? "Method Not Allowed" : "Not Found", "not found", ct).ConfigureAwait(false);
            return false;
        }
        long contentLength = ParseLength(request.Value.Headers.GetValueOrDefault("content-length"));
        if (contentLength <= 0)
        {
            await RespondTextAsync(stream, 400, "Bad Request", "missing length", ct).ConfigureAwait(false);
            return false;
        }
        if (contentLength > MaxBundleBytes)
        {
            await RespondTextAsync(stream, 413, "Payload Too Large", "too large", ct).ConfigureAwait(false);
            return false;
        }
        string incoming = NewTempPath("host-incoming");
        try
        {
            await using (var output = new FileStream(incoming, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await reader.CopyExactlyToAsync(output, contentLength, ct).ConfigureAwait(false);
            }
            MainWindow.Log($"lan sync host request read={contentLength}, readerRemaining={reader.Remaining}, socketAvailable={stream.Socket.Available}");
            long bundleLength = new FileInfo(bundlePath).Length;
            MainWindow.Log($"lan sync host sending response: {bundleLength} bytes");
            string responseHead = $"HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nContent-Length: {bundleLength}\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(responseHead), ct).ConfigureAwait(false);
            long sentBytes = 0;
            await using (var bundle = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                byte[] buffer = new byte[ChunkBytes];
                int read;
                while ((read = await bundle.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    sentBytes += read;
                }
            }
            await stream.FlushAsync(ct).ConfigureAwait(false);
            MainWindow.Log($"lan sync host response flushed: {sentBytes}/{bundleLength} bytes");
            // 等对端按 Content-Length 读完响应并关闭连接后再通知前端合并。若提前发送 sync.data，
            // 前端会立刻 sync.cancel，而慢速客户端（如 Android 模拟器）可能还没读完 300KB 响应，
            // 导致末尾若干字节丢失；也不要提前 Shutdown(Send)，避免 FIN 与尾部数据竞争。
            try
            {
                using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                byte[] drain = new byte[1];
                int drained = await stream.ReadAsync(drain.AsMemory(0, 1), drainCts.Token).ConfigureAwait(false);
                MainWindow.Log($"lan sync host client finished reading response: read={drained}");
            }
            catch (OperationCanceledException)
            {
                MainWindow.Log("lan sync host response wait timed out");
            }
            catch
            {
                // 对端提前断开不影响本次同步
            }
            if (IsCurrent(generation))
            {
                await EmitFileAsync(generation, incoming, "sync.data", ct).ConfigureAwait(false);
            }
            MainWindow.Log("lan sync host response handling complete");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            MainWindow.Log("lan sync host request failed: " + error.Message);
            try
            {
                await RespondTextAsync(stream, 400, "Bad Request", "io", ct).ConfigureAwait(false);
            }
            catch
            {
                // 对端可能已断开
            }
            return false;
        }
        finally
        {
            TryDelete(incoming);
        }
    }

    private async Task EmitFileAsync(long generation, string path, string prefix, CancellationToken ct)
    {
        long total = new FileInfo(path).Length;
        Emit(prefix + ".begin", new Dictionary<string, object?> { ["size"] = total });
        long sent = 0;
        try
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] buffer = new byte[ChunkBytes];
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                if (!IsCurrent(generation))
                {
                    return;
                }
                Emit(prefix + ".chunk", new Dictionary<string, object?> { ["data"] = Convert.ToBase64String(buffer, 0, read) });
                sent += read;
            }
        }
        catch (Exception error)
        {
            MainWindow.Log("lan sync emit file failed: " + error.Message);
            if (IsCurrent(generation))
            {
                Emit(prefix + ".error", new Dictionary<string, object?> { ["error"] = "io" });
            }
            return;
        }
        if (!IsCurrent(generation))
        {
            return;
        }
        Emit(prefix + ".end", new Dictionary<string, object?> { ["size"] = sent });
    }

    private void Emit(string type, Dictionary<string, object?> payload)
    {
        try
        {
            _emit(type, payload);
        }
        catch (Exception error)
        {
            MainWindow.Log("lan sync emit failed: " + error.Message);
        }
    }

    public void StopAll()
    {
        TcpListener? listener;
        TcpClient? client;
        CancellationTokenSource? hostCts;
        CancellationTokenSource? joinCts;
        FileStream? hostUpload;
        FileStream? joinUpload;
        string? hostPath;
        string? joinPath;
        lock (_gate)
        {
            _generation += 1;
            listener = _hostListener;
            _hostListener = null;
            client = _joinClient;
            _joinClient = null;
            hostCts = _hostCts;
            _hostCts = null;
            joinCts = _joinCts;
            _joinCts = null;
            hostUpload = _hostUpload;
            _hostUpload = null;
            joinUpload = _joinUpload;
            _joinUpload = null;
            hostPath = _hostUploadPath;
            _hostUploadPath = null;
            joinPath = _joinUploadPath;
            _joinUploadPath = null;
            _hostFailed = true;
            _joinFailed = true;
        }
        try
        {
            hostCts?.Cancel();
        }
        catch
        {
            // 忽略取消失败
        }
        try
        {
            joinCts?.Cancel();
        }
        catch
        {
            // 忽略取消失败
        }
        try
        {
            listener?.Stop();
        }
        catch
        {
            // 忽略关闭失败
        }
        try
        {
            client?.Close();
        }
        catch
        {
            // 忽略关闭失败
        }
        try
        {
            hostUpload?.Dispose();
        }
        catch
        {
            // 忽略关闭失败
        }
        try
        {
            joinUpload?.Dispose();
        }
        catch
        {
            // 忽略关闭失败
        }
        hostCts?.Dispose();
        joinCts?.Dispose();
        TryDelete(hostPath);
        TryDelete(joinPath);
    }

    private bool IsCurrent(long generation)
    {
        lock (_gate)
        {
            return generation == _generation;
        }
    }

    private string NewTempPath(string prefix) =>
        Path.Combine(_tempDir!, prefix + "-" + Guid.NewGuid().ToString("N") + ".zip");

    /// <summary>
    /// 临时包优先放应用数据目录（便携模式与受限环境最稳），不可写时退到系统临时目录。
    /// 同步临时目录初始化失败不能让整个应用启动失败。
    /// </summary>
    private static string? ResolveTempDir()
    {
        var candidates = new[]
        {
            Path.Combine(AppPaths.DataRoot, "lan-sync-tmp"),
            Path.Combine(Path.GetTempPath(), "DeepSeekCE-lan-sync"),
        };
        foreach (var candidate in candidates)
        {
            try
            {
                Directory.CreateDirectory(candidate);
                return candidate;
            }
            catch (Exception error)
            {
                MainWindow.Log($"lan sync temp dir unavailable ({candidate}): {error.Message}");
            }
        }
        return null;
    }

    private static void TryDelete(string? path)
    {
        if (path is null)
        {
            return;
        }
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 临时文件清理失败不影响同步
        }
    }

    private static Dictionary<string, object?> Ok() => new() { ["ok"] = true };

    private static Dictionary<string, object?> Err(string code) =>
        new() { ["ok"] = false, ["error"] = code };

    private static string RandomToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static async Task RespondTextAsync(NetworkStream stream, int code, string reason, string message, CancellationToken ct)
    {
        byte[] body = Encoding.UTF8.GetBytes(message);
        string head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static long ParseLength(string? value) =>
        long.TryParse(value?.Trim(), out long length) ? length : -1;

    private static (string Method, string Path, Dictionary<string, string> Headers)? ParseRequestHead(string text)
    {
        string[] lines = text.Split("\r\n");
        if (lines.Length == 0)
        {
            return null;
        }
        string[] request = lines[0].Split(' ');
        if (request.Length < 2)
        {
            return null;
        }
        return (request[0], request[1], ReadHeaders(lines));
    }

    private static (string Status, Dictionary<string, string> Headers)? ParseHttpHead(string text)
    {
        string[] lines = text.Split("\r\n");
        if (lines.Length == 0)
        {
            return null;
        }
        string[] status = lines[0].Split(' ');
        if (status.Length < 2)
        {
            return null;
        }
        return (status[1], ReadHeaders(lines));
    }

    private static Dictionary<string, string> ReadHeaders(string[] lines)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 1; index < lines.Length; index += 1)
        {
            string line = lines[index];
            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }
            headers[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
        }
        return headers;
    }

    private static (string Host, int Port, string Path)? ParseSyncUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return null;
        }
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return null;
        }
        string host = uri.DnsSafeHost;
        int port = uri.Port;
        string path = uri.AbsolutePath;
        if (string.IsNullOrEmpty(host) || port <= 0 || port > 65535)
        {
            return null;
        }
        if (path.EndsWith('/'))
        {
            path = path[..^1];
        }
        if (!path.StartsWith("/sync/", StringComparison.Ordinal))
        {
            return null;
        }
        string token = path[6..];
        if (!TokenPattern.IsMatch(token) || !IsAllowedLanHost(host))
        {
            return null;
        }
        return (host, port, path);
    }

    private static bool IsAllowedLanHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (IPAddress.TryParse(host, out IPAddress? address))
        {
            if (address.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }
            byte[] bytes = address.GetAddressBytes();
            // 不限定私网：USB 网络共享、VPN、CGNAT、端口映射/公网直连都允许；
            // 连接由用户扫码/手动输入触发，且路径带 128 位随机令牌。仅排除 0/8 与组播/保留段。
            return bytes[0] != 0 && bytes[0] < 224;
        }
        // 也支持主机名，方便 VPN 的 MagicDNS / 内网 DNS 名称。
        return host.Length <= 253 && HostnamePattern.IsMatch(host);
    }

    private static bool IsPrivateIpv4(IPAddress address, bool allowLinkLocal)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }
        byte[] bytes = address.GetAddressBytes();
        if (bytes[0] == 10)
        {
            return true;
        }
        if (bytes[0] == 192 && bytes[1] == 168)
        {
            return true;
        }
        if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
        {
            return true;
        }
        if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127)
        {
            return true;
        }
        return allowLinkLocal && bytes[0] == 169 && bytes[1] == 254;
    }

    private static List<string> FindLanIpv4s()
    {
        var candidates = new List<(int Priority, string Address)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (NetworkInterface network in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (network.OperationalStatus != OperationalStatus.Up ||
                    network.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }
                string label = (network.Name + " " + network.Description).ToLowerInvariant();
                if (label.Contains("vethernet") || label.Contains("hyper-v") ||
                    label.Contains("wsl") || label.Contains("vmware") || label.Contains("virtualbox") ||
                    label.Contains("docker") || label.Contains("loopback"))
                {
                    continue;
                }
                bool tunnel = network.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                    label.Contains("tailscale") || label.Contains("zerotier") || label.Contains("wireguard") ||
                    label.Contains("nordlynx") || label.Contains("tap") || label.Contains("vpn") || label.Contains("tun");
                bool physical = network.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                    network.NetworkInterfaceType == NetworkInterfaceType.Ethernet;
                foreach (UnicastIPAddressInformation unicast in network.GetIPProperties().UnicastAddresses)
                {
                    IPAddress address = unicast.Address;
                    if (address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }
                    byte[] bytes = address.GetAddressBytes();
                    if (bytes[0] == 0 || bytes[0] >= 224)
                    {
                        continue;
                    }
                    string ip = address.ToString();
                    if (!seen.Add(ip))
                    {
                        continue;
                    }
                    bool linkLocal = bytes[0] == 169 && bytes[1] == 254;
                    bool privateAddress = IsPrivateIpv4(address, false);
                    int priority;
                    if (linkLocal)
                    {
                        priority = physical ? 3 : 4;
                    }
                    else if (physical && privateAddress)
                    {
                        priority = 0;
                    }
                    else if (privateAddress || tunnel)
                    {
                        priority = 1;
                    }
                    else
                    {
                        priority = 2;
                    }
                    candidates.Add((priority, ip));
                }
            }
        }
        catch (Exception error)
        {
            MainWindow.Log("lan sync enumerate interfaces failed: " + error.Message);
        }
        List<string> ordered = candidates
            .OrderBy(item => item.Priority)
            .Select(item => item.Address)
            .Distinct(StringComparer.Ordinal)
            .Take(8)
            .ToList();
        if (ordered.Count > 0)
        {
            return ordered;
        }
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 65530));
            if (socket.LocalEndPoint is IPEndPoint endpoint &&
                endpoint.Address.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(endpoint.Address))
            {
                return new List<string> { endpoint.Address.ToString() };
            }
        }
        catch
        {
            // 无默认路由时继续枚举
        }
        return new List<string>();
    }

    private sealed class NetReader
    {
        private readonly Stream _stream;
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _offset;
        private int _count;

        public NetReader(Stream stream)
        {
            _stream = stream;
        }

        private async ValueTask<bool> FillAsync(CancellationToken ct)
        {
            _count = await _stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), ct).ConfigureAwait(false);
            _offset = 0;
            return _count > 0;
        }

        private async ValueTask<int> ReadByteAsync(CancellationToken ct)
        {
            if (_offset >= _count && !await FillAsync(ct).ConfigureAwait(false))
            {
                return -1;
            }
            return _buffer[_offset++];
        }

        public async Task<string?> ReadHeadAsync(CancellationToken ct)
        {
            var head = new List<byte>(512);
            int matched = 0;
            while (head.Count < 16384)
            {
                int value = await ReadByteAsync(ct).ConfigureAwait(false);
                if (value < 0)
                {
                    return null;
                }
                head.Add((byte)value);
                if (value == '\r' && (matched == 0 || matched == 2))
                {
                    matched += 1;
                }
                else if (value == '\n' && (matched == 1 || matched == 3))
                {
                    matched += 1;
                    if (matched == 4)
                    {
                        return Encoding.Latin1.GetString(head.ToArray());
                    }
                }
                else
                {
                    matched = value == '\r' ? 1 : 0;
                }
            }
            return null;
        }

        public async Task CopyExactlyToAsync(Stream target, long length, CancellationToken ct)
        {
            long remaining = length;
            while (remaining > 0)
            {
                if (_offset >= _count && !await FillAsync(ct).ConfigureAwait(false))
                {
                    throw new IOException("unexpected end of stream");
                }
                int take = (int)Math.Min(Math.Min(_count - _offset, _buffer.Length), remaining);
                await target.WriteAsync(_buffer.AsMemory(_offset, take), ct).ConfigureAwait(false);
                _offset += take;
                remaining -= take;
            }
        }

        public int Remaining => _count - _offset;
    }
}
