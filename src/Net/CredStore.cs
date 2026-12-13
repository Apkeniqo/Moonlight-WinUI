using System;
using System.Collections.Generic;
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

            var dir = ResolveDir();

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

    /// <summary>
    /// 启动时主动搬一次旧身份。
    /// 否则只有等用户去连接/配对（第一次访问 <see cref="Dir"/>）才迁移，
    /// 而那时已经因为"证书不存在"报错了。
    /// </summary>
    public static void EnsureMigrated()
    {
        AppDataStore.Append("app.log",
            $"{DateTime.Now:HH:mm:ss.fff} creds: migrate start src={ExeCredsDir} srcExists={Directory.Exists(ExeCredsDir)}{Environment.NewLine}");

        _ = Dir;

        AppDataStore.Append("app.log",
            $"{DateTime.Now:HH:mm:ss.fff} creds: migrate end dir={Dir} hasIdentity={HasIdentity}{Environment.NewLine}");
    }

    public static string CrtPath => PathOf(CrtName);
    public static string KeyPath => PathOf(KeyName);
    public static string UidPath => PathOf(UidName);

    /// <summary>身份文件是否齐全（缺一个就需要重新配对）。</summary>
    public static bool HasIdentity => File.Exists(CrtPath) && File.Exists(KeyPath);

    /// <summary>旧位置：exe 所在目录的 creds（1.1.75 及更早版本都放这里，安装版就是 Program Files 下）。</summary>
    private static string ExeCredsDir => Path.Combine(AppContext.BaseDirectory, "creds");

    /// <summary>新位置：%LOCALAPPDATA%\MoonlightForPC\creds。</summary>
    private static string PrimaryCredsDir => Path.Combine(AppDataStore.PrimaryDir, "creds");

    /// <summary>
    /// 选身份目录。顺序：
    ///   1. 新位置已有完整身份 → 用新位置；
    ///   2. 旧位置（exe 目录）已有完整身份 → **直接用旧位置**（升级用户不必依赖复制，复制可能被拒）；
    ///   3. 都没有 → 尝试新建新位置（写不进去就退回 exe 目录）。
    /// 注意：不要在这里再次访问 <see cref="Dir"/>，会递归。
    /// </summary>
    private static string ResolveDir()
    {
        var primary = PrimaryCredsDir;
        var exe = ExeCredsDir;

        if (HasIdentityIn(primary))
        {
            return primary;
        }

        if (HasIdentityIn(exe))
        {
            AppDataStore.Append("app.log",
                $"{DateTime.Now:HH:mm:ss.fff} creds: 使用 exe 目录旧身份 {exe}{Environment.NewLine}");
            return exe;
        }

        try
        {
            Directory.CreateDirectory(primary);
            return primary;
        }
        catch (Exception ex)
        {
            AppDataStore.Append("app.log",
                $"{DateTime.Now:HH:mm:ss.fff} creds: 主目录不可用，回退 exe 目录 {ex.GetType().Name}: {ex.Message}{Environment.NewLine}");
        }

        try
        {
            Directory.CreateDirectory(exe);
        }
        catch
        {
            // 都建不出来就让配对流程报错
        }

        return exe;
    }

    private static bool HasIdentityIn(string dir) =>
        File.Exists(Path.Combine(dir, CrtName)) && File.Exists(Path.Combine(dir, KeyName));

    /// <summary>从 exe 目录的旧位置把身份搬过来（只补缺失的文件，不覆盖）。</summary>
    private static void MigrateFromExeDir(string targetDir)
    {
        var moved = new List<string>();
        try
        {
            var srcDir = ExeCredsDir;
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
                    moved.Add(name);
                }
            }

            if (moved.Count > 0)
            {
                AppDataStore.Append("app.log",
                    $"{DateTime.Now:HH:mm:ss.fff} creds: 已从 exe 目录迁移 {string.Join(",", moved)} → {targetDir}{Environment.NewLine}");
            }
        }
        catch (Exception ex)
        {
            // 迁移失败不影响启动，配对流程会重新生成
            AppDataStore.Append("app.log",
                $"{DateTime.Now:HH:mm:ss.fff} creds: 迁移失败 {ex.GetType().Name}: {ex.Message}{Environment.NewLine}");
        }
    }
}
