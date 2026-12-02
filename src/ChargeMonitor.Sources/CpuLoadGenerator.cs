using System.Diagnostics;

namespace ChargeMonitor.Sources;

/// <summary>
/// 校准用的稳定 CPU 负载。按占空比在固定周期里忙/闲，把封装功耗推到一个可重复的台阶上，
/// 让「充电器读数」这一侧有稳定的被测量。
///
/// 只占用 ProcessorCount-1 个线程，留一个核给界面与采样线程，
/// 否则界面卡顿会让稳定判定失真。
/// </summary>
public sealed class CpuLoadGenerator : IDisposable
{
    private static double _sink; // 防止忙循环被 JIT 优化掉

    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private List<Thread> _threads = new();
    private int _level;
    private bool _disposed;

    /// <summary>当前档位（0 表示已停止）。</summary>
    public int Level
    {
        get { lock (_gate) return _level; }
    }

    public bool IsRunning => Level > 0;

    public int ThreadCount => Math.Max(1, Environment.ProcessorCount - 1);

    /// <summary>当前档位已经运行了多久，用于「跑到稳态」的兜底判定。</summary>
    public TimeSpan LevelElapsed
    {
        get { lock (_gate) return _levelSince is null ? TimeSpan.Zero : DateTime.UtcNow - _levelSince.Value; }
    }

    private DateTime? _levelSince;

    /// <summary>设置负载档位：0 停止，其余为单核占用百分比。</summary>
    public void SetLevel(int percent)
    {
        percent = Math.Clamp(percent, 0, 95);

        lock (_gate)
        {
            if (_disposed || percent == _level)
                return;

            StopLocked();
            _level = percent;
            _levelSince = percent == 0 ? null : DateTime.UtcNow;

            if (percent == 0)
                return;

            _cts = new CancellationTokenSource();
            CancellationToken token = _cts.Token;

            for (int i = 0; i < ThreadCount; i++)
            {
                var thread = new Thread(() => Worker(percent, token))
                {
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal,
                    Name = $"calib-load-{i}"
                };
                _threads.Add(thread);
                thread.Start();
            }
        }
    }

    private static void Worker(int percent, CancellationToken token)
    {
        // 20 ms 一个周期：够细，又不会让 Sleep(1) 的空转开销盖过负载本身
        const double cycleMs = 20.0;
        double busyMs = cycleMs * percent / 100.0;

        while (!token.IsCancellationRequested)
        {
            long start = Stopwatch.GetTimestamp();
            long busyTicks = (long)(busyMs / 1000.0 * Stopwatch.Frequency);
            long cycleTicks = (long)(cycleMs / 1000.0 * Stopwatch.Frequency);

            while (Stopwatch.GetTimestamp() - start < busyTicks)
                Burn();

            while (Stopwatch.GetTimestamp() - start < cycleTicks)
            {
                if (token.WaitHandle.WaitOne(1))
                    return;
            }
        }
    }

    /// <summary>
    /// 一小段密集浮点运算。用 sqrt 而不是纯乘加，是因为乘加的 IPC 太高、
    /// 功耗抬不起来（实测 60% 占用只多 5 W），开方单元的功耗明显更高。
    /// </summary>
    private static void Burn()
    {
        double value = 1.0000001;
        for (int i = 0; i < 300; i++)
            value = Math.Sqrt(value * 1.0000003 + 0.0000001);

        _sink = value;
    }

    private void StopLocked()
    {
        if (_cts is null)
            return;

        _cts.Cancel();
        foreach (Thread thread in _threads)
            thread.Join(200);

        _threads.Clear();
        _cts.Dispose();
        _cts = null;
        _level = 0;
        _levelSince = null;
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopLocked();
            _level = 0;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            StopLocked();
        }
    }
}
