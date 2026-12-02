using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ChargeMonitor.Core.History;
using ChargeMonitor.Core.Models;
using ChargeMonitor.Core.Sampling;
using ChargeMonitor.Core.Services;
using ChargeMonitor.Interop;
using ChargeMonitor.Sources;
using Line = System.Windows.Shapes.Line;
using Polygon = System.Windows.Shapes.Polygon;
using Polyline = System.Windows.Shapes.Polyline;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace ChargeMonitor.App;

public partial class MainWindow : Window
{
    /// <summary>记录上限：1 秒间隔下约 24 小时，内存占用约 11 MB。</summary>
    private const int RecordCapacity = 86_400;

    private static readonly Brush GridBrush = Frozen(Color.FromRgb(0x2A, 0x2A, 0x33));
    private static readonly Brush GridStrongBrush = Frozen(Color.FromRgb(0x3C, 0x3C, 0x49));
    private static readonly Brush AxisBrush = Frozen(Color.FromRgb(0x6B, 0x6B, 0x76));
    private static readonly Brush AdapterBrush = Frozen(Color.FromRgb(0xEF, 0x9F, 0x27));
    private static readonly Brush ChargeBrush = Frozen(Color.FromRgb(0xE8, 0x65, 0x4F));
    private static readonly Brush DischargeBrush = Frozen(Color.FromRgb(0x5D, 0xCA, 0xA5));
    private static readonly Brush ChargeFillBrush = Frozen(Color.FromArgb(0x18, 0xE8, 0x65, 0x4F));
    private static readonly Brush DischargeFillBrush = Frozen(Color.FromArgb(0x16, 0x5D, 0xCA, 0xA5));

    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly PowerPipeline _pipeline;
    private readonly SamplingScheduler _scheduler;
    private readonly HistoryBuffer _history;
    private readonly MiniBarWindow _miniBar;
    private readonly List<PowerSnapshot> _trend = new();
    private readonly List<PowerSnapshot> _records = new();

    // 绘图元素池：固定数量复用，避免每 2 秒重建一批 UI 元素
    private readonly List<Line> _gridPool = new();
    private readonly List<TextBlock> _axisPool = new();
    private readonly List<Polyline> _linePool = new();
    private readonly List<Polygon> _fillPool = new();
    private int _gridUsed, _axisUsed, _lineUsed, _fillUsed;

    // 当前绘图区的映射参数，供 MapX / MapY 复用，避免每次绘制都捕获闭包
    private double _plotX0, _plotX1, _plotY0, _plotY1, _plotLo, _plotHi;
    private int _plotCount;
    private int _plotDivisions = 5;
    private DateTimeOffset _plotStart;
    private double _plotSpan = 60;

    private TrayService? _tray;
    private PowerEventWatcher? _powerEvents;
    private PowerSnapshot _last = PowerSnapshot.Empty;
    private CalibrationWindow? _calibrationWindow;
    private MiniBarSettingsWindow? _miniBarSettings;
    private readonly CalibrationStore _calibrationStore = new();
    private CalibrationProfile _calibration;
    private string _mode;
    private bool _reallyClose;
    private bool _showAdapterSeries;
    private bool _showBatterySeries;
    private bool _recording;
    private DateTime _recordStart;
    private DateTime _lastTrendDraw = DateTime.MinValue;
    private DateTime _lastCostUpdate = DateTime.MinValue;
    private bool _freezeMiniBar;

    public MainWindow(AppSettings settings, SettingsStore store)
    {
        _settings = settings;
        _store = store;
        _mode = settings.ViewMode;
        _showAdapterSeries = settings.TrendShowAdapter;
        _showBatterySeries = settings.TrendShowBattery;

        InitializeComponent();

        SeriesAdapter.IsChecked = _showAdapterSeries;
        SeriesBattery.IsChecked = _showBatterySeries;

        int capacity = Math.Clamp(3_600_000 / Math.Max(200, settings.RefreshIntervalMs), 600, 20000);
        _history = new HistoryBuffer(capacity);

        _pipeline = new PowerPipeline(() => _settings);
        _calibration = _calibrationStore.Load();
        _pipeline.ApplyProfile(_calibration);
        _scheduler = new SamplingScheduler(
            () => _pipeline.Read(),
            OnSample,
            TimeSpan.FromMilliseconds(settings.RefreshIntervalMs));

        _miniBar = new MiniBarWindow();
        _miniBar.ApplyStyle(settings.MiniBarStyle, reposition: false);
        _miniBar.ActivateRequested += RestoreFromTray;
        _miniBar.ContextMenuRequested += () => _tray?.ShowMenu();

        ApplyModeUi();
        UpdateRefreshLabel();
        UpdateRecordButton();
        UpdateMiniBarButton();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        StateChanged += OnStateChanged;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        WindowChrome.EnableDarkTitleBar(handle);

        _tray = new TrayService(_settings);
        _tray.ShowRequested += RestoreFromTray;
        _tray.ExportRequested += RequestExport;
        _tray.MiniBarToggleRequested += ToggleMiniBar;
        _tray.MiniBarSettingsRequested += ShowMiniBarSettings;
        _tray.ExitRequested += ExitApp;

        // 插拔电源、电量跳变时立刻补采一次：既不牺牲实时性，也不用把轮询间隔压到 1 秒
        _powerEvents = new PowerEventWatcher();
        _powerEvents.Changed += () => _scheduler.RequestSample();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _scheduler.Start();

        string[] args = Environment.GetCommandLineArgs();

        if (args.Any(a => a.Equals("--recordtest", StringComparison.OrdinalIgnoreCase)))
        {
            _ = RunRecordTestAsync();
            return;
        }

        if (args.Any(a => a.Equals("--shot", StringComparison.OrdinalIgnoreCase)))
            _ = CaptureShotsAsync();

        // 调试：直接进入托盘态，用于测量常驻占用
        if (args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase)))
            WindowState = WindowState.Minimized;
    }

    /// <summary>调试用：走一遍「记录 → 停止 → 导出」，验证这条链路。</summary>
    private async Task RunRecordTestAsync()
    {
        StartRecording();
        await Task.Delay(4200);
        StopRecording();

        string directory = Path.Combine(AppContext.BaseDirectory, "shots");
        Directory.CreateDirectory(directory);

        // 用真实导出路径命名，顺带验证按起止时间命名的规则
        string path = Path.Combine(directory, BuildExportFileName(_records));
        int count = await CsvExporter.ExportAsync(path, new List<PowerSnapshot>(_records));

        File.WriteAllText(Path.Combine(directory, "record.txt"),
            $"recorded={_records.Count}\nexported={count}\nbutton={RecordButton.Content}\n" +
            $"status={CostText.Text}\nfile={Path.GetFileName(path)}\n");

        _reallyClose = true;
        Application.Current.Shutdown();
    }

    /// <summary>调试用：自动截图主面板与迷你条，随后退出。用于验收与出图。</summary>
    private async Task CaptureShotsAsync()
    {
        bool recording = Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--shotrecord", StringComparison.OrdinalIgnoreCase));

        if (recording)
            StartRecording();

        // 截图前等多久：默认 5.2 s（够画出几个点）。要拍"满 60 秒趋势"可用 --shotdelay=70
        int waitMs = recording ? 7000 : 5200;
        foreach (string arg in Environment.GetCommandLineArgs())
        {
            const string prefix = "--shotdelay=";
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(arg[prefix.Length..], out int seconds)
                && seconds is > 0 and <= 300)
            {
                waitMs = seconds * 1000;
            }
        }

        await Task.Delay(waitMs);

        string directory = Path.Combine(AppContext.BaseDirectory, "shots");
        Directory.CreateDirectory(directory);

        SaveVisual(this, Path.Combine(directory, "main.png"));

        string[] flags = Environment.GetCommandLineArgs();

        if (flags.Any(a => a.Equals("--tooltip", StringComparison.OrdinalIgnoreCase)))
        {
            var tip = new System.Windows.Controls.ToolTip
            {
                Content = "开始记录采样数据，停止后可用「导出」保存这段记录",
                PlacementTarget = RecordButton,
                Placement = PlacementMode.Bottom
            };

            tip.IsOpen = true;
            await Task.Delay(420);
            SaveVisual(tip, Path.Combine(directory, "tooltip.png"));
            tip.IsOpen = false;
        }


        if (Environment.GetCommandLineArgs().Any(a => a.Equals("--shotcal", StringComparison.OrdinalIgnoreCase)))
        {
            OnCalibrateClick(this, new RoutedEventArgs());

            bool withLoad = Environment.GetCommandLineArgs()
                .Any(a => a.Equals("--shotload", StringComparison.OrdinalIgnoreCase));

            if (withLoad && _calibrationWindow is not null)
            {
                _calibrationWindow.DemoLoad(60);
                await Task.Delay(20000);
            }
            else
            {
                await Task.Delay(1600);
            }
            if (_calibrationWindow is not null)
            {
                _calibrationWindow.SeedDemo();
                SaveVisual(_calibrationWindow, Path.Combine(directory, "calibration.png"));
            }
        }

        if (flags.Any(a => a.Equals("--shotdc", StringComparison.OrdinalIgnoreCase)))
        {
            if (_calibrationWindow is null)
            {
                OnCalibrateClick(this, new RoutedEventArgs());
                await Task.Delay(600);
            }

            if (_calibrationWindow is not null)
            {
                _calibrationWindow.DemoMode("Battery");
                _calibrationWindow.SeedDcDemo();
                await Task.Delay(400);
                SaveVisual(_calibrationWindow, Path.Combine(directory, "calibration-battery.png"));
            }
        }

        WindowState = WindowState.Minimized;
        await Task.Delay(900);

        SaveVisual(_miniBar, Path.Combine(directory, "minibar.png"));

        if (flags.Any(a => a.Equals("--shotbar", StringComparison.OrdinalIgnoreCase)))
        {
            string original = _miniBar.StyleKey;
            _freezeMiniBar = true;

            foreach ((string key, _, _) in MiniBarWindow.Styles)
            {
                _miniBar.ApplyStyle(key);
                _miniBar.Update(SampleForShots());
                await Task.Delay(180);
                SaveVisual(_miniBar, Path.Combine(directory, $"bar-{key.ToLowerInvariant()}.png"));
            }

            _freezeMiniBar = false;
            _miniBar.ApplyStyle(original);
            _miniBar.Update(_last);
            await Task.Delay(120);
        }

        if (flags.Any(a => a.Equals("--shotbarsettings", StringComparison.OrdinalIgnoreCase)))
        {
            ShowMiniBarSettings();
            await Task.Delay(900);

            if (_miniBarSettings is not null)
            {
                var root = _miniBarSettings.Content as FrameworkElement;

                _miniBarSettings.UpdateLayout();
                root?.UpdateLayout();

                File.WriteAllText(Path.Combine(directory, "minibar-settings.txt"),
                    $"visible={_miniBarSettings.IsVisible} loaded={_miniBarSettings.IsLoaded} " +
                    $"win={_miniBarSettings.ActualWidth:0}x{_miniBarSettings.ActualHeight:0} " +
                    $"root={root?.ActualWidth:0}x{root?.ActualHeight:0} desired={root?.DesiredSize.Width:0}x{root?.DesiredSize.Height:0}\n");

                // 必须裁窗口本体而不是内容根：内容根没有背景，截出来是透明的，
                // 看图时会以为底部是白底、按钮发虚
                SaveVisual(_miniBarSettings, Path.Combine(directory, "minibar-settings.png"));
            }
        }

        // 记录实际落点，用于核对默认停靠角与是否越出工作区
        Rect work = SystemParameters.WorkArea;
        File.WriteAllText(Path.Combine(directory, "minibar.txt"),
            $"work={work.Left},{work.Top},{work.Right},{work.Bottom}\n" +
            $"bar={_miniBar.Left:0},{_miniBar.Top:0} size={_miniBar.ActualWidth:0}x{_miniBar.ActualHeight:0}\n");

        _reallyClose = true;
        Application.Current.Shutdown();
    }

    /// <summary>截图用的样例快照：插着适配器、电池在充电，能把四套样式的每一项都填满。</summary>
    private static PowerSnapshot SampleForShots() => new()
    {
        InputWatts = 34.2,
        BatteryWatts = 12.4,
        BatteryVoltage = 17.10,
        BatteryCurrent = 0.72,
        SocPercent = 78,
        RemainingWh = 48.6,
        FullChargeWh = 62.1,
        AcOnline = true,
        State = BatteryFlowState.Charging,
        NativeRate = true,
        CpuWatts = 11.8,
        PlatformBaselineWatts = 8.0,
        Calibrated = true,
        Note = "估算（已校准）"
    };

    private static void SaveVisual(FrameworkElement element, string path)
    {
        // 刚改过内容时视觉树还没重新排布，必须先跑一次布局，否则截到的是旧画面
        element.UpdateLayout();

        int width = (int)Math.Ceiling(element.ActualWidth);
        int height = (int)Math.Ceiling(element.ActualHeight);
        if (width <= 0 || height <= 0)
            return;

        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);

        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));

        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    // ---------- 采样回调 ----------

    private void OnSample(PowerSnapshot snapshot)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => Render(snapshot)));
    }

    private void Render(PowerSnapshot snapshot)
    {
        _last = snapshot;
        _history.Add(snapshot);
        AppendRecord(snapshot);

        // 主面板不可见时（最小化到托盘）跳过全部绘制，只更新迷你条与托盘
        if (IsVisible)
        {
            RenderCards(snapshot);
            UpdateTrendHint(snapshot);
            PushTrend(snapshot);
            UpdateStatus(snapshot);
        }

        // 迷你条不可见时不更新它的视觉树，省掉一次无意义的布局与重绘
        if (_miniBar.IsVisible && !_freezeMiniBar)
            _miniBar.Update(snapshot);

        _calibrationWindow?.Push(snapshot);
        _tray?.Update(snapshot);
    }

    private void AppendRecord(PowerSnapshot snapshot)
    {
        if (!_recording)
            return;

        if (_records.Count >= RecordCapacity)
        {
            StopRecording(auto: true);
            return;
        }

        _records.Add(snapshot);
    }

    // ---------- 主指标 ----------

    /// <summary>一份指标数据，按当前选中的排版投到对应的控件上。</summary>
    private readonly record struct Metric(string Label, string Value, string Unit, string Sub, Brush ValueBrush);

    private void RenderCards(PowerSnapshot s)
    {
        Metric first, second, third;

        if (_mode == "Electrical")
        {
            first = new Metric(
                "电池电压",
                s.BatteryVoltage > 0.5 ? s.BatteryVoltage.ToString("0.00") : "—",
                " V",
                s.BatteryVoltage > 0.5 ? "驱动实测值" : "无电压数据",
                BrushOf("TextBrush"));

            second = s.BatteryCurrent is double current
                ? new Metric(
                    "电池电流",
                    Math.Abs(current).ToString("0.00"),
                    " A",
                    $"P ÷ V 推算 · {s.FlowText} {(s.BatteryMagnitude ?? 0):0.0} W",
                    Math.Abs(current) < 0.01
                        ? BrushOf("TextBrush")
                        : s.BatteryWatts is >= 0 ? BrushOf("RedBrush") : BrushOf("TealBrush"))
                : new Metric(
                    "电池电流", "—", " A",
                    s.IsCalibrating ? "正在校准（需 20 秒容量窗口）" : "无电流数据",
                    BrushOf("TextBrush"));

            third = BuildSocMetric(s);
            ApplyMetrics(first, second, third);
            return;
        }

        // 功率一律显示大小，方向靠标题与颜色表达，不出现负号
        first = new Metric("适配器输入",
            s.AcOnline && s.InputWatts is double input ? input.ToString("0") : "—",
            " W",
            s.AcOnline
                ? $"估算 · {(s.Calibrated ? "已校准" : "未校准")} · 负载 " +
                  $"{(s.InputLoadPercent(_settings.AdapterRatedWatts) ?? 0):0}% ／ {_settings.AdapterRatedWatts} W"
                : s.BatteryMagnitude is double outW && outW >= 0.5
                    ? $"未接电源 · 电池供电 {outW:0} W"
                    : "未接电源",
            BrushOf("TextBrush"));

        string batteryLabel = s.FlowText switch
        {
            "充电" => "电池充电功率",
            "放电" => "电池放电功率",
            _ => "电池功率"
        };

        if (s.BatteryMagnitude is double battery)
        {
            second = new Metric(batteryLabel,
                battery < 0.5 ? "0" : battery.ToString("0"),
                " W",
                BuildBatteryDetail(s),
                battery < 0.5 ? BrushOf("TextBrush") : s.BatteryWatts is > 0 ? BrushOf("RedBrush") : BrushOf("TealBrush"));
        }
        else
        {
            second = new Metric(batteryLabel, "—", " W",
                s.IsCalibrating
                    ? "正在校准（需 20 秒容量窗口）"
                    : s.BatteryVoltage > 0.5 ? "静置，无充放电" : "未检测到电池设备",
                BrushOf("TextBrush"));
        }

        ApplyMetrics(first, second, BuildSocMetric(s));
    }

    private Metric BuildSocMetric(PowerSnapshot s)
    {
        string sub;

        if (s.FullChargeWh > 0)
        {
            string health = s.HealthPercent is double h ? $" · 健康 {h:0}%" : string.Empty;
            sub = $"{s.RemainingWh:0.0} / {s.FullChargeWh:0.0} Wh{health}";
        }
        else
        {
            sub = "无容量数据";
        }

        return new Metric("电量",
            s.SocPercent >= 0 ? s.SocPercent.ToString() : "—",
            " %",
            sub,
            BrushOf("TextBrush"));
    }

    /// <summary>把三项指标写进三张卡片。</summary>
    private void ApplyMetrics(Metric a, Metric b, Metric c)
    {
        ApplyMetric(Card1Label, Card1Value, Card1Unit, Card1Sub, a);
        ApplyMetric(Card2Label, Card2Value, Card2Unit, Card2Sub, b);
        ApplyMetric(Card3Label, Card3Value, Card3Unit, Card3Sub, c);
    }

    private static void ApplyMetric(TextBlock label, TextBlock value, TextBlock unit,
        TextBlock? sub, Metric metric)
    {
        SetText(label, metric.Label);
        SetText(value, metric.Value);
        SetText(unit, metric.Unit);

        if (sub is not null)
            SetText(sub, metric.Sub);

        if (!ReferenceEquals(value.Foreground, metric.ValueBrush))
            value.Foreground = metric.ValueBrush;
    }

    private string BuildBatteryDetail(PowerSnapshot s)
    {
        string state = s.State switch
        {
            BatteryFlowState.Charging => "充电中",
            BatteryFlowState.Discharging => "放电中",
            BatteryFlowState.Idle => "静置",
            _ => "状态未知"
        };

        if (s.BatteryWatts is double w && Math.Abs(w) < 0.5)
            state = "静置";

        if (s.BatteryVoltage <= 0.5)
            return state;

        string current = s.BatteryCurrent is double a && Math.Abs(a) >= 0.01 ? $" · {Math.Abs(a):0.00} A" : string.Empty;
        return $"{state} · {s.BatteryVoltage:0.00} V{current}";
    }

    private static void SetCard(TextBlock label, string text)
    {
        if (label.Text != text)
            label.Text = text;
    }

    /// <summary>
    /// 内容没变就不要赋值：WPF 对字符串属性按引用比较，
    /// 每次写一个新实例都会让整块区域重排重绘，白白吃掉 CPU。
    /// </summary>
    private static void SetText(TextBlock block, string text)
    {
        if (block.Text != text)
            block.Text = text;
    }

    // ---------- 趋势图 ----------

    /// <summary>趋势图的固定时间窗。X 轴永远显示最近 60 秒，不随数据多少伸缩。</summary>
    private const double TrendWindowSeconds = 60;

    private void PushTrend(PowerSnapshot snapshot)
    {
        if (_trend.Count > 0)
        {
            double gap = (snapshot.Timestamp - _trend[^1].Timestamp).TotalSeconds;

            // 睡眠 / 休眠唤醒后时间戳会直接跳过几分钟，旧样本留在列表里会把 X 轴拉到
            // 1000 s 以上，曲线也被压成一条直线。宁可清空重画，也不要画一条横跨睡眠期的假线。
            if (gap > Math.Max(10, _scheduler.Interval.TotalSeconds * 3))
                _trend.Clear();
        }

        _trend.Add(snapshot);
        TrimTrend(snapshot.Timestamp);

        // 曲线每 2 秒重绘一次即可，避免每秒触发整块画布重排
        if (DateTime.UtcNow - _lastTrendDraw < TimeSpan.FromSeconds(2))
            return;

        _lastTrendDraw = DateTime.UtcNow;
        DrawTrend();
    }

    /// <summary>
    /// 只保留最近 60 秒的样本。以前是按条数裁剪（60 s / 采样间隔，上限 240 条），
    /// 采样一旦中断（睡眠、休眠、系统卡顿），旧点会长时间赖在列表里，时间轴随之被撑大。
    /// </summary>
    private void TrimTrend(DateTimeOffset now)
    {
        DateTimeOffset cutoff = now.AddSeconds(-TrendWindowSeconds);

        int stale = 0;
        while (stale < _trend.Count && _trend[stale].Timestamp < cutoff)
            stale++;

        if (stale > 0)
            _trend.RemoveRange(0, stale);

        // 时间窗本身已经限住了点数，这里只防时钟回拨导致的无界增长
        int max = Math.Clamp(
            (int)(TrendWindowSeconds * 1000 / Math.Max(200, _scheduler.Interval.TotalMilliseconds)),
            20, 240);

        while (_trend.Count > max)
            _trend.RemoveAt(0);
    }

    private void DrawTrend()
    {
        double width = TrendCanvas.ActualWidth;
        double height = TrendCanvas.ActualHeight;
        if (width < 80 || height < 50)
            return;

        _gridUsed = _axisUsed = _lineUsed = _fillUsed = 0;

        bool voltageMode = _mode == "Electrical";
        int total = _trend.Count;

        const double padRight = 8;
        const double padTop = 6;
        const double padBottom = 14;
        double padLeft = voltageMode ? 34 : 28;

        _plotX0 = padLeft;
        _plotX1 = Math.Max(padLeft + 10, width - padRight);
        _plotY0 = padTop;
        _plotY1 = Math.Max(padTop + 10, height - padBottom);
        _plotCount = total;

        if (total > 0)
        {
            // 固定 60 s 窗口：右端锚在最新样本，左端 = 右端 − 60 s。
            // 不能用「首样本 → 末样本」当跨度，那是数据跨度，不是显示窗口。
            _plotStart = _trend[total - 1].Timestamp.AddSeconds(-TrendWindowSeconds);
            _plotSpan = TrendWindowSeconds;
        }

        bool showAdapter = !voltageMode && _showAdapterSeries;
        bool showBattery = !voltageMode && _showBatterySeries;

        var adapter = new double?[total];
        var battery = new double?[total];
        var bucket = new int[total]; // 1 = 放电/静置，2 = 充电
        var volts = new double?[total];

        double peak = 0;
        double minV = double.MaxValue, maxV = double.MinValue;
        int valid = 0;

        for (int i = 0; i < total; i++)
        {
            PowerSnapshot s = _trend[i];

            if (showAdapter && s.InputWatts is double a)
            {
                adapter[i] = a;
                peak = Math.Max(peak, a);
            }

            if (showBattery && s.BatteryMagnitude is double b)
            {
                battery[i] = b;
                bucket[i] = s.BatteryWatts is > 0 ? 2 : 1;
                peak = Math.Max(peak, b);
            }

            if (voltageMode && s.BatteryVoltage > 0.5)
            {
                volts[i] = s.BatteryVoltage;
                minV = Math.Min(minV, s.BatteryVoltage);
                maxV = Math.Max(maxV, s.BatteryVoltage);
            }

            if (adapter[i] is not null || battery[i] is not null || volts[i] is not null)
                valid++;
        }

        if (voltageMode)
        {
            if (valid < 2 || minV > maxV)
            {
                _plotLo = 15;
                _plotHi = 18;
            }
            else
            {
                _plotLo = minV - 0.25;
                _plotHi = maxV + 0.25;
                if (_plotHi - _plotLo < 0.6)
                {
                    double center = (_plotLo + _plotHi) / 2;
                    _plotLo = center - 0.3;
                    _plotHi = center + 0.3;
                }
            }
        }
        else
        {
            _plotLo = 0;

            // 直接由「目标上限」推刻度：先取 5 格左右的大致步长，再把上限抬到整数格
            double target = Math.Max(10, peak * 1.15);
            double step = NiceStep(target / 5);
            int steps = Math.Max(2, (int)Math.Ceiling(target / step - 1e-9));

            _plotHi = step * steps;
            _plotDivisions = steps;
        }

        // 适配器功率偶尔会有一两个采样点读不到（AC 状态瞬时抖动），
        // 这种短洞直接插值补上，否则曲线会莫名断一截
        if (showAdapter)
            FillShortGaps(adapter, 3);
        if (voltageMode)
            FillShortGaps(volts, 3);

        DrawGrid(voltageMode, total);

        if (valid < 2)
        {
            SetText(TrendHint, total > 1 ? "正在采集…" : "等待首个采样");
            HideUnused();
            return;
        }

        // ---- 电池曲线：按充电 / 放电分段着色 ----
        if (showBattery)
        {
            Brush fillBrush = bucket[total - 1] == 2 ? ChargeFillBrush : DischargeFillBrush;
            bool continuous = true;
            for (int i = 0; i < total; i++)
            {
                if (battery[i] is null)
                {
                    continuous = false;
                    break;
                }
            }

            if (continuous)
            {
                Polygon fill = TakeFill(fillBrush);
                fill.Points.Add(new Point(_plotX0, _plotY1));
                for (int i = 0; i < total; i++)
                    fill.Points.Add(new Point(MapX(i), ClampY(MapY(battery[i]!.Value))));
                fill.Points.Add(new Point(_plotX1, _plotY1));
            }

            int runStart = -1;
            int runBucket = 0;

            for (int i = 0; i < total; i++)
            {
                if (battery[i] is null)
                {
                    if (runStart >= 0)
                    {
                        DrawRun(runStart, i - 1, battery,
                            runBucket == 2 ? ChargeBrush : DischargeBrush, 1.7);
                        runStart = -1;
                    }
                    continue;
                }

                int current = bucket[i];
                if (runStart < 0)
                {
                    runStart = i;
                    runBucket = current;
                }
                else if (current != runBucket)
                {
                    // 交界点两边都画一次，视觉上不断线
                    DrawRun(runStart, i, battery, runBucket == 2 ? ChargeBrush : DischargeBrush, 1.7);
                    runStart = i;
                    runBucket = current;
                }
            }

            if (runStart >= 0)
                DrawRun(runStart, total - 1, battery,
                    runBucket == 2 ? ChargeBrush : DischargeBrush, 1.7);
        }

        if (showAdapter)
        {
            int runStart = -1;
            for (int i = 0; i < total; i++)
            {
                if (adapter[i] is null)
                {
                    if (runStart >= 0)
                    {
                        DrawRun(runStart, i - 1, adapter, AdapterBrush, 1.7);
                        runStart = -1;
                    }
                    continue;
                }

                if (runStart < 0)
                    runStart = i;
            }

            if (runStart >= 0)
                DrawRun(runStart, total - 1, adapter, AdapterBrush, 1.7);
        }

        if (voltageMode)
        {
            int runStart = -1;
            for (int i = 0; i < total; i++)
            {
                if (volts[i] is null)
                {
                    if (runStart >= 0)
                    {
                        DrawRun(runStart, i - 1, volts, DischargeBrush, 1.7);
                        runStart = -1;
                    }
                    continue;
                }

                if (runStart < 0)
                    runStart = i;
            }

            if (runStart >= 0)
                DrawRun(runStart, total - 1, volts, DischargeBrush, 1.7);
        }

        HideUnused();
    }

    /// <summary>提示文字跟采样同步更新，避免卡片数字与曲线说明相差一个重绘周期。</summary>
    private void UpdateTrendHint(PowerSnapshot s)
    {
        if (_mode == "Electrical")
        {
            SetText(TrendHint, s.BatteryVoltage > 0.5 ? $"当前 {s.BatteryVoltage:0.00} V" : "无电压数据");
            return;
        }

        string adapter = s.InputWatts is double a ? $"输入 {a:0} W（估算）" : "输入 —";
        string battery = s.BatteryMagnitude is double b ? $"{s.FlowText} {b:0} W" : "电池 —";

        SetText(TrendHint, (_showAdapterSeries, _showBatterySeries) switch
        {
            (true, true) => $"{adapter} · {battery}",
            (true, false) => adapter,
            (false, true) => battery,
            _ => "请选择至少一条曲线"
        });
    }

    private void DrawGrid(bool voltageMode, int total)
    {
        int divisions = voltageMode
            ? Math.Clamp((int)Math.Round((_plotHi - _plotLo) / 0.1), 3, 6)
            : Math.Max(2, _plotDivisions);

        for (int k = 0; k <= divisions; k++)
        {
            double value = _plotLo + (_plotHi - _plotLo) * k / divisions;
            double y = Math.Round(MapY(value)) + 0.5;
            AddGridLine(_plotX0, y, _plotX1, y, k is 0 || k == divisions ? GridStrongBrush : GridBrush);
            AddAxisLabel(0, y - 6, _plotX0 - 4,
                voltageMode ? value.ToString("0.00")
                : Math.Abs(value) < 10 ? value.ToString("0.#") : value.ToString("0"),
                TextAlignment.Right);
        }

        // 纵向分隔：三等分，左右边界不重复画
        for (int k = 1; k <= 2; k++)
        {
            double x = Math.Round(_plotX0 + (_plotX1 - _plotX0) * k / 3.0) + 0.5;
            AddGridLine(x, _plotY0, x, _plotY1, GridBrush);
        }

        double span = _plotSpan;

        AddAxisLabel(_plotX0, _plotY1 + 2, 42, $"-{span:0}s", TextAlignment.Left);
        AddAxisLabel((_plotX0 + _plotX1) / 2 - 21, _plotY1 + 2, 42, $"-{span / 2:0}s", TextAlignment.Center);
        AddAxisLabel(_plotX1 - 42, _plotY1 + 2, 42, "现在", TextAlignment.Right);
    }

    /// <summary>把长度不超过 maxGap 的空洞用线性插值补上，尾部空洞沿用最后一个值。</summary>
    private static void FillShortGaps(double?[] values, int maxGap)
    {
        int index = 0;
        while (index < values.Length)
        {
            if (values[index] is not null)
            {
                index++;
                continue;
            }

            int end = index;
            while (end < values.Length && values[end] is null)
                end++;

            int gap = end - index;
            bool hasLeft = index > 0 && values[index - 1] is double;
            bool hasRight = end < values.Length && values[end] is double;

            if (gap <= maxGap && hasLeft && hasRight)
            {
                double left = values[index - 1]!.Value;
                double right = values[end]!.Value;
                for (int k = 0; k < gap; k++)
                    values[index + k] = left + (right - left) * (k + 1) / (gap + 1);
            }
            else if (gap <= maxGap && hasLeft && !hasRight)
            {
                double left = values[index - 1]!.Value;
                for (int k = 0; k < gap; k++)
                    values[index + k] = left;
            }

            index = end;
        }
    }

    private double MapX(int index)
    {
        if (_plotCount <= 1)
            return _plotX0;

        index = Math.Clamp(index, 0, _plotCount - 1);
        double ratio = (_trend[index].Timestamp - _plotStart).TotalSeconds / _plotSpan;
        return _plotX0 + (_plotX1 - _plotX0) * Math.Clamp(ratio, 0, 1);
    }

    private double MapY(double value) => _plotY1 - (value - _plotLo) / (_plotHi - _plotLo) * (_plotY1 - _plotY0);

    private double ClampY(double y) => Math.Clamp(y, _plotY0, _plotY1);

    private void DrawRun(int start, int end, double?[] values, Brush stroke, double thickness)
    {
        if (end - start < 1)
            return;

        Polyline line = TakeLine(stroke, thickness);
        for (int i = start; i <= end; i++)
        {
            if (values[i] is not double v)
                continue;
            line.Points.Add(new Point(MapX(i), ClampY(MapY(v))));
        }

        if (line.Points.Count < 2)
        {
            line.Visibility = Visibility.Collapsed;
            _lineUsed--;
        }
    }

    private void AddGridLine(double x1, double y1, double x2, double y2, Brush stroke)
    {
        if (_gridUsed >= _gridPool.Count)
        {
            var line = new Line
            {
                StrokeThickness = 1,
                IsHitTestVisible = false,
                SnapsToDevicePixels = true
            };
            _gridPool.Add(line);
            TrendCanvas.Children.Add(line);
        }

        Line item = _gridPool[_gridUsed++];
        item.Stroke = stroke;
        item.X1 = x1;
        item.Y1 = y1;
        item.X2 = x2;
        item.Y2 = y2;
        item.Visibility = Visibility.Visible;
    }

    private void AddAxisLabel(double left, double top, double width, string text, TextAlignment alignment)
    {
        if (_axisUsed >= _axisPool.Count)
        {
            var label = new TextBlock
            {
                FontSize = 9.5,
                Foreground = AxisBrush,
                IsHitTestVisible = false
            };
            _axisPool.Add(label);
            TrendCanvas.Children.Add(label);
        }

        TextBlock item = _axisPool[_axisUsed++];
        item.Text = text;
        item.Width = width;
        item.TextAlignment = alignment;
        Canvas.SetLeft(item, left);
        Canvas.SetTop(item, top);
        item.Visibility = Visibility.Visible;
    }

    private Polyline TakeLine(Brush stroke, double thickness)
    {
        if (_lineUsed >= _linePool.Count)
        {
            var line = new Polyline
            {
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            };
            _linePool.Add(line);
            TrendCanvas.Children.Add(line);
        }

        Polyline item = _linePool[_lineUsed++];
        item.Stroke = stroke;
        item.StrokeThickness = thickness;
        item.Points = new PointCollection();
        item.Visibility = Visibility.Visible;
        return item;
    }

    private Polygon TakeFill(Brush fill)
    {
        if (_fillUsed >= _fillPool.Count)
        {
            var polygon = new Polygon { IsHitTestVisible = false };
            _fillPool.Add(polygon);
            TrendCanvas.Children.Add(polygon);
        }

        Polygon item = _fillPool[_fillUsed++];
        item.Fill = fill;
        item.Points = new PointCollection();
        item.Visibility = Visibility.Visible;
        return item;
    }

    private void HideUnused()
    {
        for (int i = _gridUsed; i < _gridPool.Count; i++)
            _gridPool[i].Visibility = Visibility.Collapsed;
        for (int i = _axisUsed; i < _axisPool.Count; i++)
            _axisPool[i].Visibility = Visibility.Collapsed;
        for (int i = _lineUsed; i < _linePool.Count; i++)
            _linePool[i].Visibility = Visibility.Collapsed;
        for (int i = _fillUsed; i < _fillPool.Count; i++)
            _fillPool[i].Visibility = Visibility.Collapsed;
    }

    /// <summary>把上限取成 1 / 2 / 2.5 / 5 ×10ⁿ，刻度值才好看。</summary>
    private static double NiceCeil(double value)
    {
        if (value <= 1)
            return 1;

        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
        double normalized = value / magnitude;

        double nice = normalized <= 1 ? 1
            : normalized <= 2 ? 2
            : normalized <= 2.5 ? 2.5
            : normalized <= 5 ? 5
            : 10;

        return nice * magnitude;
    }

    private static double NiceStep(double raw)
    {
        if (raw <= 1)
            return 1;

        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double normalized = raw / magnitude;

        double nice = normalized <= 1 ? 1
            : normalized <= 2 ? 2
            : normalized <= 2.5 ? 2.5
            : normalized <= 5 ? 5
            : 10;

        return nice * magnitude;
    }

    private void OnTrendSizeChanged(object sender, SizeChangedEventArgs e)
    {
        DrawTrend();
    }

    // ---------- 状态栏 ----------

    private void UpdateStatus(PowerSnapshot s)
    {
        string source = s.NativeRate
            ? "驱动原生"
            : s.IsCalibrating ? "容量差分（校准中）" : "容量差分";

        string hint = s.AcOnline && !s.Calibrated ? " · 点「校准」用充电器读数标定" : string.Empty;
        SetText(StatusText, $"电池功率：{source} · 适配器输入：{s.Note}{hint}");
        SetText(SubTitleText, s.AcOnline ? "已连接适配器" : "电池供电");

        if (_recording)
        {
            TimeSpan span = DateTime.Now - _recordStart;
            SetText(CostText, $"● 记录中 {span:hh\\:mm\\:ss} · {_records.Count} 条");
            _lastCostUpdate = DateTime.UtcNow;
        }
        else if (DateTime.UtcNow - _lastCostUpdate >= TimeSpan.FromSeconds(5))
        {
            _lastCostUpdate = DateTime.UtcNow;
            SetText(CostText, _records.Count > 0
                ? $"已记录 {_records.Count} 条 · 采样 {_scheduler.LastSampleCost.TotalMilliseconds:0.00} ms"
                : $"采样 {_scheduler.LastSampleCost.TotalMilliseconds:0.00} ms · 间隔 {_scheduler.Interval.TotalSeconds:0.#} s");
        }
    }

    // ---------- 交互 ----------

    private void OnModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton button && button.Tag is string mode)
        {
            _mode = mode;
            _settings.ViewMode = mode;
            _store.Save(_settings);
        }

        ApplyModeUi();
        RenderCards(_last);
        DrawTrend();
        UpdateTrendHint(_last);
    }

    private void ApplyModeUi()
    {
        PowerModeButton.IsChecked = _mode == "Power";
        ElectricalModeButton.IsChecked = _mode == "Electrical";

        bool power = _mode == "Power";
        TrendTitle.Text = power ? "功率趋势" : "电压趋势";
        SeriesPanel.Visibility = power ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSeriesClick(object sender, RoutedEventArgs e)
    {
        bool adapter = SeriesAdapter.IsChecked == true;
        bool battery = SeriesBattery.IsChecked == true;

        // 至少保留一条曲线：点掉的若是最后一条，就把另一条打开
        if (!adapter && !battery)
        {
            if (ReferenceEquals(sender, SeriesAdapter))
                SeriesBattery.IsChecked = true;
            else
                SeriesAdapter.IsChecked = true;

            adapter = SeriesAdapter.IsChecked == true;
            battery = SeriesBattery.IsChecked == true;
        }

        _showAdapterSeries = adapter;
        _showBatterySeries = battery;
        _settings.TrendShowAdapter = adapter;
        _settings.TrendShowBattery = battery;
        _store.Save(_settings);

        DrawTrend();
        UpdateTrendHint(_last);
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = RefreshButton,
            Placement = PlacementMode.Bottom
        };

        foreach (int milliseconds in AppSettings.AllowedIntervals)
        {
            int value = milliseconds;
            var item = new MenuItem
            {
                Header = IntervalLabel(value),
                IsCheckable = true,
                IsChecked = _settings.RefreshIntervalMs == value
            };
            item.Click += (_, _) =>
            {
                menu.IsOpen = false;
                ApplyInterval(value);
            };
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    private void ApplyInterval(int milliseconds)
    {
        _settings.RefreshIntervalMs = milliseconds;
        _store.Save(_settings);
        _scheduler.SetInterval(TimeSpan.FromMilliseconds(milliseconds));
        UpdateRefreshLabel();
    }

    private void UpdateRefreshLabel()
    {
        RefreshButton.Content = $"刷新 {IntervalLabel(_settings.RefreshIntervalMs)}";
        RefreshButton.ToolTip =
            $"当前每 {IntervalLabel(_settings.RefreshIntervalMs)}采样一次；点击切换间隔（0.5 / 1 / 2 / 5 / 10 秒）";
    }

    private static string IntervalLabel(int milliseconds) =>
        milliseconds < 1000 ? $"{milliseconds / 1000.0:0.#} 秒" : $"{milliseconds / 1000} 秒";

    // ---------- 校准 ----------

    private void OnCalibrateClick(object sender, RoutedEventArgs e)
    {
        if (_calibrationWindow is not null)
        {
            _calibrationWindow.Activate();
            return;
        }

        // 校准需要看到实时亮度，把 20 秒的缓存临时放开到 3 秒
        _pipeline.Brightness.MinInterval = TimeSpan.FromSeconds(3);

        var window = new CalibrationWindow(_calibrationStore, _calibration, OnCalibrationApplied)
        {
            Owner = this
        };

        window.Closed += (_, _) =>
        {
            _calibrationWindow = null;
            _pipeline.Brightness.MinInterval = TimeSpan.FromSeconds(20);
        };

        _calibrationWindow = window;
        window.Push(_last);
        window.Show();
    }

    private void OnCalibrationApplied(CalibrationProfile profile)
    {
        _calibration = profile;
        _pipeline.ApplyProfile(profile);

        if (IsVisible)
        {
            RenderCards(_last);
            UpdateStatus(_last);
        }

        _miniBar.Update(_last);
        _tray?.Update(_last);
    }

    // ---------- 记录与导出 ----------

    private void OnRecordClick(object sender, RoutedEventArgs e)
    {
        if (_recording)
            StopRecording();
        else
            StartRecording();
    }

    private void StartRecording()
    {
        _records.Clear();
        _recordStart = DateTime.Now;
        _recording = true;
        UpdateRecordButton();
        SetText(CostText, "● 记录中 00:00:00 · 0 条");
    }

    private void StopRecording(bool auto = false)
    {
        if (!_recording)
            return;

        _recording = false;
        UpdateRecordButton();

        TimeSpan span = DateTime.Now - _recordStart;
        _lastCostUpdate = DateTime.UtcNow;
        SetText(CostText, auto
            ? $"记录已达上限，自动停止 · {_records.Count} 条"
            : $"已停止 · {_records.Count} 条 / {span:hh\\:mm\\:ss}");
    }

    private void UpdateRecordButton()
    {
        RecordButton.Content = _recording ? "停止" : "记录";
        RecordButton.Foreground = _recording ? BrushOf("RedBrush") : BrushOf("SubTextBrush");
        RecordButton.ToolTip = _recording
            ? "停止记录，之后点「导出」保存这段时间的数据"
            : "开始记录采样数据，停止后可用「导出」保存这段记录";
    }

    private void RequestExport()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => _ = ExportAsync()));
    }

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        await ExportAsync();
    }

    private async Task ExportAsync()
    {
        List<PowerSnapshot> items;

        if (_records.Count > 0)
        {
            items = new List<PowerSnapshot>(_records);
        }
        else
        {
            MessageBoxResult answer = MessageBox.Show(this,
                "还没有记录数据。\n\n「记录」用来划定导出范围：点一下开始记录，再点一下停止，导出的就是这段时间的采样。\n\n要改为导出最近 60 秒的缓冲数据吗？",
                "导出", MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (answer != MessageBoxResult.Yes)
                return;

            items = _history.ToList();
        }

        if (items.Count == 0)
        {
            MessageBox.Show(this, "还没有采到数据，稍等几秒再导出。", "笔记本充电监控",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV 文件 (*.csv)|*.csv",
            DefaultExt = ".csv",
            FileName = BuildExportFileName(items),
            Title = "导出充放电数据"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            int count = await CsvExporter.ExportAsync(dialog.FileName, items);
            MessageBox.Show(this, $"已导出 {count} 条记录：\n{dialog.FileName}", "导出完成",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出失败：" + ex.Message, "笔记本充电监控",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// 用记录区间的起止时间做文件名，形如
    /// 「充放电记录_20261202-112500_20261202-113005.csv」，按名字排序就是时间顺序。
    /// 同一天的名字太长，所以起止都带完整日期，跨夜也不会混。
    /// </summary>
    private static string BuildExportFileName(IReadOnlyList<PowerSnapshot> items)
    {
        if (items.Count == 0)
            return $"充放电记录_{DateTime.Now:yyyyMMdd-HHmmss}.csv";

        DateTime start = items[0].Timestamp.LocalDateTime;
        DateTime end = items[^1].Timestamp.LocalDateTime;

        if (end < start)
            (start, end) = (end, start);

        return $"充放电记录_{start:yyyyMMdd-HHmmss}_{end:yyyyMMdd-HHmmss}.csv";
    }

    // ---------- 迷你条 ----------

    private void OnMiniBarClick(object sender, RoutedEventArgs e) => ShowMiniBarSettings();

    private void ShowMiniBarSettings()
    {
        if (_miniBarSettings is not null)
        {
            _miniBarSettings.Activate();
            return;
        }

        var window = new MiniBarSettingsWindow(_settings, _store, OnMiniBarChanged)
        {
            Owner = IsVisible ? this : null
        };

        window.Closed += (_, _) => _miniBarSettings = null;
        _miniBarSettings = window;
        window.Show();
    }

    private void ToggleMiniBar()
    {
        _settings.ShowMiniBar = !_settings.ShowMiniBar;
        _store.Save(_settings);

        UpdateMiniBarVisibility();
        _miniBarSettings?.Refresh();
    }

    private void OnMiniBarChanged()
    {
        _miniBar.ApplyStyle(_settings.MiniBarStyle);
        _miniBar.Update(_last);
        UpdateMiniBarVisibility();
        UpdateMiniBarButton();
    }

    /// <summary>迷你条只在主窗口不可见时出现；关掉开关就彻底不显示。</summary>
    private void UpdateMiniBarVisibility()
    {
        if (_settings.ShowMiniBar && !IsVisible)
        {
            _miniBar.Update(_last);
            _miniBar.Show();
            _miniBar.PositionAtTaskbarCorner();
        }
        else
        {
            _miniBar.Hide();
        }

        UpdateMiniBarButton();
    }

    private void UpdateMiniBarButton()
    {
        string state = _settings.ShowMiniBar ? MiniBarWindow.NameOf(_settings.MiniBarStyle) : "已关闭";
        MiniBarButton.Content = $"迷你条 · {state}";
    }

    // ---------- 最小化 / 托盘 ----------

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized)
            return;

        Hide();
        UpdateMiniBarVisibility();
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();

        Topmost = true;
        Topmost = false;

        UpdateMiniBarVisibility();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_reallyClose)
            return;

        e.Cancel = true;
        Hide();
        UpdateMiniBarVisibility();
    }

    private void ExitApp()
    {
        _reallyClose = true;
        _miniBar.Close();
        Close();
        Application.Current.Shutdown();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _scheduler.Dispose();
        _pipeline.Dispose();
        _powerEvents?.Dispose();
        _powerEvents = null;
        _tray?.Dispose();
        _tray = null;
    }

    private Brush BrushOf(string key) => (Brush)FindResource(key);
}
