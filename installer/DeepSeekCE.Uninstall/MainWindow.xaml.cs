using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DeepSeekCE.Uninstall;

public partial class MainWindow : Window
{
    private const string ConfirmPhrase = "我确定删除对话记录";
    private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DeepSeekCE";

    public MainWindow()
    {
        InitializeComponent();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        var keepRecords = KeepRecords.IsChecked == true;
        var deleteRecords = false;

        if (!keepRecords)
        {
            var first = MessageBox.Show(
                this,
                "确定要删除聊天记录吗？此操作不可恢复。",
                "卸载 DeepSeek CE",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (first != MessageBoxResult.Yes)
            {
                keepRecords = true;
                KeepRecords.IsChecked = true;
            }
            else
            {
                var dialog = new ConfirmDialog { Owner = this };
                if (dialog.ShowDialog() != true)
                {
                    StatusText.Text = "已取消卸载。";
                    return;
                }

                if (!string.Equals(dialog.ConfirmationText.Trim(), ConfirmPhrase, StringComparison.Ordinal))
                {
                    MessageBox.Show(
                        this,
                        "确认短语不匹配，已取消卸载。",
                        "卸载 DeepSeek CE",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    StatusText.Text = "已取消卸载。";
                    return;
                }

                deleteRecords = true;
            }
        }

        try
        {
            var result = PerformUninstall(deleteRecords);
            if (!result.Success)
            {
                MessageBox.Show(this, result.Message, "卸载未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
                StatusText.Text = result.Message;
                return;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "卸载失败：" + ex.Message, "卸载 DeepSeek CE", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        new SuccessDialog().ShowDialog();
        Close();
    }

    private static (bool Success, string Message) PerformUninstall(bool deleteRecords)
    {
        var dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var currentExe = Environment.ProcessPath ?? Path.Combine(dir, "Uninstall.exe");
        KillAppProcesses();

        var dataRoot = ResolveDataRoot(dir);
        var dataInsideDir = IsInside(dir, dataRoot);
        var keepData = !deleteRecords;

        RemoveShortcuts();
        RemoveRegistry();

        if (deleteRecords && Directory.Exists(dataRoot))
        {
            Directory.Delete(dataRoot, true);
        }

        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(file, currentExe, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (keepData && IsInside(dataRoot, file))
            {
                continue;
            }

            try
            {
                File.Delete(file);
            }
            catch
            {
                // 由下面的残留检查统一报告
            }
        }

        foreach (var directory in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories)
                     .OrderByDescending(path => path.Length))
        {
            if (keepData && IsInside(dataRoot, directory))
            {
                continue;
            }

            try
            {
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }
            catch
            {
                // 忽略
            }
        }
        var leftovers = Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Where(file => !string.Equals(file, currentExe, StringComparison.OrdinalIgnoreCase))
                .Where(file => !(keepData && IsInside(dataRoot, file)))
                .ToList()
            : new List<string>();

        if (leftovers.Count > 0)
        {
            return (false, "仍有残留文件：" + string.Join("；", leftovers.Take(5)));
        }

        if (Process.GetProcessesByName("DeepSeekChat").Length > 0)
        {
            return (false, "DeepSeek CE 进程仍在运行，无法完成删除。");
        }

        var shortcuts = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "DeepSeek CE.lnk"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "DeepSeek CE.lnk"),
        };
        if (shortcuts.Any(File.Exists))
        {
            return (false, "快捷方式仍然存在。");
        }

        using (var key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath))
        {
            if (key is not null)
            {
                return (false, "注册表卸载项仍然存在。");
            }
        }

        if (deleteRecords && Directory.Exists(dataRoot) && Directory.EnumerateFileSystemEntries(dataRoot).Any())
        {
            return (false, "聊天记录没有完全删除。");
        }

        ScheduleDelete(dir, recursive: !keepData || !dataInsideDir);
        return (true, string.Empty);
    }
    private static void KillAppProcesses()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var processes = Process.GetProcessesByName("DeepSeekChat");
            if (processes.Length == 0)
            {
                return;
            }

            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(true);
                    }
                }
                catch
                {
                    // 忽略
                }
            }

            Thread.Sleep(300);
        }
    }

    private static void RemoveShortcuts()
    {
        TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "DeepSeek CE.lnk"));
        TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "DeepSeek CE.lnk"));
    }

    private static void RemoveRegistry()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, throwOnMissingSubKey: false);
        }
        catch
        {
            // 忽略
        }
    }

    private static string ResolveDataRoot(string dir)
    {
        if (File.Exists(Path.Combine(dir, "portable.txt")))
        {
            return Path.Combine(dir, "data");
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeepSeekChatCE");
    }

    private static bool IsInside(string parent, string child)
    {
        var root = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(child);
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // 忽略
        }
    }

    private static void ScheduleDelete(string dir, bool recursive)
    {
        var command = recursive
            ? $"timeout /t 2 >nul & rmdir /s /q \"{dir}\""
            : $"timeout /t 2 >nul & del /f /q \"{Environment.ProcessPath}\" & rmdir \"{dir}\"";
        Process.Start(new ProcessStartInfo("cmd.exe", "/c " + command)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
    }
}
