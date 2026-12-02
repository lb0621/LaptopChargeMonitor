using ChargeMonitor.Core.Models;
using ChargeMonitor.Core.Services;
using ChargeMonitor.Interop;

namespace ChargeMonitor.Sources;

/// <summary>
/// 把各路原始数据拼成一份快照。适配器输入功率没有原生接口，这里按
/// 「固定件基线 + CPU 封装折算 + 屏幕背光 + 充电功率折算」估算。
///
/// 早期版本只算「CPU + 一个 5 W 的固定基线 + 电池充电功率」，漏掉了
/// 屏幕背光、VRM 与充电链路损耗，所以整体偏小。现在每一项都可单独标定：
/// 用户拿带功率显示的充电器读真值，校准窗口回归出四个系数。
/// </summary>
public sealed class PowerPipeline : IDisposable
{
    private readonly BatterySource _battery = new();
    private readonly CpuPowerSource _cpu = new();
    private readonly BrightnessSensor _brightness = new(TimeSpan.FromSeconds(20));
    private readonly Func<AppSettings> _settingsProvider;

    private readonly Queue<double> _baselineSamples = new();
    private readonly double[] _baselineScratch = new double[64];

    private CalibrationProfile _profile = CalibrationProfile.CreateDefault();
    private double? _smoothedInput;
    private double? _smoothedCharge;
    private bool? _acStable;
    private int _acFlipCount;
    private double? _learnedBaseline;
    private bool _disposed;

    public PowerPipeline(Func<AppSettings> settingsProvider)
    {
        _settingsProvider = settingsProvider;
    }

    public BatterySource Battery => _battery;
    public CpuPowerSource Cpu => _cpu;
    public BrightnessSensor Brightness => _brightness;

    public CalibrationProfile Profile => _profile;

    /// <summary>校准结果变化后调用，下一次采样立即生效。</summary>
    public void ApplyProfile(CalibrationProfile profile)
    {
        _profile = profile;
        _smoothedInput = null; // 旧平滑值来自旧系数，必须丢弃
        _smoothedCharge = null;
    }

    public PowerSnapshot Read()
    {
        if (_disposed)
            return PowerSnapshot.Empty;

        AppSettings settings = _settingsProvider();
        BatterySample? battery = _battery.Read();
        (bool acOnline, int percent) = AcLine.Read();
        acOnline = DebounceAc(acOnline);
        double? cpuWatts = _cpu.ReadWatts();
        double? brightness = _brightness.Read();

        double? batteryWatts = battery?.Watts;
        var state = battery?.State ?? BatteryFlowState.Unknown;

        bool calibrated = _profile.Enabled;
        double kCpu = calibrated ? _profile.CpuCoef : CalibrationProfile.DefaultCpuCoef;
        double kBl = calibrated ? _profile.BrightnessCoef : CalibrationProfile.DefaultBrightnessCoef;
        double kCharge = calibrated ? _profile.ChargeCoef : CalibrationProfile.DefaultChargeCoef;

        double cpu = cpuWatts ?? 0;
        double screen = kBl * (brightness ?? 0);

        double baseline = calibrated
            ? _profile.BaselineWatts
            : _learnedBaseline ?? settings.PlatformBaselineWatts;

        double? inputWatts = null;
        string note;

        // CPU 还没预热完就先别给数字：只算「基线 + 充电」会给出一个明显偏小的值，
        // 用户正好抬头看充电器，会以为软件一直不准。
        bool cpuWarmingUp = acOnline && _cpu.IsWarmingUp;

        if (!acOnline)
        {
            _smoothedInput = null;
            _smoothedCharge = null;
            note = "电池供电";
            LearnBaseline(batteryWatts, state, cpu, screen, kCpu);
        }
        else
        {
            // 电池功率为正表示在充电，这部分要按链路损耗折算成适配器侧功率；
            // 满电浮充时驱动可能报 Idle 但仍有小电流，所以只看符号不看状态。
            double charge = batteryWatts is double b && b > 0 ? b : 0;

            // 电池在恒压末期会在 0 W 和十几瓦之间反复跳，真实适配器功率是缓变的，
            // 所以充电项单独做慢平滑；总量本身只做轻平滑。
            _smoothedCharge = _smoothedCharge is double previousCharge
                ? previousCharge + 0.18 * (charge - previousCharge)
                : charge;

            double raw = baseline + kCpu * cpu + screen + kCharge * _smoothedCharge.Value;
            raw = Math.Max(raw, 0);

            // 平滑从 0.3 提到 0.45：0.3 在 1 秒采样下要 7 秒才追上真值，
            // 用户看完数再抬头看充电器，两者会长期差半拍。
            _smoothedInput = _smoothedInput is double previous
                ? previous + 0.5 * (raw - previous)
                : raw;

            inputWatts = cpuWarmingUp ? null : Math.Round(_smoothedInput.Value, 1);
            note = cpuWarmingUp
                ? "正在读取 CPU 功耗…"
                : cpuWatts is null
                    ? "估算（CPU 计数器不可用）"
                    : calibrated ? "估算（已校准）" : "估算（未校准）";
        }

        int soc = battery?.SocPercent ?? (percent >= 0 ? percent : -1);

        return new PowerSnapshot
        {
            Timestamp = DateTimeOffset.Now,
            InputWatts = inputWatts,
            BatteryWatts = batteryWatts,
            BatteryVoltage = battery?.Voltage ?? 0,
            BatteryCurrent = battery?.Current,
            SocPercent = soc,
            RemainingWh = battery?.RemainingWh ?? 0,
            FullChargeWh = battery?.FullChargeWh ?? 0,
            DesignWh = battery?.DesignWh ?? 0,
            AcOnline = acOnline,
            State = state,
            IsCalibrating = battery?.Calibrating ?? false,
            NativeRate = battery?.NativeRate ?? false,
            CpuWatts = cpuWatts,
            PlatformBaselineWatts = baseline,
            BaselineLearned = !calibrated && _learnedBaseline is not null,
            BrightnessPercent = brightness,
            Calibrated = calibrated,
            Note = note
        };
    }

    /// <summary>
    /// 个别机型在带载充电时会瞬间把 ACLineStatus 报成 0，若直接采信会让趋势图断线、
    /// 卡片闪一下「未接电源」。连续两次一致才切换状态。
    /// </summary>
    private bool DebounceAc(bool online)
    {
        if (_acStable is null)
        {
            _acStable = online;
            return online;
        }

        if (_acStable == online)
        {
            _acFlipCount = 0;
            return online;
        }

        if (++_acFlipCount < 2)
            return _acStable.Value;

        _acStable = online;
        _acFlipCount = 0;
        return online;
    }

    /// <summary>
    /// 电池供电时整机功耗就是电池放电功率，减去 CPU 与屏幕背光后剩下的即固定件基线。
    /// 取最近 60 个样本的中位数，避免风扇启停、瞬时负载把基线带偏。
    /// </summary>
    private void LearnBaseline(double? batteryWatts, BatteryFlowState state,
        double cpuWatts, double screenWatts, double cpuCoef)
    {
        if (_profile.Enabled)
            return; // 已校准时基线以实测结果为准，不再自动学习

        if (state != BatteryFlowState.Discharging || batteryWatts is not double watts)
            return;

        double platform = Math.Abs(watts) - cpuCoef * cpuWatts - screenWatts;
        if (platform is <= 0.5 or > 40)
            return;

        _baselineSamples.Enqueue(platform);
        while (_baselineSamples.Count > 60)
            _baselineSamples.Dequeue();

        if (_baselineSamples.Count < 20)
            return;

        int n = 0;
        foreach (double value in _baselineSamples)
            _baselineScratch[n++] = value;

        Array.Sort(_baselineScratch, 0, n);
        _learnedBaseline = Math.Round(_baselineScratch[n / 2], 1);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _battery.Dispose();
        _cpu.Dispose();
    }
}
