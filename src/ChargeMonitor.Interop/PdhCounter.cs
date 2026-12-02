namespace ChargeMonitor.Interop;

/// <summary>
/// 读取 Windows 能耗表（Energy Meter / Intel RAPL）里的封装功耗，单位毫瓦。
/// 用 PdhAddEnglishCounter 避免中文系统下计数器名被本地化导致路径失效。
/// </summary>
public sealed class PdhCounter : IDisposable
{
    private IntPtr _query;
    private IntPtr _counter;
    private bool _disposed;

    public bool IsValid => _counter != IntPtr.Zero;

    public PdhCounter(string englishCounterPath)
    {
        if (NativeMethods.PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0)
            return;

        if (NativeMethods.PdhAddEnglishCounterW(_query, englishCounterPath, IntPtr.Zero, out _counter) != 0)
        {
            _counter = IntPtr.Zero;
            NativeMethods.PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }
    }

    /// <summary>返回毫瓦值；计数器不可用或数据异常时返回 null。</summary>
    public double? ReadMilliwatts()
    {
        if (_disposed || !IsValid)
            return null;

        if (NativeMethods.PdhCollectQueryData(_query) != 0)
            return null;

        var value = new NativeMethods.PDH_FMT_COUNTERVALUE();
        if (NativeMethods.PdhGetFormattedCounterValue(_counter, NativeMethods.PDH_FMT_DOUBLE, out _, ref value) != 0)
            return null;

        double mw = value.doubleValue;
        // 合理性保护：0 ~ 300W，超出视为无效读数
        if (double.IsNaN(mw) || mw < 0 || mw > 300_000)
            return null;

        return mw;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_query != IntPtr.Zero)
        {
            NativeMethods.PdhCloseQuery(_query);
            _query = IntPtr.Zero;
            _counter = IntPtr.Zero;
        }
    }
}
