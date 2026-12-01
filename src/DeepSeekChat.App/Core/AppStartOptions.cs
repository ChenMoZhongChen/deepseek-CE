namespace DeepSeekChat.Core;

/// <summary>启动参数（截图、演示、导入、开发者工具）。</summary>
public sealed record AppStartOptions(
    string? ScreenshotPath,
    bool OpenSettings,
    bool DemoConversation,
    bool DemoCode,
    bool DemoWelcome,
    bool DemoCollapsed,
    bool DemoData,
    bool DemoMath,
    bool DemoStream,
    bool DemoAccount,
    bool DemoPlatform,
    string? SearchDemo,
    bool DevTools,
    string? ImportPath,
    int? Width,
    int? Height,
    string? ExportPath)
{
    public static AppStartOptions Parse(string[] args)
    {
        string? screenshot = null;
        string? importPath = null;
        string? exportPath = null;
        string? searchDemo = null;
        var openSettings = false;
        var demoConversation = false;
        var demoCode = false;
        var demoWelcome = false;
        var demoCollapsed = false;
        var demoData = false;
        var demoMath = false;
        var demoStream = false;
        var demoAccount = false;
        var demoPlatform = false;
        var devTools = false;
        int? width = null;
        int? height = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--screenshot" when i + 1 < args.Length:
                    screenshot = args[++i];
                    break;
                case "--import" when i + 1 < args.Length:
                    importPath = args[++i];
                    break;
                case "--export" when i + 1 < args.Length:
                    exportPath = args[++i];
                    break;
                case "--size" when i + 1 < args.Length:
                {
                    var parts = args[++i].Split('x', 'X');
                    if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
                    {
                        width = w;
                        height = h;
                    }

                    break;
                }
                case "--demo-settings":
                    openSettings = true;
                    break;
                case "--demo-conversation":
                    demoConversation = true;
                    break;
                case "--demo-code":
                    demoCode = true;
                    break;
                case "--demo-welcome":
                    demoWelcome = true;
                    break;
                case "--demo-data":
                    demoData = true;
                    break;
                case "--demo-math":
                    demoMath = true;
                    break;
                case "--demo-stream":
                    demoStream = true;
                    break;
                case "--demo-account":
                    demoAccount = true;
                    break;
                case "--demo-platform":
                    demoPlatform = true;
                    break;
                case "--demo-collapsed":
                    demoCollapsed = true;
                    break;
                case "--demo-search" when i + 1 < args.Length:
                    searchDemo = args[++i];
                    break;
                case "--devtools":
                    devTools = true;
                    break;
            }
        }

        return new AppStartOptions(
            screenshot,
            openSettings,
            demoConversation,
            demoCode,
            demoWelcome,
            demoCollapsed,
            demoData,
            demoMath,
            demoStream,
            demoAccount,
            demoPlatform,
            searchDemo,
            devTools,
            importPath,
            width,
            height,
            exportPath);
    }
}
