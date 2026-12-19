using MoonlightWinUI;

namespace GamepadTests;

/// <summary>
/// 一个用例的测试夹具：测试进程的 SDL 隔离环境 + 生产 GamepadInput + 它创建的虚拟手柄。
/// GamepadInput 直接使用 src/Streaming 下链接进来的真实生产类型（不是替身）。
/// </summary>
internal sealed class Rig : IDisposable
{
    private readonly List<VirtualGamepad> _devices = new();

    public GamepadInput Input { get; }

    public Rig(bool xboxEnabled = true, bool dualSenseEnabled = true)
    {
        SdlSession.EnsureInitialized();
        Input = new GamepadInput(TestLog.Add, xboxEnabled, dualSenseEnabled);
    }

    /// <summary>模拟 Xbox 手柄：Microsoft VID/PID，Xbox Wireless Controller 名称，无触摸板。</summary>
    public VirtualGamepad Xbox(string name = "Xbox Wireless Controller", ushort vendor = 0x045e, ushort product = 0x0b12)
    {
        var d = VirtualGamepad.Attach(name, vendor, product, nfingers: 0);
        _devices.Add(d);
        return d;
    }

    /// <summary>模拟 PS5 DualSense：Sony VID/PID，DualSense Wireless Controller 名称，2 指触摸板。</summary>
    public VirtualGamepad Ps5(string name = "DualSense Wireless Controller", ushort vendor = 0x054c, ushort product = 0x0ce6)
    {
        var d = VirtualGamepad.Attach(name, vendor, product, nfingers: 2);
        _devices.Add(d);
        return d;
    }

    public int Prepare() => Input.Prepare();
    public void Tick(bool focused = true) => Input.Tick(focused);
    public void Suspend() => Input.Suspend();

    public void Dispose()
    {
        try { Input.Dispose(); } catch { /* 释放尽力而为 */ }
        foreach (var d in _devices)
        {
            try { d.Dispose(); } catch { /* 释放尽力而为 */ }
        }
        _devices.Clear();
        // 这里不调用 SDL_Quit：测试进程持有的 SDL 引用在整个套件结束才释放，
        // Runner 才能在用例结束后检查虚拟设备是否全部真实分离。
    }
}
