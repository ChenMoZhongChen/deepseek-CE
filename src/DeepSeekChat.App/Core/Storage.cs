using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeepSeekChat.Core;

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };
}

public static class ChatStore
{
    public static IReadOnlyList<SessionSummary> List()
    {
        var list = new List<SessionSummary>();
        foreach (var file in Directory.EnumerateFiles(AppPaths.SessionsDir, "*.json"))
        {
            try
            {
                var session = JsonSerializer.Deserialize<ChatSession>(File.ReadAllText(file), JsonDefaults.Options);
                if (session is null)
                {
                    continue;
                }

                list.Add(new SessionSummary(session.Id, session.Title, session.CreatedAt, session.UpdatedAt, session.Messages.Count));
            }
            catch
            {
                // 单个损坏的会话文件不影响列表
            }
        }

        return list.OrderByDescending(item => item.UpdatedAt).ToList();
    }

    public static ChatSession Create()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var session = new ChatSession { CreatedAt = now, UpdatedAt = now };
        return session;
    }

    public static ChatSession? Load(string id)
    {
        var path = PathFor(id);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ChatSession>(File.ReadAllText(path), JsonDefaults.Options);
        }
        catch
        {
            return null;
        }
    }

    public static IReadOnlyList<ChatSession> LoadAll()
    {
        var list = new List<ChatSession>();
        foreach (var file in Directory.EnumerateFiles(AppPaths.SessionsDir, "*.json"))
        {
            try
            {
                var session = JsonSerializer.Deserialize<ChatSession>(File.ReadAllText(file), JsonDefaults.Options);
                if (session is not null && session.Messages.Count > 0)
                {
                    list.Add(session);
                }
            }
            catch
            {
                // 跳过损坏的文件
            }
        }

        return list.OrderByDescending(item => item.UpdatedAt).ToList();
    }

    public static bool Exists(string id) => File.Exists(PathFor(id));

    public static void Save(ChatSession session)
    {
        session.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var path = PathFor(session.Id);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(session, JsonDefaults.Options), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    public static void Delete(string id)
    {
        var path = PathFor(id);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    public static void DeleteAll()
    {
        foreach (var file in Directory.EnumerateFiles(AppPaths.SessionsDir, "*.json"))
        {
            try
            {
                File.Delete(file);
            }
            catch
            {
                // 忽略占用的文件
            }
        }
    }

    /// <summary>全文检索：命中每条消息的正文，返回上下文片段。</summary>
    public static IReadOnlyList<SearchHit> Search(string query, int limit = 80)
    {
        var needle = (query ?? string.Empty).Trim();
        if (needle.Length == 0)
        {
            return [];
        }

        var hits = new List<SearchHit>();
        foreach (var summary in List().OrderByDescending(item => item.UpdatedAt))
        {
            var session = Load(summary.Id);
            if (session is null)
            {
                continue;
            }

            foreach (var message in session.Messages)
            {
                var text = message.Text;
                if (string.IsNullOrEmpty(text))
                {
                    continue;
                }

                var index = text.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
                if (index < 0)
                {
                    continue;
                }

                var start = Math.Max(0, index - 36);
                var length = Math.Min(text.Length - start, needle.Length + 96);
                var snippet = text.Substring(start, length).Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (start > 0)
                {
                    snippet = "…" + snippet;
                }

                if (start + length < text.Length)
                {
                    snippet += "…";
                }

                hits.Add(new SearchHit(
                    session.Id,
                    string.IsNullOrWhiteSpace(session.Title) ? "新对话" : session.Title,
                    message.Id,
                    message.Role,
                    snippet,
                    summary.UpdatedAt));

                if (hits.Count >= limit)
                {
                    return hits;
                }
            }
        }

        return hits;
    }

    private static string PathFor(string id) => Path.Combine(AppPaths.SessionsDir, id + ".json");
}

public static class SettingsStore
{
    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), JsonDefaults.Options);
                if (settings is not null)
                {
                    return settings;
                }
            }
        }
        catch
        {
            // 回落到默认设置
        }

        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        var temp = AppPaths.SettingsFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonDefaults.Options), new UTF8Encoding(false));
        File.Move(temp, AppPaths.SettingsFile, overwrite: true);
    }
}

/// <summary>用 Windows DPAPI 加密保存 API Key，只对当前用户可解密。</summary>
public static class SecretStore
{
    private const int CryptProtectUiForbidden = 0x1;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DeepSeekChatCE.v1");

    public static string? LoadApiKey()
    {
        try
        {
            if (!File.Exists(AppPaths.KeyFile))
            {
                return null;
            }

            var raw = Unprotect(File.ReadAllBytes(AppPaths.KeyFile));
            var key = Encoding.UTF8.GetString(raw).Trim();
            return string.IsNullOrEmpty(key) ? null : key;
        }
        catch
        {
            return null;
        }
    }

    public static void SaveApiKey(string key)
    {
        var encrypted = Protect(Encoding.UTF8.GetBytes(key.Trim()));
        File.WriteAllBytes(AppPaths.KeyFile, encrypted);
    }

    public static void Clear()
    {
        try
        {
            File.Delete(AppPaths.KeyFile);
        }
        catch
        {
            // 文件被占用时忽略
        }
    }

    public static string? LoadPlatformToken()
    {
        try
        {
            if (!File.Exists(AppPaths.PlatformTokenFile))
            {
                return null;
            }

            var raw = Unprotect(File.ReadAllBytes(AppPaths.PlatformTokenFile));
            var token = Encoding.UTF8.GetString(raw).Trim();
            return string.IsNullOrEmpty(token) ? null : token;
        }
        catch
        {
            return null;
        }
    }

    public static void SavePlatformToken(string token)
    {
        var encrypted = Protect(Encoding.UTF8.GetBytes(token.Trim()));
        File.WriteAllBytes(AppPaths.PlatformTokenFile, encrypted);
    }

    public static void ClearPlatformToken()
    {
        try
        {
            File.Delete(AppPaths.PlatformTokenFile);
        }
        catch
        {
            // 文件被占用时忽略
        }
    }

    private static byte[] Protect(byte[] data)
    {
        var inHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { cbData = data.Length, pbData = inHandle.AddrOfPinnedObject() };
            var entropy = new DataBlob { cbData = Entropy.Length, pbData = entropyHandle.AddrOfPinnedObject() };
            if (!CryptProtectData(ref input, "DeepSeek Chat CE API Key", ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var output))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            try
            {
                var result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                if (output.pbData != IntPtr.Zero)
                {
                    LocalFree(output.pbData);
                }
            }
        }
        finally
        {
            inHandle.Free();
            entropyHandle.Free();
        }
    }

    private static byte[] Unprotect(byte[] data)
    {
        var inHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { cbData = data.Length, pbData = inHandle.AddrOfPinnedObject() };
            var entropy = new DataBlob { cbData = Entropy.Length, pbData = entropyHandle.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref input, out var description, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var output))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            try
            {
                var result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                if (output.pbData != IntPtr.Zero)
                {
                    LocalFree(output.pbData);
                }

                if (description != IntPtr.Zero)
                {
                    LocalFree(description);
                }
            }
        }
        finally
        {
            inHandle.Free();
            entropyHandle.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        out IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
