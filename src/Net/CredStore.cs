using System;
using System.IO;

namespace MoonlightWinUI;

/// <summary>
/// 客户端配对身份（client.crt / client.key / uniqueid.txt）的存放位置。
///
/// 为什么不再放 exe 目录：
///   - 安装版在 C:\Program Files，普通权限写不进去（重新配对会失败）；
///   - 开发版（bin\x64\Debug）和安装版应该是**同一份身份**，否则每换一个构建就变成“未配对”，
///     报错还是 OpenSSL 的 <c>load client certificate: No such file or directory</c>。
///
/// 现在统一放 %LOCALAPPDATA%\MoonlightForPC\creds（和日志同一个根），
/// 首次访问时如果本地没有、而 exe 目录里有旧身份，会自动复制过来（兼容老版本配对过的用户）。
/// </summary>
internal static class CredStore
{
    public const string CrtName = "client.crt";
    public const string KeyName = "client.key";
    public const string UidName = "uniqueid.txt";

    private static string? _dir;
    private static bool _migrated;

    /// <summary>身份目录（保证存在）。</summary>
    public static string Dir
    {
        get
        {
            if (_dir is not null)
            {
                return _dir;
            }

            var dir = Path.Combine(AppDataStore.PrimaryDir, "creds");
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch
            {
                // 目录建不出来时退回 exe 目录，至少老用户还能用
                dir = CredStore.Dir;
            }

            if (!_migrated)
            {
                _migrated = true;
                MigrateFromExeDir(dir);
            }

            _dir = dir;
            return dir;
        }
    }

    public static string PathOf(string fileName) => Path.Combine(Dir, fileName);

    public static string CrtPath => PathOf(CrtName);
    public static string KeyPath => PathOf(KeyName);
    public static string UidPath => PathOf(UidName);

    /// <summary>身份文件是否齐全（缺一个就需要重新配对）。</summary>
    public static bool HasIdentity => File.Exists(CrtPath) && File.Exists(KeyPath);

    /// <summary>从 exe 目录的旧位置把身份搬过来（只补缺失的文件，不覆盖）。</summary>
    private static void MigrateFromExeDir(string targetDir)
    {
        try
        {
            var srcDir = CredStore.Dir;
            if (!Directory.Exists(srcDir))
            {
                return;
            }

            // 同一个目录就不用搬了
            if (string.Equals(
                    Path.GetFullPath(srcDir).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            foreach (var name in new[] { CrtName, KeyName, UidName })
            {
                var src = Path.Combine(srcDir, name);
                var dst = Path.Combine(targetDir, name);
                if (File.Exists(src) && !File.Exists(dst))
                {
                    File.Copy(src, dst, overwrite: false);
                }
            }
        }
        catch
        {
            // 迁移失败不影响启动，配对流程会重新生成
        }
    }
}
