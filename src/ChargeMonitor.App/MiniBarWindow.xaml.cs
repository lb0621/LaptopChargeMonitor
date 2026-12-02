using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ChargeMonitor.Core.Models;

namespace ChargeMonitor.App;

/// <summary>
/// 常驻在任务栏右下角上方的迷你条：无边框、不抢焦点、可拖动，四套样式可选。
/// </summary>
public partial class MiniBarWindow : Window
{
    private static readonly Brush Amber = Freeze("#EF9F27");
    private static readonly Brush Red = Freeze("#F2705A");
    private static readonly Brush Teal = Freeze("#4FD1A5");
    private static readonly Brush Gray = Freeze("#6B6B76");

    /// <summary>可选样式：键、名称、说明。设置窗口与托盘菜单共用这份定义。</summary>
    public static readonly (string Key, string Name, string Hint)[] Styles =
    {
        ("Dual", "双值", "适配器输入 + 电池功率，信息最全"),
        ("Single", "单值", "只显示一个主功率，占用宽度最小"),
        ("Triple", "三值", "输入功率 + 电池电压 + 电池电流"),
        ("Stacked", "双行", "上行输入功率，下行电池功率与电量")
    };

    private Point _dragOrigin;
    private bool _dragging;
    private bool _moved;

    /// <summary>用户手动拖过之后，就不再自动拉回默认位置。</summary>
    private bool _userMoved;

    public event Action? ActivateRequested;
    public event Action? ContextMenuRequested;

    /// <summary>当前样式键，见 <see cref="Styles"/>。名字避开 Style，防止遮蔽 FrameworkElement.Style。</summary>
    public string StyleKey { get; private set; } = "Dual";

    public MiniBarWindow()
    {
        InitializeComponent();

        Loaded += (_, _) => PositionAtTaskbarCorner();
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
    }

    private static Brush Freeze(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    public static string Normalize(string? style) =>
        Styles.Any(s => s.Key == style) ? style! : "Dual";

    public static string NameOf(string style) =>
        Styles.FirstOrDefault(s => s.Key == Normalize(style)).Name ?? "双值";

    private void OnSystemParametersChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SystemParameters.WorkArea) or null)
        {
            _userMoved = false;
            PositionAtTaskbarCorner();
        }
    }

    /// <summary>贴到工作区右下角。用户手动拖过之后以用户位置为准，只在越界时纠正。</summary>
    public void PositionAtTaskbarCorner()
    {
        if (_userMoved)
        {
            ClampToWorkArea();
            return;
        }

        Rect area = SystemParameters.WorkArea;

        // 首次定位时 ActualWidth / Height 可能还是 0，用估算尺寸兜底，避免贴到屏幕外
        double width = ActualWidth > 0 ? ActualWidth : 168;
        double height = ActualHeight > 0 ? ActualHeight : 32;

        Left = area.Right - width - 12;
        Top = area.Bottom - height - 12;
    }

    /// <summary>样式切换会改变宽度，贴边显示时必须重新校正，否则右侧会被切掉。</summary>
    private void ClampToWorkArea()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
            return;

        Rect area = SystemParameters.WorkArea;

        if (Left + ActualWidth > area.Right - 6)
            Left = area.Right - ActualWidth - 12;

        if (Top + ActualHeight > area.Bottom - 6)
            Top = area.Bottom - ActualHeight - 12;

        if (Left < area.Left)
            Left = area.Left + 12;

        if (Top < area.Top)
            Top = area.Top + 12;
    }

    public void ApplyStyle(string style, bool reposition = true)
    {
        StyleKey = Normalize(style);

        DualPanel.Visibility = StyleKey == "Dual" ? Visibility.Visible : Visibility.Collapsed;
        SinglePanel.Visibility = StyleKey == "Single" ? Visibility.Visible : Visibility.Collapsed;
        TriplePanel.Visibility = StyleKey == "Triple" ? Visibility.Visible : Visibility.Collapsed;
        StackedPanel.Visibility = StyleKey == "Stacked" ? Visibility.Visible : Visibility.Collapsed;

        if (!reposition)
            return;

        // SizeToContent 的窗口要等一次布局才有新尺寸
        UpdateLayout();
        PositionAtTaskbarCorner();
    }

    public void Update(PowerSnapshot snapshot)
    {
        bool ac = snapshot.AcOnline;

        double? battery = snapshot.BatteryMagnitude is double magnitude && magnitude >= 0.5
            ? magnitude
            : null;

        bool charging = snapshot.BatteryWatts is > 0;
        bool idle = snapshot.BatteryWatts is not null && Math.Abs(snapshot.BatteryWatts.Value) < 0.5;

        Brush batteryBrush = battery is null ? Gray : charging ? Red : Teal;
        Brush stateBrush = ac
            ? Amber
            : battery is not null ? (charging ? Red : Teal) : Gray;

        string inputText = ac
            ? (snapshot.InputWatts is double watts ? $"{watts:0}" : "—")
            : "—";

        string batteryText = battery is double value
            ? $"{value:0}"
            : snapshot.BatteryWatts is null ? "—" : "0";

        // 有适配器时主数值是输入功率，拔掉后自动切到电池输出功率
        string mainText = ac ? inputText : batteryText;

        string flow = snapshot.FlowText switch
        {
            "充电" => "充电",
            "放电" => "放电",
            "静置" => "静置",
            _ => "电池"
        };

        // A 双值
        PrimaryText.Text = mainText;
        PrimaryUnit.Visibility = mainText == "—" ? Visibility.Collapsed : Visibility.Visible;
        PrimaryLabel.Text = ac ? "输入" : "放电";
        SecondaryText.Text = batteryText;
        SecondaryUnit.Visibility = batteryText == "—" ? Visibility.Collapsed : Visibility.Visible;
        SecondaryText.Foreground = batteryBrush;
        SecondaryLabel.Text = flow;
        DualDot.Fill = stateBrush;

        // B 单值
        SingleValue.Text = mainText;
        SingleLabel.Text = ac ? "输入" : idle ? "静置" : "放电";
        SingleDot.Fill = stateBrush;

        // C 三值
        Triple1Value.Text = mainText == "—" ? "—" : mainText + "W";
        Triple2Value.Text = snapshot.BatteryVoltage > 0.5 ? snapshot.BatteryVoltage.ToString("0.0") : "—";
        Triple3Value.Text = snapshot.BatteryCurrent is double current ? Math.Abs(current).ToString("0.00") : "—";
        TripleDot.Fill = stateBrush;

        // D 双行
        StackedTitle.Text = ac ? "输入" : "放电";
        StackedPrimary.Text = $"{mainText} W";
        StackedSecondary.Text = $"{batteryText} W";
        StackedSecondary.Foreground = batteryBrush;
        StackedLabel.Text = flow;
        StackedSoc.Text = snapshot.SocPercent >= 0 ? $"{snapshot.SocPercent}%" : string.Empty;
        StackedDot.Fill = stateBrush;

        ToolTip = BuildTooltip(snapshot, ac, battery, charging);
    }

    private static string BuildTooltip(PowerSnapshot snapshot, bool ac, double? battery, bool charging)
    {
        var text = new System.Text.StringBuilder();
        text.Append("笔记本充电监控 · ").Append(ac ? "适配器供电" : battery is null ? "未接电源" : "电池供电");

        if (ac && snapshot.InputWatts is double input)
            text.Append('\n').Append("适配器输入 ").Append(input.ToString("0.0")).Append(" W（估算）");

        if (battery is double value)
            text.Append('\n').Append("电池").Append(charging ? "充电 " : "放电 ")
                .Append(value.ToString("0.0")).Append(" W");

        if (snapshot.BatteryVoltage > 0.5)
            text.Append(" · ").Append(snapshot.BatteryVoltage.ToString("0.00")).Append(" V");

        if (snapshot.BatteryCurrent is double current)
            text.Append(" · ").Append(Math.Abs(current).ToString("0.00")).Append(" A");

        if (snapshot.SocPercent >= 0)
            text.Append(" · 电量 ").Append(snapshot.SocPercent).Append('%');

        text.Append("\n左键打开主界面 · 拖动移动位置 · 右键更多");
        return text.ToString();
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragOrigin = e.GetPosition(this);
        _dragging = true;
        _moved = false;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || e.LeftButton != MouseButtonState.Pressed)
            return;

        Point current = e.GetPosition(this);
        if (Math.Abs(current.X - _dragOrigin.X) < 4 && Math.Abs(current.Y - _dragOrigin.Y) < 4)
            return;

        _moved = true;
        _dragging = false;

        try
        {
            DragMove();
        }
        catch
        {
            // 拖动被系统中断时忽略
        }

        // 手动摆放后尊重用户的位置，不再每次显示都弹回右下角
        _userMoved = true;
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool wasDrag = _moved;
        _dragging = false;
        _moved = false;

        if (!wasDrag)
            ActivateRequested?.Invoke();
    }

    private void OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        ContextMenuRequested?.Invoke();
        e.Handled = true;
    }
}
