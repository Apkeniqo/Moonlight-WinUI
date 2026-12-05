namespace MoonlightWinUI;

/// <summary>
/// 诊断日志：统一追加到配置目录（%LOCALAPPDATA%\MoonlightForPC，写不进时自动回退 TEMP / 程序目录）。
/// 走 AppDataStore，保证日志和配置文件落在同一套可写位置，不会因为主目录被拒写而丢日志。
/// </summary>
internal static class DiagLog
{
    /// <summary>追加一行 "HH:mm:ss.fff 内容"。</summary>
    public static void Write(string fileName, string line)
    {
        AppDataStore.Append(fileName, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
    }
}
