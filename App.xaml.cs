using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Xaml;

namespace MoonlightWinUI;

public partial class App : Application
{
    internal const string ProductName = "Moonlight for Windows";

    // ---- 单实例 ----
    // 命名互斥量判定“是否已有实例”；第二次启动通过命名管道通知已有实例把窗口前置，然后自己退出。
    // 用 Local\ 前缀：同一登录会话内单实例（多用户各开一个互不影响）。
    private const string SingleInstanceMutexName = @"Local\MoonlightForPC.SingleInstance";
    private const string ActivatePipeName = "MoonlightForPC.Activate";
    private const int SwRestore = 9;

    private static Mutex? _instanceMutex;
    private Microsoft.UI.Dispatching.DispatcherQueue? _uiQueue;
    private Window? _window;

    public App()
    {
        // 已在运行：通知已有窗口前置后立刻退出。要放在 InitializeComponent 之前，
        // 否则 XAML 资源会初始化一遍，重复启动会闪一下。
        _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            RequestActivateExistingInstance();
            Environment.Exit(0);
            return;
        }

        InitializeComponent();
        UnhandledException += OnUnhandledException;

        // 兜底：DispatcherQueue 定时器 / 后台线程里的未处理异常不走 XAML 的 UnhandledException，
        // 这类崩溃以前是"什么都不留直接闪退"；挂上这两个至少能记进 startup-error.txt。
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log("AppDomain", e.ExceptionObject as Exception
                ?? new Exception(e.ExceptionObject?.ToString() ?? "unknown"));

        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log("TaskScheduler", e.Exception);
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            // 日志镜像目录：native 的 ML_OpenLogFile 读这个环境变量（远程排障用）
            try
            {
                var logDir = StreamSettings.Load().LogDir;
                if (!string.IsNullOrWhiteSpace(logDir))
                {
                    Environment.SetEnvironmentVariable("ML_LOG_DIR", logDir);
                }
            }
            catch
            {
            }

            // 先把旧版本留在 exe 目录的配对身份搬到 %LOCALAPPDATA%，再打开主窗口
            CredStore.EnsureMigrated();

            _window = new MainWindow();

            // Activate 之前把窗口矩形压成目标值：只调 AppWindow 的话，第一次 ShowWindow
            // 仍可能用 WinUI 缓存的默认矩形，表现为"先闪一个比主窗口大的黑窗"。
            if (_window is MainWindow main)
            {
                main.PrepareBeforeShow();
            }

            _window.Activate();
            StartActivateListener();
        }
        catch (Exception ex)
        {
            Log("OnLaunched", ex);
            throw;
        }
    }

    /// <summary>第二次启动时调用：让已有实例的窗口回到前台。</summary>
    private static void RequestActivateExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", ActivatePipeName, PipeDirection.Out);
            client.Connect(1500);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            writer.WriteLine("activate");
            return;
        }
        catch
        {
            // 管道没起来（老版本实例 / 权限异常）：退回按进程找窗口
        }

        try
        {
            var self = Environment.ProcessId;
            foreach (var process in System.Diagnostics.Process.GetProcessesByName("MoonlightWinUI"))
            {
                using (process)
                {
                    if (process.Id == self)
                    {
                        continue;
                    }

                    var hwnd = process.MainWindowHandle;
                    if (hwnd == IntPtr.Zero)
                    {
                        continue;
                    }

                    ShowWindow(hwnd, SwRestore);
                    SetForegroundWindow(hwnd);
                    return;
                }
            }
        }
        catch
        {
            // 前置失败就算了，至少保证只跑一个实例
        }
    }

    /// <summary>已有实例在后台线程监听管道：收到消息就在 UI 线程把主窗口叫到前台。</summary>
    private void StartActivateListener()
    {
        // 后台线程拿不到 UI 队列，先在 UI 线程存下来
        _uiQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

        var thread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        ActivatePipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.None);
                    server.WaitForConnection();
                    using var reader = new StreamReader(server);
                    reader.ReadLine();
                    _uiQueue?.TryEnqueue(BringToFront);
                }
                catch
                {
                    Thread.Sleep(200);
                }
            }
        })
        {
            IsBackground = true,
            Name = "single-instance-activate",
        };
        thread.Start();
    }

    private void BringToFront()
    {
        if (_window is null)
        {
            return;
        }

        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
            if (hwnd != IntPtr.Zero)
            {
                if (IsIconic(hwnd))
                {
                    ShowWindow(hwnd, SwRestore);
                }

                SetForegroundWindow(hwnd);
            }

            _window.Activate();
        }
        catch (Exception ex)
        {
            Log("BringToFront", ex);
        }
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        Log("UnhandledException", e.Exception);
    }

    private static void Log(string tag, Exception ex)
    {
        // 写 %LOCALAPPDATA%\MoonlightForPC（安装版在 Program Files，普通权限写不进去，
        // 以前写 AppContext.BaseDirectory 等于把崩溃记录静默丢掉了）。
        var line = $"[{DateTime.Now:HH:mm:ss}] {tag}: {ex}\r\n\r\n";

        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MoonlightForPC");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "startup-error.txt"), line);
            return;
        }
        catch
        {
            // 落盘失败再退回程序目录
        }

        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "startup-error.txt"), line);
        }
        catch
        {
            // 连日志都写不了就算了
        }
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);
}
