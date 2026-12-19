using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using MoonlightWinUI;

namespace GamepadBridgeTests;

/// <summary>
/// 真实 mlrender.dll 手柄桥（MS_Gamepad* 导出）的离线验收。
/// 用法：GamepadBridgeTests.exe &lt;本地应用输出目录&gt;
/// 只加载该目录的 mlrender.dll 及其运行依赖；不建立连接、不访问网络 / 设备 / 用户数据。
/// 生产桥接不吞 P/Invoke 异常：旧 DLL 缺导出会在预检（导出表 / Prelink）失败，真实调用也会抛
/// EntryPointNotFoundException，因此这里显式检查导出并捕获异常，绝不把异常当成“未连接”。
/// 退出码：0 全部通过；1 验收失败；2 参数或加载错误。
/// </summary>
internal static class Program
{
    private const string NativeDllName = "mlrender.dll";

    // 实际生产桥接中的 6 个 P/Invoke 声明（EntryPoint 未改写，导出名即 C 侧 MS_Gamepad*）。
    private static readonly string[] ExpectedPInvokes =
    {
        "MS_GamepadSetLaunchMask",
        "MS_GamepadIsConnected",
        "MS_GamepadArrival",
        "MS_GamepadSend",
        "MS_GamepadTouch",
        "MS_GamepadTakeFeedback",
    };

    // mlrender.dll 的 PE 静态导入依赖（缺少任何一个 LoadLibraryEx 都会失败）。
    private static readonly string[] RequiredRuntimeDeps =
    {
        "avcodec-63.dll", "avutil-61.dll", "swscale-10.dll",
        "libssl-3-x64.dll", "libcrypto-3-x64.dll", "opus.dll",
    };

    // 传递 / 延迟依赖：若已被加载，同样必须来自应用输出目录。
    private static readonly string[] OptionalRuntimeDeps = { "avformat-63.dll", "dav1d.dll" };

    private static readonly int[] ValidSlots = { 0, 1, 2, 3 };
    private static readonly int[] BadSlots = { -1, 4, 12, int.MinValue, int.MaxValue };

    private const uint LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR = 0x00000100;
    private const uint LOAD_LIBRARY_SEARCH_DEFAULT_DIRS = 0x00001000;

    private static int _passed;
    private static int _failed;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDefaultDllDirectories(uint directoryFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AddDllDirectory(string newDirectory);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetModuleFileNameW(IntPtr hModule, [Out] StringBuilder lpFilename, uint nSize);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TakeFeedbackNative(int slot, out int low, out int high, out int left, out int right);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IsConnectedNative();

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { /* 无控制台 / 重定向时保持默认编码 */ }

        if (args.Length != 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            Console.Error.WriteLine("用法: GamepadBridgeTests <本地应用输出目录>");
            Console.Error.WriteLine("  示例: GamepadBridgeTests \"bin\\x64\\Debug\\net8.0-windows10.0.19041.0\\win-x64\"");
            Console.Error.WriteLine("  该目录必须包含重新构建的 mlrender.dll 及其运行依赖（FFmpeg / OpenSSL / opus）。");
            return 2;
        }

        string appDir;
        try { appDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[0])); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"错误: 应用输出目录参数无效: {args[0]}（{ex.Message}）");
            return 2;
        }
        if (!Directory.Exists(appDir)) { Console.Error.WriteLine($"错误: 应用输出目录不存在: {appDir}"); return 2; }

        string mlPath = Path.Combine(appDir, NativeDllName);
        if (!File.Exists(mlPath)) { Console.Error.WriteLine($"错误: 目录中没有 {NativeDllName}: {mlPath}"); return 2; }

        var fi = new FileInfo(mlPath);
        Console.WriteLine("== mlrender.dll 手柄桥离线验收 ==");
        Console.WriteLine($"应用输出目录: {appDir}");
        Console.WriteLine($"{NativeDllName}: {fi.Length} 字节, 修改时间 {fi.LastWriteTime:yyyy-MM-dd HH:mm:ss}");
        Console.WriteLine();

        // [1] 只让本进程从应用输出目录（及系统目录）解析原生依赖，再显式加载该目录的 mlrender.dll。
        Console.WriteLine("[1] 加载应用输出目录中的 mlrender.dll 与运行依赖");
        bool preloaded = GetModuleHandleW(NativeDllName) != IntPtr.Zero;
        Check("加载前进程内没有已加载的 mlrender.dll", !preloaded, preloaded ? "进程已预加载，无法保证命中指定目录" : "新进程");
        Check("SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_DEFAULT_DIRS)", SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_DEFAULT_DIRS), $"Win32={Marshal.GetLastWin32Error()}");
        IntPtr dirCookie = AddDllDirectory(appDir);
        Check($"AddDllDirectory({appDir})", dirCookie != IntPtr.Zero, $"Win32={Marshal.GetLastWin32Error()}");

        // 显式用 DLL 所在目录 + 默认目录（应用目录 / System32）解析依赖：不搜索 PATH / 当前目录。
        IntPtr module = LoadLibraryExW(mlPath, IntPtr.Zero, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        if (module == IntPtr.Zero)
        {
            Check($"LoadLibraryExW({mlPath})", false, $"Win32={Marshal.GetLastWin32Error()}");
            return Finish();
        }
        Check($"LoadLibraryExW({mlPath})", true, $"模块句柄=0x{module.ToInt64():X}");
        Check("实际加载的 mlrender.dll 就是应用输出目录这一份", string.Equals(ModulePath(module), mlPath, StringComparison.OrdinalIgnoreCase), ModulePath(module));

        foreach (var dep in RequiredRuntimeDeps)
        {
            IntPtr h = GetModuleHandleW(dep);
            string depPath = h == IntPtr.Zero ? "" : ModulePath(h);
            bool ok = h != IntPtr.Zero && string.Equals(Path.GetDirectoryName(depPath), appDir, StringComparison.OrdinalIgnoreCase);
            Check($"静态运行依赖 {dep} 从应用输出目录加载", ok, h == IntPtr.Zero ? "未加载" : depPath);
        }
        foreach (var dep in OptionalRuntimeDeps)
        {
            IntPtr h = GetModuleHandleW(dep);
            if (h == IntPtr.Zero) { Console.WriteLine($"  [信息] 间接运行依赖 {dep} 当前未加载（传递/延迟依赖，可忽略）"); continue; }
            string depPath = ModulePath(h);
            Check($"间接运行依赖 {dep} 从应用输出目录加载", string.Equals(Path.GetDirectoryName(depPath), appDir, StringComparison.OrdinalIgnoreCase), depPath);
        }
        Console.WriteLine();

        // [2] 链接的生产桥接公开面 + P/Invoke 声明与真实 DLL 导出表 / CLR 解析的一致性。
        Console.WriteLine("[2] P/Invoke 声明与 mlrender.dll 导出一致性");
        int failuresBeforeConsistency = _failed;
        Type bridge = typeof(GamepadBridge);
        Check("链接的是实际生产桥接类型 MoonlightWinUI.GamepadBridge（internal static）",
              bridge.FullName == "MoonlightWinUI.GamepadBridge" && bridge.IsAbstract && bridge.IsSealed, bridge.FullName ?? "(null)");
        CheckManagedSurface(bridge);

        var pinvokes = bridge.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                             .Where(m => (m.Attributes & MethodAttributes.PinvokeImpl) != 0)
                             .OrderBy(m => m.Name, StringComparer.Ordinal).ToList();
        bool namesMatch = pinvokes.Count == ExpectedPInvokes.Length
                          && ExpectedPInvokes.OrderBy(n => n, StringComparer.Ordinal).SequenceEqual(pinvokes.Select(m => m.Name), StringComparer.Ordinal);
        Check("桥接声明了且仅声明了 6 个预期的 MS_Gamepad* P/Invoke", namesMatch, string.Join(", ", pinvokes.Select(m => m.Name)));

        foreach (var m in pinvokes)
        {
            DllImportAttribute? attr = null;
            try { attr = m.GetCustomAttribute<DllImportAttribute>(inherit: false); } catch { /* 按缺失处理 */ }
            if (attr is null) { Check($"P/Invoke {m.Name}: 可读取 DllImport 元数据", false, "未读取到 DllImportAttribute"); continue; }

            string entry = string.IsNullOrEmpty(attr.EntryPoint) ? m.Name : attr.EntryPoint!;
            Check($"P/Invoke {m.Name}: DllImport 库名为 {NativeDllName}", string.Equals(attr.Value, NativeDllName, StringComparison.OrdinalIgnoreCase), attr.Value);
            Check($"P/Invoke {m.Name}: CallingConvention == Cdecl", attr.CallingConvention == CallingConvention.Cdecl, attr.CallingConvention.ToString());
            bool exported = NativeLibrary.TryGetExport(module, entry, out IntPtr fn) && fn != IntPtr.Zero;
            Check($"P/Invoke {m.Name}: 导出 {entry} 存在于已加载的 mlrender.dll", exported,
                  exported ? $"地址=0x{fn.ToInt64():X}" : "导出表中缺失（可能是未重新构建的旧原生库）");

            bool prelinked = true;
            string resolve;
            try { Marshal.Prelink(m); resolve = "CLR 解析成功"; }
            catch (Exception ex) { prelinked = false; resolve = ex.GetType().Name + ": " + ex.Message; }
            Check($"P/Invoke {m.Name}: Marshal.Prelink 解析到真实导出", prelinked, resolve);
        }
        Console.WriteLine();
        if (_failed > failuresBeforeConsistency)
        {
            Console.Error.WriteLine("P/Invoke 声明/导出/CLR 解析校验未通过，停止行为调用（缺失导出会让真实 P/Invoke 抛 EntryPointNotFoundException）。");
            Console.Error.WriteLine("请先重新构建原生 mlsession.cpp，并把新的 mlrender.dll 放到上述应用输出目录。");
            return Finish();
        }

        // 行为阶段：任何未预期的 P/Invoke 异常都记为失败（桥接不吞异常，异常不等于“未连接”）。
        try
        {
            RunBehavior(module);
        }
        catch (Exception ex)
        {
            Check("行为阶段真实 P/Invoke 调用抛出未预期异常", false, $"{ex.GetType().FullName}: {ex.Message}");
        }

        return Finish();
    }

    private static void RunBehavior(IntPtr module)
    {
        // [3] 未连接：本进程不建立任何串流会话，IsConnected 必为 false；全部入口仍要真实调用到。
        Console.WriteLine("[3] 未连接状态：全部入口真实 P/Invoke 调用");
        bool initiallyConnected = GamepadBridge.IsConnected;
        Check("未连接基线: IsConnected == false", !initiallyConnected, $"IsConnected={initiallyConnected}");

        // SetLaunchMask 为 void：只能验证“可反复调用而不抛异常”；导出与 Prelink 已在 [2] 校验。
        bool setMaskThrew = false;
        string setMaskErr = "";
        try
        {
            foreach (int mask in new[] { 0, 1, 0xF, 0x10, -1, int.MaxValue, int.MinValue, 0x5A5A5A5A })
                GamepadBridge.SetLaunchMask(mask);
        }
        catch (Exception ex) { setMaskThrew = true; setMaskErr = ex.GetType().Name + ": " + ex.Message; }
        Check("SetLaunchMask 对 0/1/0xF/0x10/-1/int.MaxValue/int.MinValue/0x5A5A5A5A 均安全返回", !setMaskThrew, setMaskErr);
        Check("SetLaunchMask 之后 IsConnected 仍为 false", !GamepadBridge.IsConnected, $"IsConnected={GamepadBridge.IsConnected}");

        foreach (int slot in ValidSlots)
        {
            ExpectInt($"未连接 Arrival(slot={slot}, mask=0x{1 << slot:X}, type=1(Xbox), buttons=0, caps=0) 返回 -1",
                      GamepadBridge.Arrival(slot, 1 << slot, 1, 0, 0), -1);
            ExpectInt($"未连接 Arrival(slot={slot}, mask=0xF, type=2(PS), buttons=-1, caps=0xFFFF) 返回 -1",
                      GamepadBridge.Arrival(slot, 0xF, 2, -1, 0xFFFF), -1);
            ExpectInt($"未连接 Send(slot={slot}, mask=0x{1 << slot:X}, 中立) 返回 -1",
                      GamepadBridge.Send(slot, 1 << slot, 0, 0, 0, 0, 0, 0, 0), -1);
            ExpectInt($"未连接 Send(slot={slot}, mask=0xF, 边界 buttons/扳机/摇杆) 返回 -1",
                      GamepadBridge.Send(slot, 0xF, -1, 255, 255, -32768, 32767, -32768, 32767), -1);
            ExpectInt($"未连接 Send(slot={slot}, mask=-1, 越界 lt=300/rt=-7/摇杆=40000/-40000) 返回 -1",
                      GamepadBridge.Send(slot, -1, 0, 300, -7, 40000, -40000, 40000, -40000), -1);
            for (int kind = 1; kind <= 4; kind++)
            {
                ExpectInt($"未连接 Touch(slot={slot}, kind={kind}, finger=0, 0.5/0.5/0.5) 返回 -1",
                          GamepadBridge.Touch(slot, kind, 0, 0.5f, 0.5f, 0.5f), -1);
            }
            ExpectInt($"未连接 Touch(slot={slot}, kind=3(MOVE), finger=1, NaN/2.0/-1.0) 返回 -1",
                      GamepadBridge.Touch(slot, 3, 1, float.NaN, 2.0f, -1.0f), -1);
            ExpectInt($"未连接 Touch(slot={slot}, kind=1(DOWN), finger=1, +Inf/-Inf/NaN) 返回 -1",
                      GamepadBridge.Touch(slot, 1, 1, float.PositiveInfinity, float.NegativeInfinity, float.NaN), -1);
            ExpectNoFeedback($"未连接 TakeFeedback(slot={slot}) 返回 false 且四值清零", slot);
        }
        Check("未连接全部调用后 IsConnected 仍为 false", !GamepadBridge.IsConnected, $"IsConnected={GamepadBridge.IsConnected}");
        Console.WriteLine();

        // [4] 非法槽：-2（优先于连接检查）；反馈 false 且四值写 0；进程不崩溃。
        Console.WriteLine("[4] 非法槽：早退且不崩溃（到达/状态/触摸 -2；反馈 false 且清零）");
        foreach (int slot in BadSlots)
        {
            ExpectInt($"非法槽 {slot}: Arrival(mask=1, type=1, buttons=0, caps=0) 返回 -2",
                      GamepadBridge.Arrival(slot, 1, 1, 0, 0), -2);
            ExpectInt($"非法槽 {slot}: Arrival(mask=-1, type=-1, buttons=-1, caps=-1) 返回 -2",
                      GamepadBridge.Arrival(slot, -1, -1, -1, -1), -2);
            ExpectInt($"非法槽 {slot}: Send(mask=1, 全 0) 返回 -2",
                      GamepadBridge.Send(slot, 1, 0, 0, 0, 0, 0, 0, 0), -2);
            ExpectInt($"非法槽 {slot}: Send(mask=-1, 极值参数) 返回 -2",
                      GamepadBridge.Send(slot, -1, -1, 999, -999, 99999, -99999, int.MinValue, int.MaxValue), -2);
            ExpectInt($"非法槽 {slot}: Touch(kind=1, finger=0, 0.5/0.5/0.5) 返回 -2",
                      GamepadBridge.Touch(slot, 1, 0, 0.5f, 0.5f, 0.5f), -2);
            ExpectInt($"非法槽 {slot}: Touch(kind=0, finger=-1) 返回 -2（槽优先）",
                      GamepadBridge.Touch(slot, 0, -1, 0f, 0f, 0f), -2);
            ExpectNoFeedback($"非法槽 {slot}: TakeFeedback 返回 false 且四值清零", slot);
        }
        Check("非法槽全部调用后 IsConnected 仍为 false", !GamepadBridge.IsConnected, $"IsConnected={GamepadBridge.IsConnected}");
        Console.WriteLine();

        // [5] 合法槽但触摸 kind / finger 非法：-2 早退，不调用 MLC、不崩溃。
        Console.WriteLine("[5] 合法槽但非法触摸参数：早退（-2），不崩溃");
        foreach (int kind in new[] { -2, -1, 0, 5, 6, int.MaxValue, int.MinValue })
        {
            ExpectInt($"Touch(slot=0, kind={kind}, finger=0) 返回 -2",
                      GamepadBridge.Touch(0, kind, 0, 0.5f, 0.5f, 0.5f), -2);
        }
        foreach (int finger in new[] { -1, -2, int.MinValue })
        {
            ExpectInt($"Touch(slot=0, kind=1, finger={finger}) 返回 -2",
                      GamepadBridge.Touch(0, 1, finger, 0.5f, 0.5f, 0.5f), -2);
        }
        Check("非法触摸参数后 IsConnected 仍为 false", !GamepadBridge.IsConnected, $"IsConnected={GamepadBridge.IsConnected}");
        Console.WriteLine();

        // [6] 直接调用原生导出（绕过托管层早退）：验证原生自己的非法槽防护（写指针不越界）。
        Console.WriteLine("[6] 原生导出层直接调用：非法槽不写越界、不崩溃");
        TakeFeedbackNative rawTake = Marshal.GetDelegateForFunctionPointer<TakeFeedbackNative>(
            NativeLibrary.GetExport(module, "MS_GamepadTakeFeedback"));
        IsConnectedNative rawConnected = Marshal.GetDelegateForFunctionPointer<IsConnectedNative>(
            NativeLibrary.GetExport(module, "MS_GamepadIsConnected"));
        ExpectInt("原生 MS_GamepadIsConnected() 返回 0（未连接）", rawConnected(), 0);
        foreach (int slot in BadSlots)
        {
            int rc = rawTake(slot, out int low, out int high, out int left, out int right);
            Check($"原生 MS_GamepadTakeFeedback(非法槽 {slot}) 返回 0 且四值写 0",
                  rc == 0 && low == 0 && high == 0 && left == 0 && right == 0,
                  $"返回={rc}, low={low}, high={high}, left={left}, right={right}");
        }
        {
            int rc = rawTake(0, out int low, out int high, out int left, out int right);
            Check("原生 MS_GamepadTakeFeedback(槽 0, 未连接) 返回 0 且四值写 0",
                  rc == 0 && low == 0 && high == 0 && left == 0 && right == 0,
                  $"返回={rc}, low={low}, high={high}, left={left}, right={right}");
        }
        Check("原生层直接调用后 IsConnected 仍为 false", !GamepadBridge.IsConnected, $"IsConnected={GamepadBridge.IsConnected}");
    }

    private static string ModulePath(IntPtr hModule)
    {
        var sb = new StringBuilder(1024);
        uint n = GetModuleFileNameW(hModule, sb, (uint)sb.Capacity);
        return n == 0 || n >= sb.Capacity ? "" : sb.ToString();
    }

    private static void CheckManagedSurface(Type bridge)
    {
        PropertyInfo? connected = bridge.GetProperty("IsConnected", BindingFlags.Public | BindingFlags.Static);
        Check("托管入口属性 IsConnected（public static bool，只读）",
              connected is not null && connected.PropertyType == typeof(bool) && connected.GetGetMethod() is not null,
              connected is null ? "未找到 public static 属性 IsConnected" : connected.ToString() ?? "");

        Type byRefInt = typeof(int).MakeByRefType();
        CheckMethod(bridge, "SetLaunchMask", typeof(void), typeof(int));
        CheckMethod(bridge, "Arrival", typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int));
        CheckMethod(bridge, "Send", typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int));
        CheckMethod(bridge, "Touch", typeof(int), typeof(int), typeof(int), typeof(int), typeof(float), typeof(float), typeof(float));
        CheckMethod(bridge, "TakeFeedback", typeof(bool), typeof(int), byRefInt, byRefInt, byRefInt, byRefInt);
    }

    private static void CheckMethod(Type bridge, string name, Type returnType, params Type[] parameters)
    {
        MethodInfo? m = bridge.GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, parameters, null);
        bool ok = m is not null && m.ReturnType == returnType;
        string sig = $"{name}({string.Join(", ", parameters.Select(p => p.IsByRef ? $"out {p.GetElementType()!.Name}" : p.Name))})";
        Check($"托管入口 {sig} 返回 {(returnType == typeof(void) ? "void" : returnType.Name)}", ok, ok ? "签名一致" : "缺失或签名不一致");
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok) { _passed++; Console.WriteLine($"  [通过] {name}" + (detail.Length > 0 ? $" — {detail}" : "")); }
        else { _failed++; Console.WriteLine($"  [失败] {name}" + (detail.Length > 0 ? $" — {detail}" : "")); }
    }

    private static void ExpectInt(string name, int actual, int expected)
    {
        Check(name, actual == expected, actual == expected ? actual.ToString() : $"实际 {actual}，期望 {expected}");
    }

    private static void ExpectNoFeedback(string what, int slot)
    {
        bool updated;
        int low, high, left, right;
        try { updated = GamepadBridge.TakeFeedback(slot, out low, out high, out left, out right); }
        catch (Exception ex) { Check(what, false, $"抛出 {ex.GetType().Name}: {ex.Message}"); return; }
        Check(what, !updated && low == 0 && high == 0 && left == 0 && right == 0,
              $"返回={updated}, low={low}, high={high}, left={left}, right={right}");
    }

    private static int Finish()
    {
        Console.WriteLine();
        Console.WriteLine($"结果: {_passed} 项通过, {_failed} 项失败");
        Console.WriteLine(_failed == 0
            ? "验收结论: 通过（P/Invoke 全部入口可用；未连接拒绝发送/反馈；非法槽不崩溃）"
            : "验收结论: 失败");
        return _failed == 0 ? 0 : 1;
    }
}
