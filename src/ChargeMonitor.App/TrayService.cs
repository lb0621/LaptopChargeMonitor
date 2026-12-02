using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using ChargeMonitor.Core.Models;
using ChargeMonitor.Core.Services;
using ChargeMonitor.Interop;

namespace ChargeMonitor.App;

/// <summary>托盘图标：图标内绘制放电/充电功率，右键出菜单。</summary>
public sealed class TrayService : IDisposable
{
    private const uint ColorCharging = 0xFFF2705A;
    private const uint ColorDischarging = 0xFF4FD1A5;
    private const uint ColorIdle = 0xFFEFB04A;
    private const uint ColorOffline = 0xFF8A8A96;

    private readonly TrayIcon _icon = new();
    private readonly ContextMenu _menu = new();
    private readonly AppSettings _settings;

    private string _lastText = string.Empty;
    private string _lastTip = string.Empty;
    private uint _lastColor;
    private DateTime _lastIconUpdate = DateTime.MinValue;
    private DateTime _lastTipUpdate = DateTime.MinValue;

    private static readonly TimeSpan IconInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TooltipInterval = TimeSpan.FromSeconds(5);

    public event Action? ShowRequested;
    public event Action? ExportRequested;
    public event Action? MiniBarToggleRequested;
    public event Action? MiniBarSettingsRequested;
    public event Action? ExitRequested;

    public TrayService(AppSettings settings)
    {
        _settings = settings;

        _icon.LeftClick += () => ShowRequested?.Invoke();
        _icon.DoubleClick += () => ShowRequested?.Invoke();
        _icon.RightClick += ShowMenu;
    }

    /// <summary>
    /// 每次弹出前重建菜单：菜单是常驻对象，勾选状态必须反映当前设置，
    /// 否则用户从迷你条设置窗口改完再右键，看到的还是旧状态。
    /// </summary>
    private void BuildMenu()
    {
        _menu.Items.Clear();

        _menu.Items.Add(CreateItem("显示主界面", () => ShowRequested?.Invoke()));

        _menu.Items.Add(new Separator { Margin = new System.Windows.Thickness(6, 3, 6, 3) });

        MenuItem miniBar = CreateItem("显示迷你条", () => MiniBarToggleRequested?.Invoke());
        miniBar.IsCheckable = true;
        miniBar.IsChecked = _settings.ShowMiniBar;
        _menu.Items.Add(miniBar);

        _menu.Items.Add(CreateItem("迷你条设置…", () => MiniBarSettingsRequested?.Invoke()));

        _menu.Items.Add(new Separator { Margin = new System.Windows.Thickness(6, 3, 6, 3) });

        _menu.Items.Add(CreateItem("导出 CSV", () => ExportRequested?.Invoke()));
        _menu.Items.Add(new Separator { Margin = new System.Windows.Thickness(6, 3, 6, 3) });
        _menu.Items.Add(CreateItem("退出", () => ExitRequested?.Invoke()));
    }

    private MenuItem CreateItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) =>
        {
            _menu.IsOpen = false;
            action();
        };
        return item;
    }

    public void ShowMenu()
    {
        BuildMenu();
        _icon.SetForeground();
        _menu.Placement = PlacementMode.MousePoint;
        _menu.IsOpen = true;
    }

    public void Update(PowerSnapshot snapshot)
    {
        string text;
        uint color;
        string stateText;

        if (!snapshot.AcOnline && snapshot.State == BatteryFlowState.Discharging)
        {
            text = snapshot.BatteryWatts is double b ? Math.Round(Math.Abs(b)).ToString("0") : string.Empty;
            color = ColorDischarging;
            stateText = "电池供电";
        }
        else if (snapshot.State == BatteryFlowState.Charging)
        {
            text = snapshot.BatteryWatts is double b ? Math.Round(Math.Abs(b)).ToString("0") : string.Empty;
            color = ColorCharging;
            stateText = "充电中";
        }
        else if (!snapshot.AcOnline)
        {
            text = string.Empty;
            color = ColorOffline;
            stateText = "未接电源";
        }
        else
        {
            text = snapshot.InputWatts is double w ? Math.Round(w).ToString("0") : string.Empty;
            color = ColorIdle;
            stateText = "适配器供电";
        }

        if (!_settings.TrayShowsNumber)
            text = string.Empty;

        string tip = BuildTooltip(snapshot, stateText);
        DateTime now = DateTime.UtcNow;

        // 图标重建要走 GDI + Shell 跨进程调用，限频到 2 秒一次足够
        if ((text != _lastText || color != _lastColor) && now - _lastIconUpdate >= IconInterval)
        {
            _icon.Show(text, color, tip);
            _lastText = text;
            _lastColor = color;
            _lastTip = tip;
            _lastIconUpdate = now;
            _lastTipUpdate = now;
        }
        else if (tip != _lastTip && now - _lastTipUpdate >= TooltipInterval)
        {
            _icon.UpdateTooltip(tip);
            _lastTip = tip;
            _lastTipUpdate = now;
        }
    }

    private string BuildTooltip(PowerSnapshot snapshot, string stateText)
    {
        var builder = new System.Text.StringBuilder();
        builder.Append("笔记本充电监控 · ").Append(stateText);

        if (snapshot.InputWatts is double input)
        {
            builder.Append('\n').Append("适配器输入 ").Append(input.ToString("0.0")).Append(" W（估算）");

            if (snapshot.CpuWatts is double cpuWatts)
            {
                double baseline = snapshot.PlatformBaselineWatts ?? _settings.PlatformBaselineWatts;

                builder.Append('\n').Append("　= CPU ")
                    .Append(cpuWatts.ToString("0.0"))
                    .Append(" + 平台 ")
                    .Append(baseline.ToString("0.0"))
                    .Append(snapshot.BaselineLearned ? "（实测）" : "（设置）")
                    .Append(" + 充电 ")
                    .Append(snapshot.BatteryWatts is > 0 ? ((double)snapshot.BatteryWatts).ToString("0.0") : "0");
            }
        }

        if (snapshot.BatteryWatts is double battery)
        {
            builder.Append('\n').Append("电池 ")
                .Append(battery >= 0 ? "充电 " : "放电 ")
                .Append(Math.Abs(battery).ToString("0.0")).Append(" W");
        }

        if (snapshot.SocPercent >= 0)
            builder.Append(" · 电量 ").Append(snapshot.SocPercent).Append('%');

        return builder.ToString();
    }

    public void Dispose()
    {
        _icon.Dispose();
    }
}
