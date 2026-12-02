using ChargeMonitor.Core.Models;
using ChargeMonitor.Interop;

namespace ChargeMonitor.Sources;

public readonly record struct BatterySample(
    double? Watts,
    bool NativeRate,
    bool Calibrating,
    BatteryFlowState State,
    bool PowerOnline,
    double Voltage,
    double? Current,
    int SocPercent,
    double RemainingWh,
    double FullChargeWh,
    double DesignWh,
    string Name);

/// <summary>
/// 电池数据源：优先使用驱动原生 Rate，缺失时用容量差分推算。
/// 电池句柄常驻，单次读取只有两次 IOCTL，成本在微秒级。
/// </summary>
public sealed class BatterySource : IDisposable
{
    private readonly DifferentialPowerEstimator _estimator = new();
    private readonly double[] _rateWindow = new double[4];
    private readonly double[] _medianScratch = new double[4];

    private List<BatteryDevice> _devices = new();
    private int _rateWindowHead;
    private int _rateWindowCount;
    private BatteryFlowState _rateState = BatteryFlowState.Unknown;
    private int _idleReads;
    private int _zeroRateStreak;
    private bool _disposed;

    public bool HasDevice => _devices.Count > 0;

    public BatterySource()
    {
        TryOpenDevices();
    }

    private void TryOpenDevices()
    {
        try
        {
            _devices = BatteryDevice.OpenAll();
        }
        catch
        {
            _devices = new List<BatteryDevice>();
        }
    }

    public BatterySample? Read()
    {
        if (_disposed)
            return null;

        // 冷启动时驱动可能还没就绪，每隔若干次重试一次
        if (_devices.Count == 0 && ++_idleReads % 10 == 0)
            TryOpenDevices();

        if (_devices.Count == 0)
            return null;

        double capacity = 0, full = 0, design = 0, voltage = 0;
        long rateMw = 0;
        bool anyRate = false;
        bool relative = false;
        bool onLine = false;
        uint powerState = 0;
        string name = "电池";

        int valid = 0;
        for (int i = _devices.Count - 1; i >= 0; i--)
        {
            BatteryRaw? raw = _devices[i].Read();
            if (raw is not BatteryRaw r)
            {
                _devices[i].Dispose();
                _devices.RemoveAt(i);
                continue;
            }

            valid++;
            powerState |= r.PowerState;
            onLine |= (r.PowerState & BatteryRaw.StateOnLine) != 0;
            relative |= r.CapacityRelative;
            if (r.DeviceName.Length > 0)
                name = r.DeviceName;

            if (r.CapacityMwh != BatteryRaw.UnknownCapacity)
                capacity += r.CapacityMwh;

            full += r.FullChargedMwh;
            design += r.DesignedMwh;

            if (r.VoltageMv != BatteryRaw.UnknownVoltage && r.VoltageMv > voltage)
                voltage = r.VoltageMv / 1000.0;

            if (r.RateMw != BatteryRaw.UnknownRate)
            {
                anyRate = true;
                rateMw += r.RateMw;
            }
        }

        if (valid == 0)
            return null;

        var state = ResolveState(powerState);
        bool calibrating = false;
        bool nativeUsable;

        if (!anyRate)
        {
            nativeUsable = false;
        }
        else if (rateMw != 0)
        {
            nativeUsable = true;
            _zeroRateStreak = 0;
        }
        else if (state == BatteryFlowState.Idle)
        {
            // 静置时 0 W 是真实值，不用差分
            nativeUsable = true;
            _zeroRateStreak = 0;
        }
        else
        {
            // 充放电中却一直报 0，多半是该驱动不支持 Rate，连续 10 次后改用差分
            _zeroRateStreak++;
            nativeUsable = _zeroRateStreak < 10;
        }

        double? watts;

        if (nativeUsable)
        {
            double magnitude = Math.Abs(rateMw / 1000.0);
            double signed = state == BatteryFlowState.Discharging ? -magnitude : magnitude;
            watts = FilterRate(signed, state);
            _estimator.Reset();
        }
        else
        {
            // 容量差分：需要至少 20 秒的容量序列，期间标记为「校准中」
            var (estimated, stillCalibrating) = _estimator.Update(DateTimeOffset.Now, capacity, state);
            watts = estimated;
            calibrating = stillCalibrating;
        }

        double? current = null;
        if (watts is double w && voltage > 0.5)
            current = w / voltage;

        int soc = -1;
        if (full > 0 && capacity > 0)
            soc = (int)Math.Clamp(Math.Round(capacity / full * 100.0), 0, 100);

        return new BatterySample(
            watts,
            anyRate,
            calibrating,
            state,
            onLine,
            voltage,
            current,
            soc,
            capacity / 1000.0,
            full / 1000.0,
            design / 1000.0,
            name);
    }

    /// <summary>
    /// 驱动上报的 Rate 偶发单点跳变（量化噪声或固件瞬时值），
    /// 超过「中位数 ± max(6W, 80%)」就按中位数压制；充放电切换时清空窗口，避免启动延迟。
    /// </summary>
    private double FilterRate(double watts, BatteryFlowState state)
    {
        if (state != _rateState)
        {
            _rateState = state;
            _rateWindowHead = 0;
            _rateWindowCount = 0;
        }

        double result = watts;

        if (_rateWindowCount >= 2)
        {
            for (int i = 0; i < _rateWindowCount; i++)
                _medianScratch[i] = _rateWindow[(_rateWindowHead + i) % _rateWindow.Length];

            Array.Sort(_medianScratch, 0, _rateWindowCount);
            double median = _medianScratch[_rateWindowCount / 2];
            double threshold = Math.Max(6.0, Math.Abs(median) * 0.8);

            if (Math.Abs(watts - median) > threshold)
                result = median;
        }

        // 窗口里存原始值，否则压制后的值会把窗口也带偏，永远追不上真实变化
        _rateWindow[_rateWindowHead] = watts;
        _rateWindowHead = (_rateWindowHead + 1) % _rateWindow.Length;
        if (_rateWindowCount < _rateWindow.Length)
            _rateWindowCount++;

        if (Math.Abs(result) < 0.3)
            result = 0;

        return Math.Round(result, 1);
    }

    private static BatteryFlowState ResolveState(uint powerState)
    {
        bool charging = (powerState & BatteryRaw.StateCharging) != 0;
        bool discharging = (powerState & BatteryRaw.StateDischarging) != 0;

        if (charging && !discharging)
            return BatteryFlowState.Charging;
        if (discharging && !charging)
            return BatteryFlowState.Discharging;
        if (!charging && !discharging)
            return BatteryFlowState.Idle;
        return BatteryFlowState.Unknown;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        foreach (BatteryDevice device in _devices)
            device.Dispose();
        _devices.Clear();
    }
}

/// <summary>
/// 容量差分功率估算：对剩余容量做最小二乘斜率，再指数平滑。
/// 本机（ThinkBook 16 G4+ IAP）驱动不上报 Rate，只能靠这条路。
/// </summary>
public sealed class DifferentialPowerEstimator
{
    private readonly Queue<(DateTimeOffset Timestamp, double MilliWattHours)> _samples = new();
    private readonly TimeSpan _window = TimeSpan.FromSeconds(60);
    private readonly TimeSpan _minWindow = TimeSpan.FromSeconds(20);

    private double? _smoothed;

    public void Reset()
    {
        _samples.Clear();
        _smoothed = null;
    }

    public (double? Watts, bool Calibrating) Update(DateTimeOffset now, double remainingMwh, BatteryFlowState state)
    {
        if (remainingMwh <= 0)
            return (null, true);

        _samples.Enqueue((now, remainingMwh));
        while (_samples.Count > 4 && now - _samples.Peek().Timestamp > _window)
            _samples.Dequeue();

        if (state == BatteryFlowState.Idle)
        {
            _smoothed = 0;
            return (0, false);
        }

        if (_samples.Count < 4 || now - _samples.Peek().Timestamp < _minWindow)
            return (null, true);

        double slope = LeastSquaresSlope();
        if (double.IsNaN(slope) || double.IsInfinity(slope))
            return (null, true);

        // mWh/秒 → W，正数表示充电
        double watts = Math.Clamp(slope * 3.6, -250, 250);

        _smoothed = _smoothed is double previous
            ? previous + 0.35 * (watts - previous)
            : watts;

        if (Math.Abs(_smoothed.Value) < 0.4)
            _smoothed = 0;

        return (Math.Round(_smoothed.Value, 1), false);
    }

    private double LeastSquaresSlope()
    {
        double n = 0, sumX = 0, sumY = 0, sumXy = 0, sumXx = 0;
        DateTimeOffset origin = _samples.Peek().Timestamp;

        foreach ((DateTimeOffset timestamp, double mwh) in _samples)
        {
            double x = (timestamp - origin).TotalSeconds;
            n++;
            sumX += x;
            sumY += mwh;
            sumXy += x * mwh;
            sumXx += x * x;
        }

        double denominator = n * sumXx - sumX * sumX;
        if (Math.Abs(denominator) < 1e-6)
            return double.NaN;

        return (n * sumXy - sumX * sumY) / denominator;
    }
}
