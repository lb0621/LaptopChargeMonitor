namespace ChargeMonitor.Sources;

public sealed record CapabilityItem(string Name, bool Available, string Detail);

/// <summary>
/// 启动自检：把「本机能不能拿到某项数据」明确列出来，界面据此标注而不是编造数值。
/// </summary>
public static class CapabilityProbe
{
    public static IReadOnlyList<CapabilityItem> Run(PowerPipeline pipeline, bool nativeRate)
    {
        var items = new List<CapabilityItem>();

        bool hasBattery = pipeline.Battery.HasDevice;
        items.Add(new CapabilityItem("电池设备", hasBattery,
            hasBattery ? "已连接电池类驱动" : "未找到电池设备"));

        items.Add(new CapabilityItem("电池原生功率", nativeRate,
            nativeRate ? "驱动直接上报 Rate" : "ACPI 电池未上报 Rate，改用容量差分（±1~2 W）"));

        items.Add(new CapabilityItem("CPU 功耗", pipeline.Cpu.IsAvailable,
            pipeline.Cpu.IsAvailable ? "能耗表 RAPL 可用" : "能耗表不可用，适配器功率估算精度下降"));

        items.Add(new CapabilityItem("适配器输入功率", false,
            "无公开接口，按「电池功率 + 系统功耗」估算"));

        items.Add(new CapabilityItem("逐 USB 口功率", false,
            "机箱无电流采样，USB-C 的 PD 契约由 UCSI 独占，用户态不可读"));

        items.Add(new CapabilityItem("USB 端口与设备", true,
            "可枚举端口连接状态与设备信息"));

        return items;
    }
}
