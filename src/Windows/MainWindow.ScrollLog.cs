using System.Text;
using System.Threading.Channels;

namespace MoonlightWinUI;

public sealed partial class MainWindow
{
    // 高频滚动日志：仅写 %LOCALAPPDATA%\MoonlightForPC\app.log；队列有界，满了丢新行。
    private const int ScrollLogQueueCapacity = 2048, ScrollLogBatchSize = 256, ScrollLogWriteAttempts = 4;

    private static readonly Channel<string> s_scrollLogChannel =
        Channel.CreateBounded<string>(new BoundedChannelOptions(ScrollLogQueueCapacity)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });

    private static int s_scrollLogStarted;

    /// <summary>调用线程按原格式采集时刻并入队；后台单消费者聚合后批量写盘。</summary>
    private static void LogScrollDiag(string message)
    {
        if (!LoggingEnabled) return;

        var line = $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}";
        if (Interlocked.CompareExchange(ref s_scrollLogStarted, 1, 0) == 0)
            _ = Task.Run(ConsumeScrollLogAsync);
        s_scrollLogChannel.Writer.TryWrite(line);
    }

    private static async Task ConsumeScrollLogAsync()
    {
        var reader = s_scrollLogChannel.Reader;
        try
        {
            while (await reader.WaitToReadAsync())
            {
                // 第一条到达后再等约 40ms，真正把同一轮滚动的日志聚合起来，而不是每条事件写一次。
                await Task.Delay(40);

                var batch = new StringBuilder();
                var lines = 0;
                while (lines < ScrollLogBatchSize && reader.TryRead(out var line))
                {
                    if (!LoggingEnabled) continue;
                    batch.Append(line);
                    lines++;
                }
                if (lines > 0) await WriteScrollLogAsync(batch.ToString());
            }
        }
        catch
        {
            // 诊断日志不能影响应用；意外异常仅停止消费，队列仍有界。
        }
    }

    private static async Task WriteScrollLogAsync(string text)
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData)) return;   // 取值偶发为空，不能算出相对路径

            var dir = Path.Combine(localAppData, "MoonlightForPC");
            var path = Path.Combine(dir, "app.log");
            for (var attempt = 0; attempt < ScrollLogWriteAttempts; attempt++)
            {
                if (!LoggingEnabled) return;

                try
                {
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(path, text);
                    return;
                }
                catch (IOException) when (attempt + 1 < ScrollLogWriteAttempts)
                {
                    // 与原有同步日志写同一文件，可能短暂占用冲突；有限退避重试，之后丢弃本批。
                    await Task.Delay(15 * (attempt + 1));
                }
            }
        }
        catch
        {
            // 权限/目录不可写等：丢弃本批，不降级到 exe/TEMP。
        }
    }
}
