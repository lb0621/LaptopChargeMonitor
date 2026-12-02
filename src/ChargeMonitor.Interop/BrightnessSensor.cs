using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ChargeMonitor.Interop;

/// <summary>
/// 内屏亮度（0-100）。走 DDC/CI，单次读取在部分机型上可达数十毫秒，
/// 因此这里带一个缓存：调用方可以每秒问，但真正访问硬件有最小间隔。
/// </summary>
public sealed class BrightnessSensor
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public IntPtr Handle;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint size, [Out] PhysicalMonitor[] monitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(IntPtr monitor, out uint minimum, out uint current, out uint maximum);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr monitor, byte code,
        out int type, out uint current, out uint maximum);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint size, [Out] PhysicalMonitor[] monitors);

    private readonly MonitorEnumProc _callback; // 必须持有引用，否则枚举期间会被 GC 回收

    /// <summary>两次真正读硬件之间的最小间隔。校准窗口打开时会临时缩短。</summary>
    public TimeSpan MinInterval { get; set; }

    private double? _cached;
    private DateTime _lastRead = DateTime.MinValue;
    private bool _supported = true;
    private long _lastCostMs;

    /// <param name="minInterval">两次真正读硬件之间的最小间隔。</param>
    public BrightnessSensor(TimeSpan? minInterval = null)
    {
        MinInterval = minInterval ?? TimeSpan.FromSeconds(30);
        _callback = OnMonitor;
    }

    /// <summary>该机型是否成功读到过亮度。</summary>
    public bool IsSupported => _supported;

    public bool HasValue => _cached is not null;

    /// <summary>上次访问硬件的耗时，供诊断显示。</summary>
    public TimeSpan LastCost => TimeSpan.FromMilliseconds(_lastCostMs);

    /// <summary>取亮度百分比；未到刷新间隔时返回上次结果。</summary>
    public double? Read()
    {
        if (DateTime.UtcNow - _lastRead < MinInterval)
            return _cached;

        _lastRead = DateTime.UtcNow;
        var watch = Stopwatch.StartNew();

        try
        {
            _cached = Query();
            _supported = _cached is not null;
        }
        catch
        {
            _cached = null;
            _supported = false;
        }
        finally
        {
            watch.Stop();
            _lastCostMs = watch.ElapsedMilliseconds;
        }

        return _cached;
    }

    /// <summary>跳过缓存立刻读一次，校准窗口需要实时值。</summary>
    public double? ReadNow()
    {
        _lastRead = DateTime.MinValue;
        return Read();
    }

    private double? Query()
    {
        double? result = null;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            if (result is not null)
                return true;

            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out uint count) || count == 0)
                return true;

            var monitors = new PhysicalMonitor[count];
            if (!GetPhysicalMonitorsFromHMONITOR(monitor, count, monitors))
                return true;

            try
            {
                foreach (PhysicalMonitor item in monitors)
                {
                    if (item.Handle == IntPtr.Zero)
                        continue;

                    if (GetMonitorBrightness(item.Handle, out uint min, out uint current, out uint max) && max > min)
                    {
                        result = Math.Clamp((current - min) * 100.0 / (max - min), 0, 100);
                        break;
                    }

                    // 部分面板不支持 GetMonitorBrightness，但直接读 VCP 0x10 可以
                    if (GetVCPFeatureAndVCPFeatureReply(item.Handle, 0x10, out _, out uint vcpCurrent, out uint vcpMax)
                        && vcpMax > 0 && vcpCurrent <= vcpMax)
                    {
                        result = Math.Clamp(vcpCurrent * 100.0 / vcpMax, 0, 100);
                        break;
                    }
                }
            }
            finally
            {
                DestroyPhysicalMonitors(count, monitors);
            }

            return true;
        }, IntPtr.Zero);

        return result;
    }

    private bool OnMonitor(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data) => true;
}
