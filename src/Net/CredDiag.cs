using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace MoonlightWinUI;

/// <summary>
/// 身份目录的现场诊断：谁在跑、令牌完整性级别、目标目录能不能写。
///
/// 为什么需要：同一份代码在 A 机能写 <c>%LOCALAPPDATA%</c>、在 B 机报
/// <c>UnauthorizedAccessException</c>，但 ACL / 受控文件夹访问都正常。
/// 最可能是"令牌完整性级别"（低完整性进程写中等完整性对象会被 MIC 拒绝，即使 ACL 放行），
/// 这三项一打出来就能定性。
/// </summary>
internal static class CredDiag
{
    private const int TokenIntegrityLevel = 25;

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_MANDATORY_LABEL
    {
        public IntPtr Label;
    }

    /// <summary>令牌完整性：Low / Medium / High / System（取 SID 最后一个子权限值）。</summary>
    public static string IntegrityLevel()
    {
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), 0x0008 /*TOKEN_QUERY*/, out token))
            {
                return "unknown(OpenProcessToken)";
            }

            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out var needed);
            if (needed <= 0)
            {
                return "unknown(size)";
            }

            var buffer = Marshal.AllocHGlobal(needed);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, needed, out _))
                {
                    return "unknown(GetTokenInformation)";
                }

                var label = Marshal.PtrToStructure<TOKEN_MANDATORY_LABEL>(buffer);
                var sid = label.Label;
                var count = Marshal.ReadByte(sid, 1);                  // SubAuthorityCount
                var rid = Marshal.ReadInt32(sid, 8 + (count - 1) * 4); // 最后一个子权限
                return rid switch
                {
                    0x0000 => "Untrusted",
                    0x1000 => "Low",
                    0x2000 => "Medium",
                    0x2100 => "Medium-Plus",
                    0x3000 => "High",
                    0x4000 => "System",
                    _ => $"Other(0x{rid:X})",
                };
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex)
        {
            return $"unknown({ex.GetType().Name})";
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }
        }
    }

    /// <summary>往目录里写一个临时文件测能不能写；返回 "ok" 或异常摘要。</summary>
    public static string WriteTest(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, $".wtest-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return "ok";
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>输出一行完整诊断（写 app.log）。</summary>
    public static void Report(string primaryDir, string exeDir)
    {
        var sb = new StringBuilder();
        sb.Append($"{DateTime.Now:HH:mm:ss.fff} creds-diag: ")
          .Append($"user={Safe(() => WindowsIdentity.GetCurrent().Name)} ")
          .Append($"admin={Safe(() => (WindowsIdentity.GetCurrent().Owner?.Value is not null && new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)).ToString())} ")
          .Append($"il={IntegrityLevel()} ")
          .Append($"primaryWrite=[{WriteTest(primaryDir)}] ")
          .Append($"exeWrite=[{WriteTest(exeDir)}] ")
          .Append($"primary={primaryDir} exe={exeDir}")
          .Append(Environment.NewLine);

        AppDataStore.Append("app.log", sb.ToString());
    }

    private static string Safe(Func<string?> f)
    {
        try
        {
            return f() ?? "null";
        }
        catch
        {
            return "err";
        }
    }
}
