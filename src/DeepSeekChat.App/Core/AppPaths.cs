using System.IO;

namespace DeepSeekChat.Core;

/// <summary>应用数据目录。默认放在 %LOCALAPPDATA%，可通过环境变量或 portable.txt 改到别处。</summary>
public static class AppPaths
{
    public static string DataRoot { get; } = ResolveDataRoot();

    public static string SessionsDir => EnsureDir(Path.Combine(DataRoot, "sessions"));
    public static string LogsDir => EnsureDir(Path.Combine(DataRoot, "logs"));
    public static string SettingsFile => Path.Combine(DataRoot, "settings.json");
    public static string KeyFile => Path.Combine(DataRoot, "apikey.bin");
    public static string PlatformTokenFile => Path.Combine(DataRoot, "platform-token.bin");
    public static string WebViewDataDir => EnsureDir(Path.Combine(DataRoot, "webview2"));
    public static string WwwRoot => Path.Combine(AppContext.BaseDirectory, "wwwroot");

    private static string ResolveDataRoot()
    {
        var custom = Environment.GetEnvironmentVariable("DEEPSEEKCHAT_DATA");
        if (!string.IsNullOrWhiteSpace(custom))
        {
            return custom;
        }

        // 便携模式：可执行文件旁边放一个 portable.txt，数据就落在程序目录下
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.txt")))
        {
            return Path.Combine(AppContext.BaseDirectory, "data");
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeepSeekChatCE");
    }

    private static string EnsureDir(string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }
}
