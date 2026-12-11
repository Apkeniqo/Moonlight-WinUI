using System;
using System.Collections.Generic;
using System.IO;

namespace MoonlightWinUI;

/// <summary>
/// 统一的配置文件存取：<c>%LOCALAPPDATA%\MoonlightForPC</c> → <c>%TEMP%\MoonlightForPC</c> → 程序目录。
/// 原子写（tmp + Move），任一级失败立即降级，全程不阻塞；所有失败都写 <c>storage-error.log</c>。
/// </summary>
/// <remarks>
/// 存在原因：某些环境下应用进程写 <c>%LOCALAPPDATA%</c> 会被拒（实测 Access denied，
/// 而 PowerShell 同路径可写），此前 HostStore / StreamSettings 各自 try/catch，
/// 写失败后静默丢数据 —— 表现为"删了电脑重启又回来"。
/// </remarks>
internal static class AppDataStore
{
    private static readonly object Gate = new();

    public static string PrimaryDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MoonlightForPC");

    public static string TempDir => Path.Combine(Path.GetTempPath(), "MoonlightForPC");

    public static string ExeDir => AppContext.BaseDirectory;

    /// <summary>按优先级给出候选目录（主 → TEMP → 程序目录）。</summary>
    public static IEnumerable<string> DirCandidates()
    {
        yield return PrimaryDir;
        yield return TempDir;
        yield return ExeDir;
    }

    /// <summary>
    /// 找要读的配置文件：候选目录里可能有历史遗留的旧文件（比如主目录写不进时，
    /// 新数据落在 TEMP / 程序目录），所以取**最后修改时间最新**的那一份，
    /// 而不是固定优先级——否则会读到旧文件，表现为"删掉的电脑重启又回来"。
    /// </summary>
    public static string? FindExisting(string fileName)
    {
        string? newest = null;
        DateTime newestTime = DateTime.MinValue;

        foreach (var dir in DirCandidates())
        {
            try
            {
                var path = Path.Combine(dir, fileName);
                if (!File.Exists(path))
                {
                    continue;
                }

                var stamp = File.GetLastWriteTimeUtc(path);
                if (newest is null || stamp > newestTime)
                {
                    newest = path;
                    newestTime = stamp;
                }
            }
            catch
            {
                // 目录不可访问，试下一个
            }
        }

        return newest;
    }

    /// <summary>按候选顺序尝试原子写入；成功返回 true。</summary>
    public static bool TryWrite(string fileName, string content)
    {
        lock (Gate)
        {
            foreach (var dir in DirCandidates())
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    var target = Path.Combine(dir, fileName);
                    var tmp = target + ".tmp";
                    File.WriteAllText(tmp, content);
                    File.Move(tmp, target, overwrite: true);

                    if (dir != PrimaryDir)
                    {
                        Log($"{fileName} 主路径不可写，回退到 {dir}");
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    try { File.Delete(Path.Combine(dir, fileName + ".tmp")); } catch { }
                    Log($"{fileName} 写入失败 dir={dir} {ex.GetType().Name}: {ex.Message}");
                }
            }

            return false;
        }
    }

    /// <summary>按候选顺序尝试追加一行；成功返回 true。</summary>
    public static bool Append(string fileName, string line)
    {
        lock (Gate)
        {
            foreach (var dir in DirCandidates())
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(Path.Combine(dir, fileName), line);
                    return true;
                }
                catch
                {
                    // 试下一个目录
                }
            }

            return false;
        }
    }

    private static void Log(string line)
    {
        // 这里本身就是"主路径写不进"的现场记录，不能再写程序目录（安装版同样写不进）
        try
        {
            Directory.CreateDirectory(TempDir);
            File.AppendAllText(
                Path.Combine(TempDir, "storage-error.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
        }
        catch
        {
            // 连日志都写不了就算了
        }
    }
}
