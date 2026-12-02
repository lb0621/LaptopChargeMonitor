namespace ChargeMonitor.Core.Models;

public enum BatteryFlowState
{
    Unknown = 0,
    Idle = 1,
    Charging = 2,
    Discharging = 3
}

/// <summary>一次采样得到的完整快照，界面、历史缓冲与导出共用同一份数据。</summary>
public sealed class PowerSnapshot
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;

    /// <summary>适配器输入功率（瓦），估算值；无适配器时为 null。</summary>
    public double? InputWatts { get; init; }

    /// <summary>电池功率（瓦），正数为充电、负数为放电。</summary>
    public double? BatteryWatts { get; init; }

    public double BatteryVoltage { get; init; }
    public double? BatteryCurrent { get; init; }

    public int SocPercent { get; init; } = -1;
    public double RemainingWh { get; init; }
    public double FullChargeWh { get; init; }
    public double DesignWh { get; init; }

    public bool AcOnline { get; init; }
    public BatteryFlowState State { get; init; }

    /// <summary>电池功率来自容量差分，前 30 秒窗口未填满时为 true。</summary>
    public bool IsCalibrating { get; init; }

    /// <summary>电池功率是否来自驱动原生 Rate（否则为差分推算）。</summary>
    public bool NativeRate { get; init; }

    public double? CpuWatts { get; init; }

    /// <summary>估算适配器输入时使用的平台基线功耗（屏幕/内存/硬盘/风扇等）。</summary>
    public double? PlatformBaselineWatts { get; init; }

    /// <summary>该基线是否来自电池放电实测反推，而非设置里的默认值。</summary>
    public bool BaselineLearned { get; init; }

    /// <summary>内屏亮度百分比（0-100）。部分机型不支持 DDC/CI，此时为 null。</summary>
    public double? BrightnessPercent { get; init; }

    /// <summary>适配器输入功率是否已用充电器实测值校准过。</summary>
    public bool Calibrated { get; init; }

    public string Note { get; init; } = string.Empty;

    public double? HealthPercent =>
        DesignWh > 0 && FullChargeWh > 0 ? FullChargeWh / DesignWh * 100.0 : null;

    public double? InputLoadPercent(double ratedWatts) =>
        ratedWatts > 0 && InputWatts is double w ? Math.Clamp(w / ratedWatts * 100.0, 0, 999) : null;

    public static PowerSnapshot Empty { get; } = new();

    /// <summary>
    /// 电池功率的绝对值。界面一律按「功率大小 + 充电/放电方向」展示，
    /// 不出现负号，避免把输出功率误读成负值。
    /// </summary>
    public double? BatteryMagnitude => BatteryWatts is double w ? Math.Abs(w) : null;

    public double? AbsBatteryWatts => BatteryMagnitude;

    public bool BatteryIdle => BatteryWatts is double w && Math.Abs(w) < 0.5;

    /// <summary>充放电方向的中文描述，供卡片、迷你条与导出共用。</summary>
    public string FlowText => BatteryWatts is double w
        ? Math.Abs(w) < 0.5
            ? "静置"
            : w > 0 ? "充电" : "放电"
        : "未知";
}
