using System.Text;

namespace GamepadTests;

internal static class Program
{
    private static int Main(string[] args)
    {
        // 最高优先级：在任何 SDL 加载/初始化之前冻结“禁用真实设备后端”的环境变量。
        SdlSession.InstallEnvironment();
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { /* 输出重定向到旧控制台时忽略 */ }

        try
        {
            SdlSession.CheckDllVersion();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("环境前提失败: " + ex.Message);
            return 2;
        }

        var cases = Tests.Build();
        int rc = Runner.RunAll(cases, args);
        try { SdlSession.Shutdown(); } catch { }
        return rc;
    }
}
