namespace MoonlightWinUI;

/// <summary>
/// 诊断日志：统一追加到 %LOCALAPPDATA%\MoonlightForPC\&lt;fileName&gt;，失败静默。
/// 安装版 exe 目录不可写，所以日志不落在程序目录。
/// </summary>
internal static class DiagLog
{
    /// <summary>追加一行 "HH:mm:ss.fff 内容"；目录不存在时自动创建。</summary>
    public static void Write(string fileName, string line)
    {
        try
        {
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MoonlightForPC");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(dir, fileName),
                $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}
