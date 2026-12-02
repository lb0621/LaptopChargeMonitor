using System.Diagnostics;
using ChargeMonitor.Core.Models;

namespace ChargeMonitor.Core.Sampling;

/// <summary>
/// 唯一的采样定时器：一个后台循环，串行调用数据源，避免线程池抖动。
/// 只做「采集 + 分发」，不做任何 UI 操作。
/// </summary>
public sealed class SamplingScheduler : IDisposable
{
    private readonly Func<PowerSnapshot> _producer;
    private readonly Action<PowerSnapshot> _sink;
    private readonly object _gate = new();
    private readonly object _sampleGate = new();

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private TimeSpan _interval;
    private int _pendingSample;
    private long _lastEmitTicks;
    private bool _disposed;

    /// <summary>两次采样之间的最小间隔，防止系统事件风暴产生重复样本。</summary>
    private const double MinEmitIntervalMs = 180;

    /// <summary>上一次采样（数据源侧）耗时。</summary>
    public TimeSpan LastSampleCost { get; private set; }

    public TimeSpan Interval
    {
        get { lock (_gate) return _interval; }
    }

    public SamplingScheduler(Func<PowerSnapshot> producer, Action<PowerSnapshot> sink, TimeSpan interval)
    {
        _producer = producer;
        _sink = sink;
        _interval = interval <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : interval;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _loop is not null)
                return;

            _cts = new CancellationTokenSource();
            _loop = Task.Factory.StartNew(
                () => RunAsync(_cts.Token),
                _cts.Token,
                TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default).Unwrap();
        }
    }

    public void SetInterval(TimeSpan interval)
    {
        if (interval < TimeSpan.FromMilliseconds(200))
            interval = TimeSpan.FromMilliseconds(200);

        bool running;
        lock (_gate)
        {
            if (Math.Abs((_interval - interval).TotalMilliseconds) < 1)
                return;
            running = _loop is not null;
            _interval = interval;
        }

        if (!running)
            return;

        Stop();
        Start();
    }

    private async Task RunAsync(CancellationToken token)
    {
        TimeSpan interval;
        lock (_gate) interval = _interval;

        using var timer = new PeriodicTimer(interval);

        // 首帧立即采一次，避免界面空等一个周期
        TryEmit();

        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    if (Math.Abs((_interval - interval).TotalMilliseconds) >= 1)
                        break; // 间隔已变更，由 SetInterval 重启循环
                }

                TryEmit();
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
    }

    /// <summary>
    /// 请求一次「计划外」采样，用于响应电源插拔等系统事件。
    /// 并发请求会被合并为一次，避免事件风暴把线程池打满。
    /// </summary>
    public void RequestSample()
    {
        if (_disposed)
            return;

        if (Interlocked.Exchange(ref _pendingSample, 1) == 1)
            return;

        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            Interlocked.Exchange(ref _pendingSample, 0);
            if (!_disposed)
                TryEmit();
        }, null);
    }

    private void TryEmit()
    {
        // 定时循环与事件触发可能同时到达，串行化避免两个线程同时读同一个电池句柄
        lock (_sampleGate)
        {
            long start = Stopwatch.GetTimestamp();

            // 电源通知在启动和切换电源方案时会连续广播，太密就丢掉，避免时间轴挤成一团
            if (_lastEmitTicks != 0)
            {
                double sinceMs = (start - _lastEmitTicks) * 1000.0 / Stopwatch.Frequency;
                if (sinceMs < MinEmitIntervalMs)
                    return;
            }

            _lastEmitTicks = start;

            try
            {
                PowerSnapshot snapshot = _producer();
                LastSampleCost = Stopwatch.GetElapsedTime(start);
                _sink(snapshot);
            }
            catch (Exception ex)
            {
                _sink(new PowerSnapshot { Note = "采样异常：" + ex.Message });
            }
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_gate)
        {
            cts = _cts;
            loop = _loop;
            _cts = null;
            _loop = null;
        }

        if (cts is null || loop is null)
            return;

        try
        {
            cts.Cancel();
            loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 忽略停止过程中的异常
        }
        finally
        {
            cts.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
    }
}
