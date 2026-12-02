using System.Globalization;
using System.Text;
using ChargeMonitor.Core.Models;

namespace ChargeMonitor.Core.Services;

/// <summary>流式写 CSV，边写边落盘，不把整段历史复制到内存。</summary>
public static class CsvExporter
{
    private static readonly string[] Header =
    {
        "时间", "适配器输入(W)", "电池功率(W)", "充放电", "电池电压(V)", "电池电流(A)",
        "电量(%)", "剩余容量(Wh)", "满充容量(Wh)", "CPU功耗(W)", "功率来源", "备注"
    };

    public static async Task<int> ExportAsync(string path, IReadOnlyList<PowerSnapshot> items,
        CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        await writer.WriteLineAsync(string.Join(",", Header)).ConfigureAwait(false);

        var culture = CultureInfo.InvariantCulture;
        foreach (PowerSnapshot item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var line = string.Join(',',
                item.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", culture),
                Format(item.InputWatts),
                Format(item.BatteryMagnitude),
                item.FlowText,
                item.BatteryVoltage > 0 ? item.BatteryVoltage.ToString("0.00", culture) : string.Empty,
                Format(item.BatteryCurrent is double a ? Math.Abs(a) : null),
                item.SocPercent >= 0 ? item.SocPercent.ToString(culture) : string.Empty,
                item.RemainingWh > 0 ? item.RemainingWh.ToString("0.0", culture) : string.Empty,
                item.FullChargeWh > 0 ? item.FullChargeWh.ToString("0.0", culture) : string.Empty,
                Format(item.CpuWatts),
                item.NativeRate ? "驱动原生" : "容量差分",
                Escape(item.Note));

            await writer.WriteLineAsync(line).ConfigureAwait(false);
        }

        await writer.FlushAsync().ConfigureAwait(false);
        return items.Count;
    }

    private static string Format(double? value) =>
        value is double v ? v.ToString("0.0", CultureInfo.InvariantCulture) : string.Empty;

    private static string Escape(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        return text.Contains(',') || text.Contains('"') || text.Contains('\n')
            ? '"' + text.Replace("\"", "\"\"") + '"'
            : text;
    }

    public static string StateText(BatteryFlowState state) => state switch
    {
        BatteryFlowState.Charging => "充电",
        BatteryFlowState.Discharging => "放电",
        BatteryFlowState.Idle => "静置",
        _ => "未知"
    };
}
