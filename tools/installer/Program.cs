using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using Microsoft.Win32;

namespace MoonlightInstaller;

internal static class Program
{
    internal const string AppName = "Moonlight For PC";
    internal const string ExeName = "MoonlightWinUI.exe";
    internal const string ZipResource = "MoonlightInstaller.app.zip";
    internal const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MoonlightForPC";

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        if (args.Any(a => a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase) ||
                          a.Equals("/u", StringComparison.OrdinalIgnoreCase)))
        {
            Application.Run(new UninstallForm());
            return;
        }

        Application.Run(new InstallForm());
    }

    /// <summary>安装目录（注册表记录，卸载时读取）。</summary>
    internal static string? InstalledDir
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(UninstallKey);
            return key?.GetValue("InstallLocation") as string;
        }
    }
}

internal sealed class InstallForm : Form
{
    private readonly TextBox _pathBox;
    private readonly Button _browseButton;
    private readonly Button _installButton;
    private readonly ProgressBar _progress;
    private readonly Label _status;
    private readonly Label _title;
    private readonly Label _hint;

    public InstallForm()
    {
        Text = "Moonlight For PC 安装程序";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(560, 320);
        Font = new Font("Microsoft YaHei UI", 9.5f);

        _title = new Label
        {
            Text = "Moonlight For PC",
            Font = new Font("Microsoft YaHei UI", 20f, FontStyle.Bold),
            Location = new Point(28, 22),
            AutoSize = true,
        };

        _hint = new Label
        {
            Text = "选择安装位置，安装程序会把所有文件复制到该目录，并创建快捷方式。",
            Location = new Point(30, 68),
            Size = new Size(500, 36),
            ForeColor = Color.DimGray,
        };

        var pathLabel = new Label
        {
            Text = "安装位置",
            Location = new Point(30, 118),
            AutoSize = true,
        };

        _pathBox = new TextBox
        {
            Location = new Point(30, 142),
            Width = 400,
            Text = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Program.AppName),
        };

        _browseButton = new Button
        {
            Text = "浏览…",
            Location = new Point(440, 140),
            Width = 86,
            Height = 27,
        };
        _browseButton.Click += BrowseButton_Click;

        _installButton = new Button
        {
            Text = "安装",
            Location = new Point(440, 250),
            Width = 86,
            Height = 32,
        };
        _installButton.Click += InstallButton_Click;

        _progress = new ProgressBar
        {
            Location = new Point(30, 218),
            Width = 496,
            Height = 20,
        };

        _status = new Label
        {
            Text = "准备就绪",
            Location = new Point(30, 246),
            Size = new Size(400, 24),
            ForeColor = Color.DimGray,
        };

        Controls.AddRange(new Control[] { _title, _hint, pathLabel, _pathBox, _browseButton, _progress, _status, _installButton });
    }

    private void BrowseButton_Click(object? sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "选择 Moonlight For PC 的安装位置",
            SelectedPath = _pathBox.Text,
            ShowNewFolderButton = true,
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _pathBox.Text = Path.Combine(dialog.SelectedPath, Program.AppName);
        }
    }

    private async void InstallButton_Click(object? sender, EventArgs e)
    {
        var dir = _pathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(dir))
        {
            MessageBox.Show(this, "安装位置不能为空。", "Moonlight For PC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".write-probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法写入该位置：\n{ex.Message}\n\n请换一个目录。", "Moonlight For PC",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        _installButton.Enabled = false;
        _browseButton.Enabled = false;
        _pathBox.Enabled = false;

        try
        {
            await InstallAsync(dir);
            _status.Text = "安装完成";
            _progress.Value = 100;

            WriteRegistration(dir);
            CreateShortcut(dir, Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms));
            CreateShortcut(dir, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
            WriteUninstaller(dir);

            var result = MessageBox.Show(this,
                "Moonlight For PC 已安装完成。\n\n现在启动吗？",
                "Moonlight For PC",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information);
            if (result == DialogResult.Yes)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(dir, Program.ExeName),
                    WorkingDirectory = dir,
                    UseShellExecute = true,
                });
            }
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"安装失败：\n{ex.Message}", "Moonlight For PC",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            _installButton.Enabled = true;
            _browseButton.Enabled = true;
            _pathBox.Enabled = true;
        }
    }

    private async Task InstallAsync(string dir)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(Program.ZipResource)
            ?? throw new InvalidOperationException("安装包里缺少应用程序数据（app.zip）。");
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

        var entries = zip.Entries;
        _progress.Maximum = entries.Count;
        var done = 0;

        foreach (var entry in entries)
        {
            var target = Path.GetFullPath(Path.Combine(dir, entry.FullName));
            if (!target.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(target, Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase))
            {
                continue;   // 防目录穿越
            }

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(target);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
            }

            done++;
            _progress.Value = Math.Min(done, _progress.Maximum);
            if (done % 200 == 0)
            {
                await Task.Yield();
            }
        }
    }

    private static void CreateShortcut(string dir, string shortcutDir)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                return;
            }

            dynamic shell = Activator.CreateInstance(shellType)!;
            var linkPath = Path.Combine(shortcutDir, Program.AppName + ".lnk");
            dynamic shortcut = shell.CreateShortcut(linkPath);
            shortcut.TargetPath = Path.Combine(dir, Program.ExeName);
            shortcut.WorkingDirectory = dir;
            shortcut.IconLocation = Path.Combine(dir, Program.ExeName) + ",0";
            shortcut.Save();
        }
        catch
        {
            // 快捷方式失败不影响主流程
        }
    }

    private static void WriteRegistration(string dir)
    {
        using var key = Registry.LocalMachine.CreateSubKey(Program.UninstallKey);
        key.SetValue("DisplayName", Program.AppName);
        key.SetValue("DisplayVersion", Application.ProductVersion);
        key.SetValue("Publisher", "Apkeniqo");
        key.SetValue("InstallLocation", dir);
        key.SetValue("DisplayIcon", Path.Combine(dir, Program.ExeName));
        key.SetValue("UninstallString", $"\"{Path.Combine(dir, "Uninstall.exe")}\" /uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void WriteUninstaller(string dir)
    {
        try
        {
            var self = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(self))
            {
                File.Copy(self, Path.Combine(dir, "Uninstall.exe"), overwrite: true);
            }
        }
        catch
        {
            // 复制失败时卸载项仍指向原安装包路径也无妨
        }
    }
}

internal sealed class UninstallForm : Form
{
    private readonly Button _removeButton;
    private readonly Button _cancelButton;

    public UninstallForm()
    {
        var dir = Program.InstalledDir ?? string.Empty;

        Text = "卸载 Moonlight For PC";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(480, 190);
        Font = new Font("Microsoft YaHei UI", 9.5f);

        var title = new Label
        {
            Text = "卸载 Moonlight For PC",
            Font = new Font("Microsoft YaHei UI", 16f, FontStyle.Bold),
            Location = new Point(24, 18),
            AutoSize = true,
        };

        var info = new Label
        {
            Text = string.IsNullOrEmpty(dir) ? "没有找到安装记录。" : $"安装位置：{dir}",
            Location = new Point(26, 62),
            Size = new Size(420, 40),
            ForeColor = Color.DimGray,
        };

        _removeButton = new Button
        {
            Text = "卸载",
            Location = new Point(280, 130),
            Width = 86,
            Height = 30,
        };
        _removeButton.Click += RemoveButton_Click;

        _cancelButton = new Button
        {
            Text = "取消",
            Location = new Point(372, 130),
            Width = 86,
            Height = 30,
        };
        _cancelButton.Click += (_, _) => Close();

        Controls.AddRange(new Control[] { title, info, _removeButton, _cancelButton });
    }

    private void RemoveButton_Click(object? sender, EventArgs e)
    {
        var dir = Program.InstalledDir;
        if (string.IsNullOrEmpty(dir))
        {
            Close();
            return;
        }

        _removeButton.Enabled = false;

        try
        {
            var commonPrograms = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
            var commonDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            var link = Program.AppName + ".lnk";
            foreach (var p in new[]
                     {
                         Path.Combine(commonPrograms, link),
                         Path.Combine(commonDesktop, link),
                     })
            {
                if (File.Exists(p))
                {
                    File.Delete(p);
                }
            }

            Registry.LocalMachine.DeleteSubKeyTree(Program.UninstallKey, throwOnMissingSubKey: false);

            // 自身正在运行，删不掉自己：交给 cmd 延迟删除整个目录
            var self = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(self) && self.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c ping -n 3 127.0.0.1 >nul & del /f /q \"{self}\" & rmdir /s /q \"{dir}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
            }
            else
            {
                Directory.Delete(dir, recursive: true);
            }

            MessageBox.Show(this, "已卸载 Moonlight For PC。", "Moonlight For PC",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"卸载失败：\n{ex.Message}", "Moonlight For PC",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            _removeButton.Enabled = true;
        }
    }
}
