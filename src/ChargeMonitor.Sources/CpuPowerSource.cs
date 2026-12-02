using ChargeMonitor.Interop;

namespace ChargeMonitor.Sources;

/// <summary>
/// CPU 封装功耗，来自 Windows 能耗表（Intel RAPL）。
/// 计数器不可用时返回 null，由上层退化为基线估算。
///
/// 两个坑必须处理：
/// 1. PDH 的 Power 是速率计数器，进程刚起来时算的是「启动以来的平均」，
///    会把 WPF 初始化那一下的尖峰算进去（实测 53 W），所以启动 1.5 秒内不采信。
/// 2. 单点读数抖动可达 ±3 W，用三点中值压掉尖峰，代价是滞后一秒。
/// </summary>
public sealed class CpuPowerSource : IDisposable
{
    private static readonly string[] CandidatePaths =
    {
        @"\Energy Meter(rapl_package0_pkg)\Power",
        @"\Energy Meter(rapl_package0_pp0)\Power"
    };

    private readonly DateTime _createdAt = DateTime.UtcNow;
    private readonly double[] _window = new double[3];

    private PdhCounter? _counter;
    private int _windowCount;
    private int _windowHead;
    private double? _last;
    private bool _disposed;

    public bool IsAvailable => _counter?.IsValid == true;

    /// <summary>启动后 1.5 秒内 PDH 速率计数器还算不出有意义的瞬时值。</summary>
    public bool IsWarmingUp => DateTime.UtcNow - _createdAt < TimeSpan.FromSeconds(2.5);

    public CpuPowerSource()
    {
        foreach (string path in CandidatePaths)
        {
            var counter = new PdhCounter(path);
            if (counter.IsValid)
            {
                // 预热一次，避免首个读数无效
                counter.ReadMilliwatts();
                _counter = counter;
                break;
            }
            counter.Dispose();
        }
    }

    public double? ReadWatts()
    {
        if (_disposed || _counter is null)
            return null;

        // 启动窗口内的读数含初始化尖峰，直接丢弃
        if (IsWarmingUp)
            return null;

        double? milliwatts = _counter.ReadMilliwatts();
        if (milliwatts is not double mw)
            return _last;

        double watts = mw / 1000.0;
        if (watts is < 0 or > 300)
            return _last;

        _window[_windowHead] = watts;
        _windowHead = (_windowHead + 1) % _window.Length;
        if (_windowCount < _window.Length)
            _windowCount++;

        _last = Math.Round(Median(), 1);
        return _last;
    }

    private double Median()
    {
        double a = _window[0];
        double b = _window[1];
        double c = _window[2];

        return _windowCount switch
        {
            1 => a,
            2 => (a + b) / 2,
            _ => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c))
        };
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _counter?.Dispose();
        _counter = null;
    }
}
