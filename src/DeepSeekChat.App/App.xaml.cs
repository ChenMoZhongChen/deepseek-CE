using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using DeepSeekChat.Core;

namespace DeepSeekChat;

public partial class App : Application
{
    private Mutex? _mutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        var options = AppStartOptions.Parse(e.Args);

        // 截图模式和纯导出模式允许并行启动，正常使用只允许一个实例
        if (options.ScreenshotPath is null && options.ExportPath is null)
        {
            _mutex = new Mutex(true, @"Local\DeepSeekChatCE", out var createdNew);
            if (!createdNew)
            {
                Shutdown();
                return;
            }
        }

        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        if (!string.IsNullOrWhiteSpace(options.ExportPath))
        {
            var exportResult = HistoryExporter.ExportAll(options.ExportPath);
            DeepSeekChat.MainWindow.Log(
                $"export: count={exportResult.Count} error={exportResult.Error} path={options.ExportPath}");
            Shutdown();
            return;
        }

        if (!string.IsNullOrWhiteSpace(options.ImportPath))
        {
            var result = HistoryImporter.Import(options.ImportPath);
            DeepSeekChat.MainWindow.Log($"import: imported={result.Imported} skipped={result.Skipped} error={result.Error}");
        }

        var window = new MainWindow(options);
        MainWindow = window;
        window.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(AppPaths.LogsDir, "crash.log"),
                $"{DateTimeOffset.Now:O} {e.Exception}{Environment.NewLine}");
        }
        catch
        {
            // 忽略日志失败
        }

        MessageBox.Show(
            "程序遇到错误：" + e.Exception.Message,
            "DeepSeek Chat",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
