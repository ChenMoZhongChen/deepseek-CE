using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DeepSeekCE.Setup;

public partial class MainWindow : Window
{
    private const string AppExeName = "DeepSeekChat.exe";
    private const string Version = "0.1.0";
    private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DeepSeekCE";

    private static readonly string DefaultInstallDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs",
        "DeepSeek CE");

    private bool _silentMode;

    public MainWindow()
    {
        InitializeComponent();
        PathBox.Text = DefaultInstallDir;

        var arguments = Environment.GetCommandLineArgs();
        if (arguments.Any(argument => argument.Equals("/uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            Loaded += (_, _) => RunUninstall();
            return;
        }

        var silentIndex = Array.FindIndex(arguments, argument => argument.Equals("/silent", StringComparison.OrdinalIgnoreCase));
        if (silentIndex >= 0 && silentIndex + 1 < arguments.Length)
        {
            var silentDir = arguments[silentIndex + 1];
            _silentMode = true;
            Loaded += (_, _) =>
            {
                PathBox.Text = silentDir;
                Install_Click(this, new RoutedEventArgs());
            };
            return;
        }

        var screenshotIndex = Array.FindIndex(arguments, argument => argument.Equals("/screenshot", StringComparison.OrdinalIgnoreCase));
        if (screenshotIndex >= 0 && screenshotIndex + 1 < arguments.Length)
        {
            var path = arguments[screenshotIndex + 1];
            Loaded += async (_, _) =>
            {
                await Task.Delay(400);
                Capture(path);
                Close();
            };
        }
    }

    private void Capture(string path)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Max(1, ActualWidth * dpi.DpiScaleX),
            (int)Math.Max(1, ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX,
            dpi.PixelsPerInchY,
            PixelFormats.Pbgra32);
        bitmap.Render(this);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static string NormalizeInstallDir(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root))
        {
            var trimmedFull = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(trimmedFull, trimmedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine(root, "DeepSeek CE");
            }
        }

        return full;
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择 DeepSeek CE 安装位置",
            InitialDirectory = Directory.Exists(PathBox.Text) ? PathBox.Text : DefaultInstallDir,
        };

        if (dialog.ShowDialog(this) == true)
        {
            PathBox.Text = NormalizeInstallDir(dialog.FolderName);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_silentMode)
        {
            Hide();
        }

        var targetDir = PathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            if (!_silentMode)
            {
                MessageBox.Show(this, "请先选择安装位置。", "DeepSeek CE", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            return;
        }

        try
        {
            targetDir = NormalizeInstallDir(targetDir);
            PathBox.Text = targetDir;
            Directory.CreateDirectory(targetDir);
            var probe = Path.Combine(targetDir, ".write-test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (UnauthorizedAccessException)
        {
            if (!_silentMode)
            {
                var answer = MessageBox.Show(
                    this,
                    $"无法写入安装目录：{targetDir}\n\n是否以管理员身份重试？",
                    "DeepSeek CE",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (answer == MessageBoxResult.Yes)
                {
                    try
                    {
                        var processPath = Environment.ProcessPath;
                        if (!string.IsNullOrEmpty(processPath))
                        {
                            Process.Start(new ProcessStartInfo(processPath, $"/silent \"{targetDir}\"")
                            {
                                UseShellExecute = true,
                                Verb = "runas",
                            });
                        }
                    }
                    catch (Exception elevatedError)
                    {
                        MessageBox.Show(this, "无法请求管理员权限：" + elevatedError.Message, "DeepSeek CE", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                }
            }

            Close();
            return;
        }
        catch (Exception ex)
        {
            if (!_silentMode)
            {
                MessageBox.Show(this, "无法写入安装目录：" + ex.Message, "DeepSeek CE", MessageBoxButton.OK, MessageBoxImage.Error);
            }

            return;
        }
        var exePath = Path.Combine(targetDir, AppExeName);
        if (File.Exists(exePath) && !_silentMode)
        {
            var answer = MessageBox.Show(
                this,
                "该目录已经安装过 DeepSeek CE，是否覆盖安装？",
                "DeepSeek CE",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }
        }

        InstallButton.IsEnabled = false;
        var progress = new Progress<double>(value =>
        {
            Progress.Value = value;
            StatusText.Text = $"正在安装… {value:0}%";
        });

        try
        {
            await Task.Run(() => ExtractPayload(targetDir, progress));
            File.WriteAllText(
                Path.Combine(targetDir, "installed.txt"),
                "desktop=" + (DesktopShortcut.IsChecked == true ? "1" : "0"));
            ExtractUninstaller(targetDir);

            try
            {
                CreateShortcuts(targetDir, exePath);
            }
            catch (Exception ex)
            {
                Log("shortcut failed: " + ex);
            }

            try
            {
                WriteUninstallRegistry(targetDir, exePath);
            }
            catch (Exception ex)
            {
                Log("registry failed: " + ex);
            }

            Progress.Value = 100;
            StatusText.Text = "安装完成";

            if (!_silentMode)
            {
                MessageBox.Show(
                    this,
                    "DeepSeek CE 安装完成。请从开始菜单或桌面快捷方式启动（不要以管理员身份运行）。",
                    "DeepSeek CE",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }


            Close();
        }
        catch (Exception ex)
        {
            InstallButton.IsEnabled = true;
            StatusText.Text = "安装失败";
            if (!_silentMode)
            {
                MessageBox.Show(this, "安装失败：" + ex.Message, "DeepSeek CE", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            else
            {
                Log("silent install failed: " + ex);
            }
        }
    }

    private static void ExtractPayload(string targetDir, IProgress<double> progress)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip")
                           ?? throw new InvalidOperationException("安装包缺少 payload，请重新构建安装程序。");

        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var root = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var entries = archive.Entries;
        var done = 0;

        foreach (var entry in entries)
        {
            var destination = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
            if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(destination.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destination);
            }
            else
            {
                var directory = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                entry.ExtractToFile(destination, true);
            }

            done += 1;
            progress.Report(done * 100.0 / entries.Count);
        }
    }

    private static void ExtractUninstaller(string dir)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Uninstaller.exe");
        if (stream is null)
        {
            return;
        }

        using var file = File.Create(Path.Combine(dir, "Uninstall.exe"));
        stream.CopyTo(file);
    }

    private static void WriteUninstallScript(string dir)
    {
        var script = $$"""
            $ErrorActionPreference = 'SilentlyContinue'
            $dir = Split-Path -Parent $MyInvocation.MyCommand.Path

            Add-Type -AssemblyName PresentationFramework
            $answer = [System.Windows.MessageBox]::Show('确定要卸载 DeepSeek CE 吗？用户聊天数据会保留。', '卸载 DeepSeek CE', 'YesNo', 'Question')
            if ($answer -ne 'Yes') {
                exit
            }

            Remove-Item (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\DeepSeek CE.lnk') -Force
            Remove-Item (Join-Path ([Environment]::GetFolderPath('Desktop')) 'DeepSeek CE.lnk') -Force
            Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\DeepSeekCE' -Recurse -Force

            Start-Process -FilePath 'cmd.exe' -ArgumentList '/c', "timeout /t 2 >nul & rmdir /s /q `"$dir`"" -WindowStyle Hidden
            """;

        File.WriteAllText(Path.Combine(dir, "uninstall.ps1"), script, new UTF8Encoding(true));
    }

    private static void CreateShortcuts(string dir, string exePath)
    {
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        CreateShortcut(Path.Combine(programs, "DeepSeek CE.lnk"), exePath, dir);

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        CreateShortcut(Path.Combine(desktop, "DeepSeek CE.lnk"), exePath, dir);
    }

    private static void CreateShortcut(string linkPath, string targetPath, string workingDirectory)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
        {
            throw new InvalidOperationException("WScript.Shell 不可用");
        }

        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(linkPath);
        shortcut.TargetPath = targetPath;
        shortcut.WorkingDirectory = workingDirectory;
        shortcut.IconLocation = targetPath + ",0";
        shortcut.Save();
    }

    private static void WriteUninstallRegistry(string dir, string exePath)
    {
        using var key = Registry.LocalMachine.CreateSubKey(UninstallKeyPath);
        key.SetValue("DisplayName", "DeepSeek CE");
        key.SetValue("DisplayVersion", Version);
        key.SetValue("Publisher", "XJoffice ChenMoZhongChen");
        key.SetValue("DisplayIcon", exePath);
        key.SetValue("InstallLocation", dir);
        key.SetValue("UninstallString", $"\"{Path.Combine(dir, "Uninstall.exe")}\"");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, throwOnMissingSubKey: false);
        }
        catch
        {
            // 忽略旧的用户级卸载项
        }
    }

    private void RunUninstall()
    {
        Hide();

        var answer = MessageBox.Show(
            "确定要卸载 DeepSeek CE 吗？用户聊天数据会保留。",
            "卸载 DeepSeek CE",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
        {
            Close();
            return;
        }

        var dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

        try
        {
            File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "DeepSeek CE.lnk"));
            File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "DeepSeek CE.lnk"));
        }
        catch
        {
            // 忽略
        }

        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, throwOnMissingSubKey: false);
        }
        catch
        {
            // 忽略
        }

        var script = $"timeout /t 2 >nul & rmdir /s /q \"{dir}\"";
        Process.Start(new ProcessStartInfo("cmd.exe", "/c " + script)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
        });

        Close();
    }

    private static void Log(string message)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DeepSeekCE");
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "setup.log"),
                $"{DateTimeOffset.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 忽略日志失败
        }
    }
}
