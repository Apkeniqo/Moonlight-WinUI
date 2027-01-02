using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace MoonlightWinUI;

/// <summary>
/// 主机剪贴板轮询的时间策略：空闲保守；发出文件 offer 后短期加速；
/// 观察到分块请求或分块仍在处理时保持快速轮询；全部处理完并静默后回到空闲。
/// 时间由调用方以毫秒传入，纯状态机，便于离线模拟。
/// </summary>
internal sealed class ClipboardPollPolicy
{
    public const int IdleIntervalMs = 700;
    public const int ActiveIntervalMs = 20;
    public const int PublishBurstMs = 2000;
    public const int ChunkQuietMs = 500;
    public const int MaxItemsPerPoll = 8;
    public const int MaxPendingChunks = 16;
    public const int MaxChunkWorkers = 2;

    private long _fastUntilMs = long.MinValue;

    public void Reset()
    {
        _fastUntilMs = long.MinValue;
    }

    public void OnPublishSent(long nowMs)
    {
        Extend(nowMs + PublishBurstMs);
    }

    public void OnChunkObserved(long nowMs)
    {
        Extend(nowMs + ChunkQuietMs);
    }

    public bool IsActive(long nowMs, bool chunkBusy)
        => chunkBusy || nowMs < _fastUntilMs;

    public int IntervalMs(long nowMs, bool chunkBusy)
        => IsActive(nowMs, chunkBusy) ? ActiveIntervalMs : IdleIntervalMs;

    public int BatchLimit(long nowMs, bool chunkBusy)
        => IsActive(nowMs, chunkBusy) ? MaxItemsPerPoll : 1;

    private void Extend(long untilMs)
    {
        if (untilMs > _fastUntilMs)
        {
            _fastUntilMs = untilMs;
        }
    }
}

/// <summary>
/// 分块请求的有界队列 + 固定上限后台工作循环。
/// HandleChunkRequest 是同步阻塞 I/O，只能在工作线程执行；同时最多 MaxChunkWorkers 个循环，
/// 队列空即退出，不常驻、不无限 Task.Run。队列满时 TryEnqueue 返回 false，调用方应停止取原生队列，避免丢包。
/// </summary>
internal sealed class ClipboardChunkDispatcher
{
    private readonly struct ChunkJob
    {
        public ChunkJob(string request, string host, int httpsPort)
        {
            Request = request;
            Host = host;
            HttpsPort = httpsPort;
        }

        public string Request { get; }

        public string Host { get; }

        public int HttpsPort { get; }
    }

    private readonly Func<string, string, int, bool> _handler;
    private readonly int _maxPending;
    private readonly int _maxWorkers;
    private readonly ConcurrentQueue<ChunkJob> _queue = new();
    private int _pending;
    private int _workers;

    public ClipboardChunkDispatcher(
        Func<string, string, int, bool> handler,
        int maxPending = ClipboardPollPolicy.MaxPendingChunks,
        int maxWorkers = ClipboardPollPolicy.MaxChunkWorkers)
    {
        if (handler is null)
        {
            throw new ArgumentNullException(nameof(handler));
        }

        if (maxPending <= 0 || maxWorkers <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPending), "队列和并发上限必须大于 0");
        }

        _handler = handler;
        _maxPending = maxPending;
        _maxWorkers = maxWorkers;
    }

    public bool IsFull => Volatile.Read(ref _pending) >= _maxPending;

    public bool IsBusy => !_queue.IsEmpty
                       || Volatile.Read(ref _pending) > 0
                       || Volatile.Read(ref _workers) > 0;

    public int PendingCount => Volatile.Read(ref _pending);

    public int ActiveWorkers => Volatile.Read(ref _workers);

    public bool TryEnqueue(string request, string host, int httpsPort)
    {
        while (true)
        {
            var current = Volatile.Read(ref _pending);
            if (current >= _maxPending)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _pending, current + 1, current) == current)
            {
                break;
            }
        }

        _queue.Enqueue(new ChunkJob(request, host, httpsPort));
        TryStartWorker();
        return true;
    }

    /// <summary>窗口关闭时丢弃尚未开始的请求；已在执行的工作循环自行收尾退出。</summary>
    public int ClearPending()
    {
        var removed = 0;
        while (_queue.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _pending);
            removed++;
        }

        return removed;
    }

    private void TryStartWorker()
    {
        while (true)
        {
            var workers = Volatile.Read(ref _workers);
            if (workers >= _maxWorkers)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _workers, workers + 1, workers) == workers)
            {
                _ = Task.Run(WorkerLoop);
                return;
            }
        }
    }

    private void WorkerLoop()
    {
        try
        {
            while (_queue.TryDequeue(out var job))
            {
                Interlocked.Decrement(ref _pending);
                try
                {
                    _handler(job.Request, job.Host, job.HttpsPort);
                }
                catch
                {
                    // 单个请求失败不能拖垮工作循环；结果由 HostFileOffer 自身日志记录。
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _workers);
            // 与 TryEnqueue/ClearPending 竞态兜底：退出前再确认一次，有队列就补一个工作循环。
            if (!_queue.IsEmpty)
            {
                TryStartWorker();
            }
        }
    }
}
