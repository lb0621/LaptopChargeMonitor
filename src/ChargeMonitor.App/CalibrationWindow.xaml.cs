using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using ChargeMonitor.Core.Models;
using ChargeMonitor.Core.Services;
using ChargeMonitor.Interop;
using ChargeMonitor.Sources;

namespace ChargeMonitor.App;

/// <summary>
/// 校准向导，两种模式：
/// 1) 充电器标定——把充电器屏幕上的输出功率填进来做真值，多点回归出估算系数；
/// 2) 电池自校准——拔掉适配器，软件自己跑两档负载，用电池放电功率（驱动原生值，
///    误差 &lt;1 W）解出直流模型，再按 USB-C 折算效率换算到适配器侧，全程不需要充电器。
/// </summary>
public partial class CalibrationWindow : Window
{
    private readonly CalibrationStore _store;
    private readonly CalibrationProfile _profile;
    private readonly Action<CalibrationProfile> _onApplied;

    private readonly List<CalibrationSample> _samples = new();
    private readonly Queue<PowerSnapshot> _recent = new();
    private readonly CpuLoadGenerator _load = new();

    // 稳定判定：最近若干个样本的 CPU 与充电功率跨度都要足够小
    private readonly Queue<(double Cpu, double Charge)> _stability = new();
    private DateTime? _settledSince;
    private bool _canCapture;

    // ---- 电池自校准 ----
    private const int AutoSettleSeconds = 8;   // 换档后先丢掉这么多秒，等频率稳定
    private const int AutoCollectSeconds = 14; // 每档实际采样时长
    private const int AutoMidLevel = 55;

    private string _mode = "Charger";
    private bool _autoRunning;
    private int _autoPhase;
    private DateTime _autoPhaseStart;
    private readonly List<(int Level, double Cpu, double Watts)> _dcPoints = new();
    private DcFit? _lastDcFit;

    private PowerSnapshot _last = PowerSnapshot.Empty;

    public CalibrationWindow(CalibrationStore store, CalibrationProfile profile,
        Action<CalibrationProfile> onApplied)
    {
        InitializeComponent();

        _store = store;
        _profile = profile.Clone();
        _onApplied = onApplied;

        _samples.AddRange(_profile.Samples);
        if (_samples.Count > 20)
            _samples.RemoveRange(0, _samples.Count - 20);

        RebuildRows();
        UpdateResult();
        ApplyLoadLevel(0);
        ApplyModeUi();

        SourceInitialized += (_, _) => WindowChrome.EnableDarkTitleBar(new WindowInteropHelper(this).Handle);
        Closed += (_, _) =>
        {
            _autoRunning = false;
            _load.Stop();
        };
    }

    /// <summary>主窗口每秒把最新快照推进来，用于实时显示与采集。</summary>
    public void Push(PowerSnapshot snapshot)
    {
        _last = snapshot;

        if (_recent.Count >= 3)
            _recent.Dequeue();
        _recent.Enqueue(snapshot);

        SetText(LiveCpu, snapshot.CpuWatts is double cpu ? $"{cpu:0.0} W" : "不可用");

        SetText(LiveBrightness, snapshot.BrightnessPercent is double bl ? $"{bl:0}%" : "不可读");

        if (snapshot.BatteryWatts is double battery)
        {
            SetText(LiveBattery, $"{Math.Abs(battery):0.0} W {snapshot.FlowText}");
            LiveBattery.Foreground = battery > 0.5
                ? (Brush)FindResource("RedBrush")
                : battery < -0.5 ? (Brush)FindResource("TealBrush")
                : (Brush)FindResource("TextBrush");
        }
        else
        {
            SetText(LiveBattery, "—");
            LiveBattery.Foreground = (Brush)FindResource("TextBrush");
        }

        // 电池供电时算不出「适配器输入」，第四张卡改成显示直流模型的预测值，
        // 正好可以和电池实测对照
        if (_mode == "Battery")
        {
            double? predicted = null;

            if (snapshot.CpuWatts is double cpuNow)
            {
                if (_lastDcFit is DcFit fit)
                    predicted = fit.BaselineWatts + fit.CpuCoef * cpuNow;
                else if (_profile.HasDcModel)
                    predicted = _profile.DcBaselineWatts + _profile.DcCpuCoef * cpuNow;
            }

            SetText(LiveEstimate, predicted is double value ? $"{value:0.0} W" : "—");
        }
        else
        {
            SetText(LiveEstimate, snapshot.InputWatts is double input ? $"{input:0.0} W" : "—");
        }

        // 电池模式走自己的采集节奏，不需要「等读数稳定」那套充电器判定
        if (_mode == "Battery")
        {
            PumpAuto(snapshot);
            return;
        }

        UpdateStability(snapshot);
    }

    // ---------- 模式切换 ----------

    private void OnModeClick(object sender, RoutedEventArgs e) =>
        SetMode(sender == ModeBattery ? "Battery" : "Charger");

    private void SetMode(string mode)
    {
        if (_autoRunning)
            StopAuto("已停止自校准", "MutedBrush");

        _mode = mode == "Battery" ? "Battery" : "Charger";
        ApplyModeUi();
        UpdateResult();
    }

    private void ApplyModeUi()
    {
        bool battery = _mode == "Battery";

        ModeCharger.IsChecked = !battery;
        ModeBattery.IsChecked = battery;

        ChargerSteps.Visibility = battery ? Visibility.Collapsed : Visibility.Visible;
        BatterySteps.Visibility = battery ? Visibility.Visible : Visibility.Collapsed;

        LoadCard.Visibility = battery ? Visibility.Collapsed : Visibility.Visible;
        AutoCard.Visibility = battery ? Visibility.Visible : Visibility.Collapsed;
        CaptureRow.Visibility = battery ? Visibility.Collapsed : Visibility.Visible;

        SampleCaption.Text = battery ? "直流实测点" : "采集样本";
        SampleRows.Visibility = battery ? Visibility.Collapsed : Visibility.Visible;
        BatteryPoints.Visibility = battery ? Visibility.Visible : Visibility.Collapsed;

        EstimateCaption.Text = battery ? "直流模型" : "当前估算";

        SubtitleText.Text = battery
            ? "拔掉适配器，用电池放电的准确读数标定直流模型，不需要充电器"
            : "用带功率显示的充电器读数，标定这台机器的估算系数";

        RebuildBatteryRows();
        UpdateSampleHint();
    }

    // ---------- 电池自校准 ----------

    private async void OnAutoCalibrateClick(object sender, RoutedEventArgs e)
    {
        if (_autoRunning)
            return;

        if (_last.AcOnline)
        {
            MessageBox.Show(this,
                "现在还插着适配器。\n\n电池自校准靠的是「电池放电功率」这个准确读数，" +
                "必须拔掉适配器、只靠电池供电才能做。",
                "电池自校准", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _dcPoints.Clear();
        _lastDcFit = null;
        _autoPhase = 0;
        _autoRunning = true;
        _autoPhaseStart = DateTime.UtcNow;

        AutoStartButton.IsEnabled = false;
        AutoCancelButton.Visibility = Visibility.Visible;

        ApplyLoadLevel(0);
        SetAutoStatus("静置 · 正在稳定…", "MutedBrush");
        RebuildBatteryRows();

        // 实际推进由 Push（每秒一次）驱动，这里只负责在结束后收尾
        while (_autoRunning)
            await Task.Delay(200);
    }

    private void OnAutoCancelClick(object sender, RoutedEventArgs e) =>
        StopAuto("已取消，未写入任何结果", "MutedBrush");

    private void StopAuto(string message, string brushKey)
    {
        _autoRunning = false;
        _load.Stop();
        ApplyLoadLevel(0);

        AutoStartButton.IsEnabled = true;
        AutoCancelButton.Visibility = Visibility.Collapsed;
        SetAutoStatus(message, brushKey);
    }

    /// <summary>由每秒一次的 Push 驱动：稳定 → 采集 → 换档 → 求解。</summary>
    private void PumpAuto(PowerSnapshot snapshot)
    {
        if (!_autoRunning)
            return;

        if (snapshot.AcOnline)
        {
            StopAuto("检测到适配器接入，已中止（电池模式必须在电池供电下进行）", "RedBrush");
            return;
        }

        if (snapshot.State != BatteryFlowState.Discharging || snapshot.CpuWatts is null)
        {
            SetAutoStatus("等待电池进入放电状态…", "MutedBrush");
            return;
        }

        // 驱动偶尔会在报 Discharging 的同时给出 0 W（状态字段滞后），
        // 这种点混进回归会把基线拉低，直接跳过
        if (snapshot.BatteryWatts is not double rawWatts || rawWatts > -2)
        {
            SetAutoStatus("等待电池放电读数…", "MutedBrush");
            return;
        }

        double elapsed = (DateTime.UtcNow - _autoPhaseStart).TotalSeconds;

        if (elapsed < AutoSettleSeconds)
        {
            SetAutoStatus($"{PhaseName()} · 稳定中 {elapsed:0}/{AutoSettleSeconds} 秒", "MutedBrush");
            return;
        }

        double cpu = Median(_recent, s => s.CpuWatts ?? 0);
        double watts = Median(_recent, s => s.BatteryWatts is double w && w < 0 ? -w : 0);
        _dcPoints.Add((_autoPhase, cpu, watts));

        double collected = elapsed - AutoSettleSeconds + 1;

        if (collected < AutoCollectSeconds)
        {
            SetAutoStatus($"{PhaseName()} · 采集 {collected:0}/{AutoCollectSeconds} 秒 · " +
                          $"CPU {cpu:0.0} W / 放电 {watts:0.0} W", "AmberBrush");
            return;
        }

        if (_autoPhase == 0)
        {
            _autoPhase = 1;
            _autoPhaseStart = DateTime.UtcNow;
            ApplyLoadLevel(AutoMidLevel);
            SetAutoStatus($"{PhaseName()} · 稳定中 0/{AutoSettleSeconds} 秒", "MutedBrush");
            return;
        }

        FinishAuto();
    }

    private string PhaseName() => _autoPhase == 0 ? "静置档" : $"{AutoMidLevel}% 档";

    private void SetAutoStatus(string text, string brushKey)
    {
        if (AutoStatusText.Text != text)
            AutoStatusText.Text = text;

        AutoStatusText.Foreground = BrushOf(brushKey);
    }

    private void FinishAuto()
    {
        _autoRunning = false;
        _load.Stop();
        ApplyLoadLevel(0);

        AutoStartButton.IsEnabled = true;
        AutoCancelButton.Visibility = Visibility.Collapsed;

        List<(int Level, double Cpu, double Watts)> idle = _dcPoints.Where(p => p.Level == 0).ToList();
        List<(int Level, double Cpu, double Watts)> mid = _dcPoints.Where(p => p.Level == 1).ToList();

        if (idle.Count < 5 || mid.Count < 5)
        {
            SetAutoStatus($"采到的点太少（静置 {idle.Count} 个、中载 {mid.Count} 个），已放弃", "RedBrush");
            return;
        }

        double cpuIdle = idle.Average(p => p.Cpu);
        double cpuMid = mid.Average(p => p.Cpu);

        if (cpuMid - cpuIdle < 4)
        {
            SetAutoStatus($"两档 CPU 只差 {cpuMid - cpuIdle:0.0} W，负载没抬起来，已放弃", "RedBrush");
            MessageBox.Show(this,
                $"中载档的 CPU 功耗只比静置高 {cpuMid - cpuIdle:0.0} W。\n\n" +
                "两点离得太近时斜率会被噪声吃掉，解出来的系数没有意义。" +
                "多半是有别的程序吃满了 CPU，或者机器被电源策略限频。\n\n" +
                "关掉浏览器、聊天工具后再试一次。",
                "电池自校准", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        DcFit fit = CalibrationSolver.FitDc(
            _dcPoints.Select(p => (p.Cpu, p.Watts)).ToList());

        _lastDcFit = fit;

        _profile.DcBaselineWatts = fit.BaselineWatts;
        _profile.DcCpuCoef = fit.CpuCoef;
        _profile.DcSampleCount = fit.SampleCount;
        _profile.DcRmsErrorWatts = fit.RmsErrorWatts;
        _profile.DcUpdatedAt = DateTimeOffset.Now;

        if (_profile.ConversionEfficiency <= 0)
            _profile.ConversionEfficiency = CalibrationProfile.DefaultConversionEfficiency;

        _profile.ApplyDcModel();

        _store.Save(_profile);
        _onApplied(_profile.Clone());

        SetAutoStatus($"完成：直流基线 {fit.BaselineWatts:0.0} W · CPU ×{fit.CpuCoef:0.00} " +
                      $"· 误差 ±{fit.RmsErrorWatts:0.0} W", "TealBrush");

        RebuildBatteryRows();
        UpdateResult();

        MessageBox.Show(this,
            "电池自校准完成，已经应用。\n\n" +
            $"直流模型（电池放电实测）：\n" +
            $"  基线 {fit.BaselineWatts:0.0} W · CPU 系数 ×{fit.CpuCoef:0.00}\n" +
            $"  CPU 跨度 {fit.CpuMin:0.0} → {fit.CpuMax:0.0} W，{fit.SampleCount} 个点，误差 ±{fit.RmsErrorWatts:0.0} W\n\n" +
            $"换算到 USB-C 输入（折算效率 {_profile.ConversionEfficiency:0.00}）：\n" +
            $"  适配器基线 {_profile.BaselineWatts:0.0} W · CPU 系数 ×{_profile.CpuCoef:0.00} · " +
            $"充电系数 ×{_profile.ChargeCoef:0.00}\n\n" +
            "想再准一点：插上适配器，切到「充电器标定」，随便采 1 个点再点「求解」——" +
            "这一次不会动基线和 CPU 系数，只用充电器读数把 USB-C 折算效率校准掉。",
            "电池自校准", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void RebuildBatteryRows()
    {
        BatteryPoints.Children.Clear();

        List<(int Level, double Cpu, double Watts)> idle = _dcPoints.Where(p => p.Level == 0).ToList();
        List<(int Level, double Cpu, double Watts)> mid = _dcPoints.Where(p => p.Level == 1).ToList();

        SetText(SampleCountText, $"{_dcPoints.Count} 个");
        UpdateSampleHint();

        if (_dcPoints.Count == 0)
            return;

        BatteryPoints.Children.Add(BuildBatteryHeader());
        AddBatteryRow("静置", idle);
        AddBatteryRow($"{AutoMidLevel}%", mid);

        if (_lastDcFit is DcFit fit)
        {
            var summary = new TextBlock
            {
                Text = $"拟合：基线 {fit.BaselineWatts:0.0} W · CPU ×{fit.CpuCoef:0.00} · " +
                       $"误差 ±{fit.RmsErrorWatts:0.0} W",
                FontSize = 11,
                Margin = new Thickness(0, 6, 0, 0),
                Foreground = BrushOf("TealBrush")
            };
            BatteryPoints.Children.Add(summary);
        }
    }

    private Grid BuildBatteryHeader()
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        foreach (double width in new double[] { 54, 64, 84, 84, 60 })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });

        AddCell(grid, 0, "档位", BrushOf("MutedBrush"));
        AddCell(grid, 1, "采样", BrushOf("MutedBrush"));
        AddCell(grid, 2, "CPU 功耗", BrushOf("MutedBrush"));
        AddCell(grid, 3, "实测放电", BrushOf("MutedBrush"));
        AddCell(grid, 4, "偏差", BrushOf("MutedBrush"));
        return grid;
    }

    private void AddBatteryRow(string name, List<(int Level, double Cpu, double Watts)> points)
    {
        if (points.Count == 0)
            return;

        double cpu = points.Average(p => p.Cpu);
        double watts = points.Average(p => p.Watts);

        double predicted = _lastDcFit is DcFit fit
            ? fit.BaselineWatts + fit.CpuCoef * cpu
            : double.NaN;

        var grid = new Grid { Margin = new Thickness(0, 0, 0, 3) };
        foreach (double width in new double[] { 54, 64, 84, 84, 60 })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });

        AddCell(grid, 0, name, BrushOf("MutedBrush"));
        AddCell(grid, 1, $"{points.Count} 点", BrushOf("MutedBrush"));
        AddCell(grid, 2, $"{cpu:0.0} W", BrushOf("SubTextBrush"));
        AddCell(grid, 3, $"{watts:0.0} W", BrushOf("TextBrush"));

        if (double.IsNaN(predicted))
        {
            AddCell(grid, 4, "—", BrushOf("MutedBrush"));
        }
        else
        {
            double diff = predicted - watts;
            AddCell(grid, 4, $"{diff:+0.0;-0.0;0.0} W",
                Math.Abs(diff) <= 2 ? BrushOf("TealBrush") : BrushOf("RedBrush"));
        }

        BatteryPoints.Children.Add(grid);
    }

    // ---------- 稳定负载 ----------

    private void OnLoadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton button || button.Tag is not string tag ||
            !int.TryParse(tag, out int level))
            return;

        ApplyLoadLevel(level);
    }

    private void ApplyLoadLevel(int level)
    {
        LoadIdle.IsChecked = level == 0;
        LoadLight.IsChecked = level == 30;
        LoadMid.IsChecked = level == 60;
        LoadHigh.IsChecked = level == 85;

        _load.SetLevel(level);

        // 换档位等于换了被测量，之前的稳定性作废
        _stability.Clear();
        _settledSince = null;
        _canCapture = false;
        SetStable(level == 0 ? "静置 · 等读数稳定…" : $"加到 {level}% · 等读数稳定…", "MutedBrush");
    }

    /// <summary>
    /// 判定「现在这个点采下来的数字值不值得信」。
    ///
    /// 不能用「极差小于 1W」这种标准：本机 CPU 到睿频墙后会在 23~46W 之间来回跳，
    /// 永远等不到。改成看趋势——最近 8 个样本里，后半段的均值与前半段相差不超过
    /// 1.5W 就算收敛。另外加一个 25 秒兜底，防止某台机器一直在小范围漂移。
    /// </summary>
    private void UpdateStability(PowerSnapshot snapshot)
    {
        double cpu = snapshot.CpuWatts ?? 0;
        double charge = snapshot.BatteryWatts is double w && w > 0 ? w : 0;

        _stability.Enqueue((cpu, charge));
        while (_stability.Count > 8)
            _stability.Dequeue();

        if (!snapshot.AcOnline || snapshot.CpuWatts is null || _stability.Count < 6)
        {
            _settledSince = null;
            _canCapture = false;
            SetStable(snapshot.CpuWatts is null ? "读取 CPU 功耗中…" : "等读数稳定…", "MutedBrush");
            return;
        }

        double[] cpus = _stability.Select(v => v.Cpu).ToArray();
        double[] charges = _stability.Select(v => v.Charge).ToArray();

        int half = cpus.Length / 2;
        double older = cpus.Take(half).Average();
        double newer = cpus.Skip(cpus.Length - half).Average();
        double drift = Math.Abs(newer - older);

        // 这台机器后台常驻 ChatGPT/Chrome/杀毒，空载就有 20~37W，绝对阈值会被噪声淹没，
        // 所以按相对比例判定：偏低时放宽到 2W 兜底。
        double chargeSpread = charges.Max() - charges.Min();
        bool settled = drift <= Math.Max(2.0, newer * 0.10) && chargeSpread <= 2.5;

        if (settled)
            _settledSince ??= DateTime.UtcNow;
        else
            _settledSince = null;

        double seconds = _settledSince is DateTime since ? (DateTime.UtcNow - since).TotalSeconds : 0;
        bool timedOut = _load.Level > 0 && _load.LevelElapsed >= TimeSpan.FromSeconds(18);

        if (settled && (seconds >= 3 || _load.Level == 0))
        {
            _canCapture = true;
            SetStable($"已稳定 {seconds:0} 秒 · 可以采集", "TealBrush");
        }
        else if (timedOut)
        {
            _canCapture = true;
            SetStable($"已到该档位稳态 · 可以采集", "TealBrush");
        }
        else if (settled)
        {
            _canCapture = false;
            SetStable($"趋于稳定 {seconds:0} 秒…", "AmberBrush");
        }
        else
        {
            _canCapture = false;
            SetStable("负载还在变化…（再等十几秒会自动放行）", "MutedBrush");
        }
    }

    private void SetStable(string text, string brushKey)
    {
        if (StableText.Text != text)
            StableText.Text = text;

        StableText.Foreground = BrushOf(brushKey);
    }

    /// <summary>调试用：切到某个模式，仅用于截图核对。</summary>
    public void DemoMode(string mode) => SetMode(mode);

    /// <summary>调试用：伪造两组直流实测点，仅用于核对电池模式的表格与结论排版。</summary>
    public void SeedDcDemo()
    {
        _dcPoints.Clear();

        var random = new Random(7);
        for (int i = 0; i < 14; i++)
            _dcPoints.Add((0, 8.6 + random.NextDouble() * 0.9, 17.3 + random.NextDouble() * 1.1));

        for (int i = 0; i < 14; i++)
            _dcPoints.Add((1, 36.4 + random.NextDouble() * 1.6, 46.6 + random.NextDouble() * 1.8));

        _lastDcFit = CalibrationSolver.FitDc(_dcPoints.Select(p => (p.Cpu, p.Watts)).ToList());
        RebuildBatteryRows();
    }

    /// <summary>调试用：直接切到某个负载档位，仅用于截图核对。</summary>
    public void DemoLoad(int level) => ApplyLoadLevel(level);

    /// <summary>调试用：伪造三个样本，仅用于截图核对表格布局，不会保存。</summary>
    public void SeedDemo()
    {
        double brightness = _last.BrightnessPercent ?? 0;

        for (int i = 0; i < 3; i++)
        {
            double cpu = 9 + i * 7;
            double charge = i == 2 ? 0 : 13.5;
            double truth = 8 + 1.06 * cpu + 0.045 * brightness + 1.09 * charge + (i - 1) * 1.4;

            _samples.Add(new CalibrationSample
            {
                TrueWatts = Math.Round(truth, 1),
                CpuWatts = cpu,
                BrightnessPercent = brightness,
                ChargeWatts = charge,
                LoadLevel = i * 30,
                Timestamp = DateTimeOffset.Now.AddMinutes(-3 + i)
            });
        }

        RebuildRows();
    }

    private void OnCaptureClick(object sender, RoutedEventArgs e)
    {
        if (!_last.AcOnline)
        {
            MessageBox.Show(this, "现在没有接适配器。\n\n校准要用充电器的读数做真值，请先插上充电器。",
                "功率校准", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string text = TrueWattsBox.Text.Trim().TrimEnd('W', 'w', ' ');
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double trueWatts) ||
            trueWatts is <= 0 or > 300)
        {
            MessageBox.Show(this, "请填写充电器显示的功率，例如 45.3。", "功率校准",
                MessageBoxButton.OK, MessageBoxImage.Information);
            TrueWattsBox.Focus();
            TrueWattsBox.SelectAll();
            return;
        }

        if (_recent.Count == 0)
        {
            MessageBox.Show(this, "还没采到数据，等一秒再试。", "功率校准",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!_canCapture)
        {
            MessageBoxResult answer = MessageBox.Show(this,
                "这会儿读数还在变化，采到的点误差会偏大。\n\n" +
                "建议等右侧显示「已稳定」再采。仍要现在采集吗？",
                "功率校准", MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (answer != MessageBoxResult.Yes)
                return;
        }

        if (_last.BatteryWatts is double discharging && discharging < -1.5)
        {
            MessageBox.Show(this,
                "电池在放电（" + Math.Abs(discharging).ToString("0.0") + " W）。\n\n" +
                "说明当前负载已经超出适配器的供给能力，适配器是满功率输出、不再随负载变化，" +
                "这一档采不到有效点。请降一档再采。",
                "功率校准", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 取最近几次的中位数，避免正好赶上 CPU 瞬时尖峰
        double cpu = Median(_recent, s => s.CpuWatts ?? 0);
        double brightness = Median(_recent, s => s.BrightnessPercent ?? 0);
        double charge = Median(_recent, s => s.BatteryWatts is double w && w > 0 ? w : 0);

        _samples.Add(new CalibrationSample
        {
            TrueWatts = Math.Round(trueWatts, 1),
            CpuWatts = Math.Round(cpu, 1),
            BrightnessPercent = Math.Round(brightness, 0),
            ChargeWatts = Math.Round(charge, 1),
            LoadLevel = _load.Level,
            Timestamp = DateTimeOffset.Now
        });

        TrueWattsBox.Clear();
        TrueWattsBox.Focus();

        RebuildRows();
        UpdateResult();
    }

    private void OnTrueWattsKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            OnCaptureClick(sender, e);
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        if (_mode == "Battery")
        {
            if (_dcPoints.Count == 0)
                return;

            _dcPoints.Clear();
            _lastDcFit = null;
            RebuildBatteryRows();
            SetAutoStatus("准备好后点「开始自校准」", "MutedBrush");
            return;
        }

        if (_samples.Count == 0)
            return;

        _samples.Clear();
        RebuildRows();
        UpdateResult();
        SetText(ResultText, "样本已清空。已保存的校准结果仍然生效，直到你重新求解或恢复默认。");
    }

    /// <summary>空样本区的提示随模式变化。</summary>
    private void UpdateSampleHint()
    {
        if (_mode == "Battery")
        {
            SetText(EmptyHint, "还没有数据。点上方「开始自校准」，软件会自动跑静置与中载两档。");
            EmptyHint.Visibility = _dcPoints.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        SetText(EmptyHint, "还没有样本。建议采 2~3 个不同负载下的点。");
        EmptyHint.Visibility = _samples.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (_samples.Count == 0)
        {
            MessageBox.Show(this, "至少采集 1 个样本才能求解。建议采 2~3 个不同负载下的点。",
                "功率校准", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 已经有电池直流模型时，1 个充电器读数足够解出「USB-C 折算效率」，
        // 不用再去动基线和 CPU 系数——那两个值电池侧已经给得很准了。
        if (_profile.HasDcModel && _samples.Count == 1)
        {
            ApplyEfficiencyFromSample(_samples[0]);
            return;
        }

        CalibrationFit fit = CalibrationSolver.Solve(_samples);

        _profile.Enabled = true;
        _profile.BaselineWatts = fit.BaselineWatts;
        _profile.CpuCoef = fit.CpuCoef;
        _profile.BrightnessCoef = fit.BrightnessCoef;
        _profile.ChargeCoef = fit.ChargeCoef;
        _profile.SampleCount = fit.SampleCount;
        _profile.RmsErrorWatts = fit.RmsErrorWatts;
        _profile.UpdatedAt = DateTimeOffset.Now;
        _profile.Samples = new List<CalibrationSample>(_samples);

        _store.Save(_profile);
        _onApplied(_profile.Clone());

        UpdateResult();

        string quality = _samples.Count switch
        {
            1 => "只有 1 个点，只能把偏差整体平移，建议再采 1~2 个点。",
            2 => "2 个点已经能分开基线与 CPU 系数，再加一个充电中的点会更稳。",
            _ => "拟合完成。若某个点误差明显偏大，多半是采集时负载还在变化。"
        };

        MessageBox.Show(this,
            $"已应用校准。\n\n基线 {fit.BaselineWatts:0.0} W\n" +
            $"CPU 系数 ×{fit.CpuCoef:0.00}\n" +
            $"亮度系数 {fit.BrightnessCoef:0.000} W/%\n" +
            $"充电系数 ×{fit.ChargeCoef:0.00}\n\n" +
            $"样本 {fit.SampleCount} 个，拟合误差 ±{fit.RmsErrorWatts:0.0} W\n\n{quality}",
            "校准完成", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// 用单个充电器读数核定 USB-C 折算效率。
    /// 充电器显示的是 USB-C 输出功率，系统侧要的是直流负载，中间差一个 η：
    ///   η = (直流负载 + 充电功率／充电链路效率) ÷ 充电器读数
    /// </summary>
    private void ApplyEfficiencyFromSample(CalibrationSample sample)
    {
        double dcLoad = _profile.DcBaselineWatts + _profile.DcCpuCoef * sample.CpuWatts;
        double charge = Math.Max(0, sample.ChargeWatts) / CalibrationProfile.ChargePathEfficiency;
        double eta = (dcLoad + charge) / sample.TrueWatts;

        if (eta is < 0.60 or > 1.05)
        {
            MessageBox.Show(this,
                $"按这个读数算出来的折算效率是 {eta:P0}，明显不合常理（正常在 85%~95%）。\n\n" +
                "多半是采集时负载还在变化，或者充电器在给别的设备供电。换个档位再采一次。",
                "充电器标定", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _profile.ConversionEfficiency = Math.Round(eta, 3);
        _profile.ApplyDcModel();

        _store.Save(_profile);
        _onApplied(_profile.Clone());
        UpdateResult();

        MessageBox.Show(this,
            $"折算效率已更新为 {_profile.ConversionEfficiency:P1}，估算参数同步刷新：\n\n" +
            $"基线 {_profile.BaselineWatts:0.0} W · CPU ×{_profile.CpuCoef:0.00} · " +
            $"充电 ×{_profile.ChargeCoef:0.00}\n\n" +
            "直流模型来自电池实测，这一读数只用来补上 USB-C 那一段损耗。",
            "充电器标定", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        MessageBoxResult answer = MessageBox.Show(this,
            "恢复默认系数会丢弃当前校准结果，估算误差会回到 20%~30%。\n\n确定吗？",
            "功率校准", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
            return;

        CalibrationProfile fresh = CalibrationProfile.CreateDefault();
        _store.Save(fresh);
        _onApplied(fresh);

        _samples.Clear();
        RebuildRows();
        UpdateResult();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    // ---------- 界面刷新 ----------

    private void RebuildRows()
    {
        SampleRows.Children.Clear();
        SetText(SampleCountText, $"{_samples.Count} 个");
        UpdateSampleHint();

        (double baseline, double cpuCoef, double blCoef, double chgCoef) = CurrentParameters();

        for (int i = 0; i < _samples.Count; i++)
        {
            CalibrationSample sample = _samples[i];
            double predicted = CalibrationSolver.Predict(baseline, cpuCoef, blCoef, chgCoef,
                sample.CpuWatts, sample.BrightnessPercent, sample.ChargeWatts);

            double diff = predicted - sample.TrueWatts;

            var grid = new Grid { Margin = new Thickness(0, 0, 0, 3) };
            double[] widths = { 24, 44, 64, 54, 44, 50, 66, 56 };
            foreach (double width in widths)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });

            AddCell(grid, 0, $"#{i + 1}", BrushOf("MutedBrush"));
            AddCell(grid, 1, sample.LoadLevel == 0 ? "静置" : $"{sample.LoadLevel}%", BrushOf("SubTextBrush"));
            AddCell(grid, 2, $"{sample.TrueWatts:0.0} W", BrushOf("TextBrush"));
            AddCell(grid, 3, $"{sample.CpuWatts:0.0} W", BrushOf("SubTextBrush"));
            AddCell(grid, 4, $"{sample.BrightnessPercent:0}%", BrushOf("SubTextBrush"));
            AddCell(grid, 5, $"{sample.ChargeWatts:0.0} W", BrushOf("SubTextBrush"));
            AddCell(grid, 6, $"→ {predicted:0.0} W", BrushOf("AmberBrush"));
            AddCell(grid, 7, $"{diff:+0.0;-0.0;0.0} W",
                Math.Abs(diff) <= 3 ? BrushOf("TealBrush") : BrushOf("RedBrush"));

            SampleRows.Children.Add(grid);
        }
    }

    private static void AddCell(Grid grid, int column, string text, Brush brush)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            Foreground = brush,
            VerticalAlignment = VerticalAlignment.Center
        };

        Grid.SetColumn(block, column);
        grid.Children.Add(block);
    }

    private void UpdateResult()
    {
        if (!_profile.Enabled)
        {
            SetText(ResultText, $"未校准：按默认系数估算（基线 {CalibrationProfile.DefaultBaseline:0} W、" +
                                $"CPU ×{CalibrationProfile.DefaultCpuCoef:0.00}、" +
                                $"亮度 {CalibrationProfile.DefaultBrightnessCoef:0.000} W/%、" +
                                $"充电 ×{CalibrationProfile.DefaultChargeCoef:0.00}）。" +
                                (_profile.HasDcModel ? "\n已有电池直流模型，但尚未换算到适配器侧。" : string.Empty));
            return;
        }

        string source = _profile.HasDcModel ? "电池自校准" : "充电器标定";

        string brightnessNote = _last.BrightnessPercent is null && !_profile.HasDcModel
            ? "\n本机亮度不可读，屏幕功耗已并入基线；换亮度后会有几瓦偏差，建议在常用亮度下标定。"
            : string.Empty;

        string dcNote = _profile.HasDcModel
            ? $"\n直流模型：基线 {_profile.DcBaselineWatts:0.0} W · CPU ×{_profile.DcCpuCoef:0.00} " +
              $"（{_profile.DcSampleCount} 点，误差 ±{_profile.DcRmsErrorWatts:0.0} W）" +
              $" · USB-C 折算 {_profile.ConversionEfficiency:0.00}"
            : string.Empty;

        SetText(ResultText,
            $"已校准（{source}，{_profile.UpdatedAt:MM-dd HH:mm}，{_profile.SampleCount} 个样本）：" +
            $"基线 {_profile.BaselineWatts:0.0} W · CPU ×{_profile.CpuCoef:0.00} · " +
            $"亮度 {_profile.BrightnessCoef:0.000} W/% · 充电 ×{_profile.ChargeCoef:0.00} · " +
            $"拟合误差 ±{_profile.RmsErrorWatts:0.0} W{dcNote}{brightnessNote}");
    }

    private (double Baseline, double CpuCoef, double BlCoef, double ChgCoef) CurrentParameters() =>
        _profile.Enabled
            ? (_profile.BaselineWatts, _profile.CpuCoef, _profile.BrightnessCoef, _profile.ChargeCoef)
            : (CalibrationProfile.DefaultBaseline, CalibrationProfile.DefaultCpuCoef,
               CalibrationProfile.DefaultBrightnessCoef, CalibrationProfile.DefaultChargeCoef);

    private static double Median(Queue<PowerSnapshot> source, Func<PowerSnapshot, double> select)
    {
        double[] values = source.Select(select).OrderBy(v => v).ToArray();
        if (values.Length == 0)
            return 0;

        return values.Length % 2 == 1
            ? values[values.Length / 2]
            : (values[values.Length / 2 - 1] + values[values.Length / 2]) / 2;
    }

    private static void SetText(TextBlock block, string text)
    {
        if (block.Text != text)
            block.Text = text;
    }

    private Brush BrushOf(string key) => (Brush)FindResource(key);
}
