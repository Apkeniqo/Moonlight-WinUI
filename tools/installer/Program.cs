using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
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

        if (args.Any(a => a.Equals("/silent", StringComparison.OrdinalIgnoreCase) ||
                          a.Equals("/s", StringComparison.OrdinalIgnoreCase)))
        {
            SilentInstaller.Run(args);
            return;
        }

        Application.Run(new InstallForm());
    }

    internal static string? InstalledDir
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(UninstallKey);
            return key?.GetValue("InstallLocation") as string;
        }
    }
}

/// <summary>无界面安装（/silent），供自动化/验证使用。</summary>
internal static class SilentInstaller
{
    public static void Run(string[] args)
    {
        // 已安装过就沿用注册表里的路径（和图形界面安装器一致），否则默认 Program Files
        var installed = Program.InstalledDir;
        var dir = !string.IsNullOrWhiteSpace(installed)
            ? installed
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Program.AppName);

        // 可选 /dir=xxx（显式指定优先）
        var dirArg = args.FirstOrDefault(a => a.StartsWith("/dir=", StringComparison.OrdinalIgnoreCase));
        if (dirArg is not null)
        {
            dir = dirArg.Substring("/dir=".Length).Trim('"');
        }

        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".write-probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);

            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(Program.ZipResource)
                ?? throw new InvalidOperationException("missing app.zip");
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                var target = Path.GetFullPath(Path.Combine(dir, entry.FullName));
                if (!target.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(target, Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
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
            }

            using (var key = Registry.LocalMachine.CreateSubKey(Program.UninstallKey))
            {
                key.SetValue("DisplayName", Program.AppName);
                key.SetValue("DisplayVersion", Application.ProductVersion.Split('+')[0]);
                key.SetValue("Publisher", "Apkeniqo");
                key.SetValue("InstallLocation", dir);
                key.SetValue("DisplayIcon", Path.Combine(dir, Program.ExeName));
                key.SetValue("UninstallString", $"\"{Path.Combine(dir, "Uninstall.exe")}\" /uninstall");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }

            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is not null)
            {
                dynamic shell = Activator.CreateInstance(shellType)!;
                foreach (var folder in new[]
                         {
                             Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                             Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                         })
                {
                    try
                    {
                        dynamic shortcut = shell.CreateShortcut(Path.Combine(folder, Program.AppName + ".lnk"));
                        shortcut.TargetPath = Path.Combine(dir, Program.ExeName);
                        shortcut.WorkingDirectory = dir;
                        shortcut.IconLocation = Path.Combine(dir, Program.ExeName) + ",0";
                        shortcut.Save();
                    }
                    catch
                    {
                    }
                }
            }

            var self = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(self))
            {
                File.Copy(self, Path.Combine(dir, "Uninstall.exe"), overwrite: true);
            }

            Console.WriteLine("installed: " + dir);
        }
        catch (Exception ex)
        {
            Console.WriteLine("failed: " + ex.Message);
            Environment.ExitCode = 1;
        }
    }
}

/// <summary>暗色主题安装器。</summary>
internal sealed class InstallForm : Form
{
    private static readonly Color Bg = Color.FromArgb(20, 22, 27);
    private static readonly Color Card = Color.FromArgb(28, 31, 38);
    private static readonly Color CardBorder = Color.FromArgb(44, 48, 58);
    private static readonly Color Accent = Color.FromArgb(76, 132, 255);
    private static readonly Color AccentHover = Color.FromArgb(98, 150, 255);
    private static readonly Color TextMain = Color.FromArgb(235, 238, 245);
    private static readonly Color TextDim = Color.FromArgb(150, 158, 172);

    private readonly Label _headline;
    private readonly TextBox _pathBox;
    private readonly RoundButton _browseButton;
    private readonly RoundButton _installButton;
    private readonly RoundButton _cancelButton;
    private readonly RoundButton _closeButton;
    private readonly ThinProgressBar _progress;
    private readonly Label _status;
    private readonly CheckBox _startMenuCheck;
    private readonly CheckBox _desktopCheck;
    private string? _installedDir;

    private bool _dragging;
    private Point _dragStart;
    private bool _busy;

    public InstallForm()
    {
        Text = "Moonlight For PC 安装程序";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(900, 600);
        BackColor = Bg;
        DoubleBuffered = true;
        Font = new Font("Microsoft YaHei UI", 9.5f);

        // 标题区拖动（左右两栏都可以拖）
        MouseDown += TitleMouseDown;
        MouseMove += TitleMouseMove;
        MouseUp += (_, _) => _dragging = false;

        // ---------------- 左侧品牌栏 ----------------
        var brand = new BrandPanel
        {
            Dock = DockStyle.Left,
            Width = 320,
            Logo = TryLoadIcon(),
            Title = "Moonlight For PC",
            Version = Application.ProductVersion.Split('+')[0],
        };
        brand.MouseDown += TitleMouseDown;
        brand.MouseMove += TitleMouseMove;
        brand.MouseUp += (_, _) => _dragging = false;

        // ---------------- 右侧内容 ----------------
        var right = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Bg,
        };

        _headline = new Label
        {
            Text = "准备安装",
            Font = new Font("Microsoft YaHei UI", 22f, FontStyle.Bold),
            ForeColor = TextMain,
            Location = new Point(40, 80),
            Size = new Size(480, 56),
            TextAlign = ContentAlignment.MiddleLeft,
            BackColor = Color.Transparent,
        };

        var pathLabel = new Label
        {
            Text = "安装位置",
            ForeColor = TextDim,
            Location = new Point(40, 180),
            AutoSize = true,
            BackColor = Color.Transparent,
        };

        var pathBg = new RoundedPanel
        {
            Location = new Point(40, 206),
            Size = new Size(330, 42),
            BackColor = Card,
            BorderColor = CardBorder,
            Radius = 10,
        };

        _pathBox = new TextBox
        {
            BorderStyle = BorderStyle.None,
            BackColor = Card,
            ForeColor = TextMain,
            Location = new Point(14, 11),
            Width = 300,
            // 已经装过就沿用注册表里的安装路径，否则默认 Program Files
            Text = Program.InstalledDir is { Length: > 0 } existing
                ? existing
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Program.AppName),
        };
        pathBg.Controls.Add(_pathBox);

        _browseButton = new RoundButton
        {
            Text = "浏览…",
            Location = new Point(380, 206),
            Size = new Size(82, 42),
        };
        _browseButton.Click += BrowseButton_Click;

        _progress = new ThinProgressBar
        {
            Location = new Point(40, 380),
            Size = new Size(500, 8),
        };

        _status = new Label
        {
            Text = "准备就绪",
            ForeColor = TextDim,
            Location = new Point(40, 402),
            AutoSize = true,
            BackColor = Color.Transparent,
        };

        _installButton = new RoundButton
        {
            Text = "安装",
            Primary = true,
            Location = new Point(406, 516),
            Size = new Size(134, 44),
        };
        _installButton.Click += InstallButton_Click;

        _cancelButton = new RoundButton
        {
            Text = "取消",
            Location = new Point(262, 516),
            Size = new Size(134, 44),
        };
        _cancelButton.Click += (_, _) => { if (!_busy) { Close(); } };

        _closeButton = new RoundButton
        {
            Text = "✕",
            CloseStyle = true,
            Location = new Point(ClientSize.Width - 46, 12),
            Size = new Size(32, 32),
        };
        _closeButton.Click += (_, _) => { if (!_busy) { Close(); } };

        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }

        // 右栏空白区和顶部大字也能拖动窗口
        right.MouseDown += TitleMouseDown;
        right.MouseMove += TitleMouseMove;
        right.MouseUp += (_, _) => _dragging = false;
        _headline.MouseDown += TitleMouseDown;
        _headline.MouseMove += TitleMouseMove;
        _headline.MouseUp += (_, _) => _dragging = false;

        _startMenuCheck = new CheckBox
        {
            Text = "创建开始菜单快捷方式",
            Location = new Point(40, 268),
            AutoSize = true,
            Checked = true,
            ForeColor = TextMain,
            BackColor = Color.Transparent,
        };

        _desktopCheck = new CheckBox
        {
            Text = "创建桌面快捷方式",
            Location = new Point(40, 296),
            AutoSize = true,
            Checked = true,
            ForeColor = TextMain,
            BackColor = Color.Transparent,
        };

        right.Controls.AddRange(new Control[]
        {
            _headline, pathLabel, pathBg, _browseButton,
            _startMenuCheck, _desktopCheck,
            _progress, _status, _cancelButton, _installButton,
        });

        Controls.AddRange(new Control[] { right, brand, _closeButton });

        ApplyDarkTitleBar();
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_NCHITTEST = 0x84;
        const int HTCLIENT = 1;
        const int HTCAPTION = 2;

        if (m.Msg == WM_NCHITTEST)
        {
            base.WndProc(ref m);
            if ((int)m.Result == HTCLIENT)
            {
                var lp = m.LParam.ToInt64();
                var screen = new Point((int)(lp & 0xFFFF), (int)((lp >> 16) & 0xFFFF));
                var client = PointToClient(screen);
                if (client.Y < 56)
                {
                    m.Result = (IntPtr)HTCAPTION;
                }
            }
            return;
        }
        base.WndProc(ref m);
    }

    private static Image? TryLoadIcon()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path))
            {
                using var icon = Icon.ExtractAssociatedIcon(path);
                if (icon is not null)
                {
                    return icon.ToBitmap();
                }
            }
        }
        catch
        {
            // 取不到图标就让标题区空着
        }
        return null;
    }

    private void ApplyDarkTitleBar()
    {
        try
        {
            // Win11: 圆角窗口
            var preference = 2;   // DWMWCP_ROUND
            DwmSetWindowAttribute(Handle, 33, ref preference, sizeof(int));
        }
        catch
        {
            // 忽略
        }
    }

    private void TitleMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && e.Y < 100)
        {
            _dragging = true;
            _dragStart = e.Location;
        }
    }

    private void TitleMouseMove(object? sender, MouseEventArgs e)
    {
        if (_dragging)
        {
            Location = new Point(Location.X + e.X - _dragStart.X, Location.Y + e.Y - _dragStart.Y);
        }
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
        if (_busy)
        {
            return;
        }

        // 安装完成后按钮变成「打开」
        if (_installedDir is { } installed)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(installed, Program.ExeName),
                    WorkingDirectory = installed,
                    UseShellExecute = true,
                });
            }
            catch
            {
            }
            Close();
            return;
        }

        var dir = _pathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(dir))
        {
            MessageBox.Show(this, "安装位置不能为空。", Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
            MessageBox.Show(this, $"无法写入该位置：\n{ex.Message}\n\n请换一个目录。", Program.AppName,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        // 程序正在运行时先问用户要不要关掉
        try
        {
            var running = Process.GetProcessesByName("MoonlightWinUI");
            if (running.Length > 0)
            {
                var answer = MessageBox.Show(this,
                    $"检测到 Moonlight For PC 正在运行。\n\n是否关闭它并继续安装？",
                    Program.AppName,
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (answer != DialogResult.Yes)
                {
                    return;
                }

                foreach (var p in running)
                {
                    try
                    {
                        p.Kill();
                        p.WaitForExit(3000);
                    }
                    catch
                    {
                    }
                }
                await Task.Delay(600);
            }
        }
        catch
        {
        }

        _busy = true;
        _headline.Text = "正在安装…";
        _installButton.Enabled = false;
        _browseButton.Enabled = false;
        _pathBox.Enabled = false;
        _status.Text = "正在准备…";
        _progress.Value = 0;

        try
        {
            await InstallAsync(dir);

            _status.Text = "正在写入注册表…";
            _progress.Value = 90;
            await Task.Yield();
            WriteRegistration(dir);

            _status.Text = "正在创建快捷方式…";
            _progress.Value = 95;
            await Task.Yield();
            if (_startMenuCheck.Checked)
            {
                CreateShortcut(dir, Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms));
            }

            if (_desktopCheck.Checked)
            {
                CreateShortcut(dir, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
            }

            _status.Text = "正在写入卸载信息…";
            _progress.Value = 98;
            await Task.Yield();
            WriteUninstaller(dir);

            _progress.Value = 100;
            _status.Text = $"已安装到 {dir}";
            _headline.Text = "安装完成";
            _installButton.Text = "打开";
            _cancelButton.Text = "关闭";
            _busy = false;
            _installButton.Enabled = true;
            _installedDir = dir;
        }
        catch (Exception ex)
        {
            _busy = false;
            MessageBox.Show(this, $"安装失败：\n{ex.Message}", Program.AppName,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            _installButton.Enabled = true;
            _browseButton.Enabled = true;
            _pathBox.Enabled = true;
            _status.Text = "准备就绪";
        }
    }

    private async Task InstallAsync(string dir)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(Program.ZipResource)
            ?? throw new InvalidOperationException("安装包里缺少应用程序数据（app.zip）。");
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

        var entries = zip.Entries;
        var total = entries.Count;
        _progress.Maximum = 100;
        _status.Text = $"正在解压文件（0/{total}）…";
        await Task.Yield();
        var done = 0;

        foreach (var entry in entries)
        {
            var target = Path.GetFullPath(Path.Combine(dir, entry.FullName));
            if (!target.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(target, Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase))
            {
                continue;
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
            // 解压阶段占总进度 85%
            _progress.Value = total == 0 ? 0 : Math.Min(85, (int)(done * 85.0 / total));
            if (done % 25 == 0 || done == total)
            {
                _status.Text = $"正在解压文件（{done}/{total}）…";
                await Task.Yield();
            }
        }
    }

    private void CreateShortcut(string dir, string shortcutDir)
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

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

internal sealed class UninstallForm : Form
{
    private static readonly Color Bg = Color.FromArgb(20, 22, 27);
    private static readonly Color Card = Color.FromArgb(28, 31, 38);
    private static readonly Color CardBorder = Color.FromArgb(44, 48, 58);
    private static readonly Color Accent = Color.FromArgb(76, 132, 255);
    private static readonly Color TextMain = Color.FromArgb(235, 238, 245);
    private static readonly Color TextDim = Color.FromArgb(150, 158, 172);

    private readonly RoundButton _removeButton;
    private readonly RoundButton _cancelButton;
    private readonly RoundButton _closeButton;
    private readonly Label _headline;
    private readonly Label _info;

    private bool _dragging;
    private Point _dragStart;

    public UninstallForm()
    {
        var dir = Program.InstalledDir ?? string.Empty;

        Text = "卸载 Moonlight For PC";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(900, 600);
        BackColor = Bg;
        DoubleBuffered = true;
        Font = new Font("Microsoft YaHei UI", 9.5f);

        MouseDown += TitleMouseDown;
        MouseMove += TitleMouseMove;
        MouseUp += (_, _) => _dragging = false;

        var brand = new BrandPanel
        {
            Dock = DockStyle.Left,
            Width = 320,
            Logo = TryLoadIcon(),
            Title = "Moonlight For PC",
            Version = Application.ProductVersion.Split('+')[0],
        };
        brand.MouseDown += TitleMouseDown;
        brand.MouseMove += TitleMouseMove;
        brand.MouseUp += (_, _) => _dragging = false;

        var right = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Bg,
        };
        right.MouseDown += TitleMouseDown;
        right.MouseMove += TitleMouseMove;
        right.MouseUp += (_, _) => _dragging = false;

        _headline = new Label
        {
            Text = "卸载 Moonlight For PC",
            Font = new Font("Microsoft YaHei UI", 20f, FontStyle.Bold),
            ForeColor = TextMain,
            Location = new Point(40, 80),
            Size = new Size(520, 56),
            TextAlign = ContentAlignment.MiddleLeft,
            BackColor = Color.Transparent,
        };
        _headline.MouseDown += TitleMouseDown;
        _headline.MouseMove += TitleMouseMove;
        _headline.MouseUp += (_, _) => _dragging = false;

        _info = new Label
        {
            Text = string.IsNullOrEmpty(dir)
                ? "没有找到安装记录。"
                : $"将从以下目录移除 Moonlight For PC：\n{dir}\n\n设置文件（settings.json / hosts.json）会一并删除。",
            ForeColor = TextDim,
            Location = new Point(40, 180),
            Size = new Size(500, 220),
            BackColor = Color.Transparent,
        };

        _removeButton = new RoundButton
        {
            Text = "卸载",
            Primary = true,
            Location = new Point(406, 516),
            Size = new Size(134, 44),
        };
        _removeButton.Click += RemoveButton_Click;

        _cancelButton = new RoundButton
        {
            Text = "取消",
            Location = new Point(262, 516),
            Size = new Size(134, 44),
        };
        _cancelButton.Click += (_, _) => Close();

        _closeButton = new RoundButton
        {
            Text = "✕",
            CloseStyle = true,
            Location = new Point(ClientSize.Width - 46, 12),
            Size = new Size(32, 32),
        };
        _closeButton.Click += (_, _) => Close();

        right.Controls.AddRange(new Control[] { _headline, _info, _cancelButton, _removeButton });
        Controls.AddRange(new Control[] { right, brand, _closeButton });

        try
        {
            var preference = 2;
            DwmSetWindowAttribute(Handle, 33, ref preference, sizeof(int));
        }
        catch
        {
        }
    }

    private void TitleMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            _dragging = true;
            _dragStart = e.Location;
        }
    }

    private void TitleMouseMove(object? sender, MouseEventArgs e)
    {
        if (_dragging)
        {
            Location = new Point(Location.X + e.X - _dragStart.X, Location.Y + e.Y - _dragStart.Y);
        }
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
        _headline.Text = "正在卸载…";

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

            MessageBox.Show(this, "已卸载 Moonlight For PC。", Program.AppName,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"卸载失败：\n{ex.Message}", Program.AppName,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            _headline.Text = "卸载 Moonlight For PC";
            _removeButton.Enabled = true;
        }
    }

    private static Image? TryLoadIcon()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path))
            {
                using var icon = Icon.ExtractAssociatedIcon(path);
                if (icon is not null)
                {
                    return icon.ToBitmap();
                }
            }
        }
        catch
        {
        }
        return null;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

/// <summary>左侧品牌栏：渐变背景 + 图标 + 两行标题 + 版本。</summary>
internal sealed class BrandPanel : Panel
{
    public Image? Logo { get; set; }
    public string Title { get; set; } = "Moonlight For PC";
    public string Version { get; set; } = string.Empty;

    public BrandPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Color.FromArgb(14, 16, 22);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var rect = new Rectangle(0, 0, Width, Height);
        using (var brush = new LinearGradientBrush(rect,
                   Color.FromArgb(10, 12, 18), Color.FromArgb(26, 34, 54), 90f))
        {
            g.FillRectangle(brush, rect);
        }

        if (Logo is not null)
        {
            const int size = 88;
            g.DrawImage(Logo, (Width - size) / 2, 140, size, size);
        }

        var titleFont = new Font("Microsoft YaHei UI", 19f, FontStyle.Bold);
        var versionFont = new Font("Microsoft YaHei UI", 9f);
        var v = string.IsNullOrEmpty(Version) ? string.Empty : "v" + Version;

        var line1 = string.IsNullOrEmpty(Title) ? "Moonlight" : Title;
        var twoLines = line1 == "Moonlight For PC";
        var s1 = TextRenderer.MeasureText(twoLines ? "Moonlight" : line1, titleFont);
        var s2 = TextRenderer.MeasureText("For PC", titleFont);
        var s3 = TextRenderer.MeasureText(v, versionFont);
        var blockWidth = Math.Max(s1.Width, Math.Max(s2.Width, s3.Width));
        var left = (Width - blockWidth) / 2;

        var main = Color.FromArgb(235, 238, 245);
        var dim = Color.FromArgb(130, 140, 158);
        if (twoLines)
        {
            TextRenderer.DrawText(g, "Moonlight", titleFont, new Point(left, 262), main);
            TextRenderer.DrawText(g, "For PC", titleFont, new Point(left, 304), main);
        }
        else
        {
            TextRenderer.DrawText(g, line1, titleFont, new Point(left, 262), main);
        }
        TextRenderer.DrawText(g, v, versionFont, new Point(left, 354), dim);

        using var pen = new Pen(Color.FromArgb(34, 40, 52));
        g.DrawLine(pen, Width - 1, 0, Width - 1, Height);
    }
}

/// <summary>圆角按钮（深色主题）。</summary>
internal sealed class RoundButton : Button
{
    public bool Primary { get; set; }
    public bool CloseStyle { get; set; }
    public int Radius { get; set; } = 10;

    private bool _hover;

    public RoundButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Font = new Font("Microsoft YaHei UI", 10f);
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = Rounded(rect, Radius);

        Color fill;
        Color border = Color.Empty;
        Color text;

        if (CloseStyle)
        {
            fill = _hover ? Color.FromArgb(220, 60, 60) : Color.Transparent;
            text = _hover ? Color.White : Color.FromArgb(150, 158, 172);
        }
        else if (Primary)
        {
            fill = _hover ? Color.FromArgb(98, 150, 255) : Color.FromArgb(76, 132, 255);
            text = Color.White;
        }
        else
        {
            fill = _hover ? Color.FromArgb(44, 48, 58) : Color.FromArgb(32, 36, 44);
            border = _hover ? Color.FromArgb(70, 76, 90) : Color.FromArgb(50, 54, 64);
            text = Color.FromArgb(220, 224, 232);
        }

        if (fill != Color.Transparent)
        {
            using var brush = new SolidBrush(fill);
            g.FillPath(brush, path);
        }

        if (border != Color.Empty)
        {
            using var pen = new Pen(border, 1);
            g.DrawPath(pen, path);
        }

        TextRenderer.DrawText(g, Text, Font, rect, text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    private static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>圆角面板（输入框底板）。</summary>
internal sealed class RoundedPanel : Panel
{
    public Color BorderColor { get; set; } = Color.FromArgb(44, 48, 58);
    public int Radius { get; set; } = 10;

    public RoundedPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = RoundButtonShape(rect, Radius);
        using var brush = new SolidBrush(BackColor);
        using var pen = new Pen(BorderColor, 1);
        g.FillPath(brush, path);
        g.DrawPath(pen, path);
    }

    private static GraphicsPath RoundButtonShape(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>细进度条（深色主题，圆角，带填充动画感）。</summary>
internal sealed class ThinProgressBar : Control
{
    private int _value;
    private int _maximum = 100;

    public int Value
    {
        get => _value;
        set
        {
            _value = Math.Max(0, Math.Min(value, _maximum));
            Invalidate();
        }
    }

    public int Maximum
    {
        get => _maximum;
        set
        {
            _maximum = Math.Max(1, value);
            Invalidate();
        }
    }

    public ThinProgressBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var track = new Rectangle(0, 0, Width, Height);
        using (var trackBrush = new SolidBrush(Color.FromArgb(38, 42, 52)))
        using (var trackPath = Round(track, Height / 2))
        {
            g.FillPath(trackBrush, trackPath);
        }

        if (_value > 0)
        {
            var w = Math.Max(Height, (int)(Width * (_value / (double)_maximum)));
            var fill = new Rectangle(0, 0, w, Height);
            using var fillBrush = new LinearGradientBrush(fill,
                Color.FromArgb(76, 132, 255), Color.FromArgb(120, 200, 255), 0f);
            using var fillPath = Round(fill, Height / 2);
            g.FillPath(fillBrush, fillPath);
        }
    }

    private static GraphicsPath Round(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = Math.Max(2, radius * 2);
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
