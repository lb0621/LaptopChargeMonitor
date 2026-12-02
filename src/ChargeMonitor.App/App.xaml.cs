using System.IO;
using System.Threading;
using System.Windows;
using ChargeMonitor.Core.Services;

namespace ChargeMonitor.App;

public partial class App : Application
{
    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => a.Equals("--makeicon", StringComparison.OrdinalIgnoreCase)))
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "shots");
            Directory.CreateDirectory(dir);

            AppIconArt.SaveIco(Path.Combine(dir, "app.ico"), new[] { 16, 20, 24, 32, 48, 64, 128, 256 });
            foreach (int size in new[] { 16, 32, 64, 256 })
                AppIconArt.SavePng(Path.Combine(dir, $"app-{size}.png"), size);

            Shutdown();
            return;
        }

        if (e.Args.Any(a => a.Equals("--diag", StringComparison.OrdinalIgnoreCase)))
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "shots");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "diag.txt"), ChargeMonitor.Interop.BatteryDevice.Diagnose());
            Shutdown();
            return;
        }

        if (e.Args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            // 放到线程池执行：OnStartup 阶段 UI 线程尚未开始泵消息，
            // 直接阻塞等待异步 IO 会因同步上下文而死锁。
            Task.Run(RunSelfTest).GetAwaiter().GetResult();
            Shutdown();
            return;
        }

        if (e.Args.Any(a => a.Equals("--usbdiag", StringComparison.OrdinalIgnoreCase)))
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "shots");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "usb.txt"), ChargeMonitor.Interop.UsbTopology.Diagnose());
            Shutdown();
            return;
        }

        if (e.Args.Any(a => a.Equals("--loadtest", StringComparison.OrdinalIgnoreCase)))
        {
            Task.Run(RunLoadTest).GetAwaiter().GetResult();
            Shutdown();
            return;
        }

        if (e.Args.Any(a => a.Equals("--dctest", StringComparison.OrdinalIgnoreCase)))
        {
            RunDcTest();
            Shutdown();
            return;
        }

        if (e.Args.Any(a => a.Equals("--caltest", StringComparison.OrdinalIgnoreCase)))
        {
            RunCalTest();
            Shutdown();
            return;
        }

        if (e.Args.Any(a => a.Equals("--probe", StringComparison.OrdinalIgnoreCase)))
        {
            RunProbe();
            Shutdown();
            return;
        }

        if (e.Args.Any(a => a.Equals("--iconshot", StringComparison.OrdinalIgnoreCase)))
        {
            RunIconShot();
            Shutdown();
            return;
        }

        _singleInstance = new Mutex(true, "ChargeMonitor.SingleInstance.v1", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("笔记本充电监控已在运行，请在任务栏查找托盘图标。", "笔记本充电监控",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        var store = new SettingsStore();
        AppSettings settings = store.Load();

        // 本机存在多个显示适配器（含虚拟显示器），WPF 硬件渲染会额外占用上百 MB，
        // 而界面本身只有静态文本与一条折线，强制软件渲染反而更省资源。
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        var window = new MainWindow(settings, store);
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    /// <summary>数据链路自检：连续采样 + 导出 CSV，用于验收电池/适配器/CPU 三条取数通道。</summary>
    private static void RunSelfTest()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "shots");
        Directory.CreateDirectory(dir);
        var report = new System.Text.StringBuilder();

        try
        {
            AppSettings settings = new AppSettings { RefreshIntervalMs = 500 };
            using var pipeline = new Sources.PowerPipeline(() => settings);

            var samples = new List<Core.Models.PowerSnapshot>();
            for (int i = 0; i < 14; i++)
            {
                samples.Add(pipeline.Read());
                Thread.Sleep(500);
            }
            report.AppendLine($"step: sampled {samples.Count}");

            string csv = Path.Combine(dir, "selftest.csv");
            int rows = CsvExporter.ExportAsync(csv, samples).GetAwaiter().GetResult();
            report.AppendLine($"step: csvRows={rows} file={csv}");

            report.AppendLine("time\tinput\tbattery\tvolt\tsoc\tnative\tcpu\tstate\tnote");
            foreach (Core.Models.PowerSnapshot s in samples)
            {
                report.Append("row\t")
                    .Append(s.Timestamp.ToString("HH:mm:ss.fff")).Append('\t')
                    .Append(s.InputWatts?.ToString("0.0") ?? "-").Append('\t')
                    .Append(s.BatteryWatts?.ToString("0.00") ?? "-").Append('\t')
                    .Append(s.BatteryVoltage.ToString("0.000")).Append('\t')
                    .Append(s.SocPercent).Append('\t')
                    .Append(s.NativeRate).Append('\t')
                    .Append(s.CpuWatts?.ToString("0.0") ?? "-").Append('\t')
                    .Append(s.State).Append('\t')
                    .Append(s.Note)
                    .AppendLine();
            }
        }
        catch (Exception ex)
        {
            report.AppendLine("EXCEPTION: " + ex);
        }

        File.WriteAllText(Path.Combine(dir, "selftest.txt"), report.ToString());
    }

    /// <summary>
    /// 负载发生器验证：静置 6 秒 → 60% 负载 24 秒 → 停止，逐秒记录 CPU 与估算功率，
    /// 用来确认负载能把读数推上台阶、以及稳定需要多长时间。
    /// </summary>
    private static void RunLoadTest()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "shots");
        Directory.CreateDirectory(dir);
        var report = new System.Text.StringBuilder();

        try
        {
            AppSettings settings = new() { RefreshIntervalMs = 1000 };
            using var pipeline = new Sources.PowerPipeline(() => settings);
            using var load = new Sources.CpuLoadGenerator();

            report.AppendLine($"cores={Environment.ProcessorCount} threads={load.ThreadCount}");

            for (int i = 0; i < 6; i++)
            {
                Core.Models.PowerSnapshot s = pipeline.Read();
                report.AppendLine($"idle  {i:00}  cpu={s.CpuWatts:0.0}  input={s.InputWatts:0.0}  batt={s.BatteryWatts:0.0}");
                Thread.Sleep(1000);
            }

            load.SetLevel(60);

            for (int i = 0; i < 26; i++)
            {
                Core.Models.PowerSnapshot s = pipeline.Read();
                report.AppendLine($"load  {i:00}  cpu={s.CpuWatts:0.0}  input={s.InputWatts:0.0}  batt={s.BatteryWatts:0.0}");
                Thread.Sleep(1000);
            }

            load.Stop();

            for (int i = 0; i < 4; i++)
            {
                Core.Models.PowerSnapshot s = pipeline.Read();
                report.AppendLine($"after {i:00}  cpu={s.CpuWatts:0.0}  input={s.InputWatts:0.0}  batt={s.BatteryWatts:0.0}");
                Thread.Sleep(1000);
            }
        }
        catch (Exception ex)
        {
            report.AppendLine("EXCEPTION: " + ex);
        }

        File.WriteAllText(Path.Combine(dir, "loadtest.txt"), report.ToString());
    }

    /// <summary>
    /// 校准算法回归测试：用已知系数造样本，看求解器能否还原，并检查残差。
    /// </summary>
    private static void RunCalTest()
    {
        const double baseline = 12.0, cpuCoef = 1.10, blCoef = 0.05, chgCoef = 1.08;

        (double Cpu, double Bl, double Chg)[] cases =
        {
            (10, 50, 0),
            (30, 100, 0),
            (15, 30, 20),
            (5, 100, 0),
            (22, 70, 8)
        };

        var rows = new List<ChargeMonitor.Core.Services.CalibrationPoint>();
        foreach ((double cpu, double bl, double chg) in cases)
        {
            double truth = baseline + cpuCoef * cpu + blCoef * bl + chgCoef * chg;
            rows.Add(new ChargeMonitor.Core.Services.CalibrationPoint(Math.Round(truth, 1), cpu, bl, chg));
        }

        ChargeMonitor.Core.Services.CalibrationFit fit =
            ChargeMonitor.Core.Services.CalibrationSolver.Solve(rows);

        string dir = Path.Combine(AppContext.BaseDirectory, "shots");
        Directory.CreateDirectory(dir);

        var report = new System.Text.StringBuilder();
        report.AppendLine($"truth : base={baseline:0.00} cpu={cpuCoef:0.000} bl={blCoef:0.0000} chg={chgCoef:0.000}");
        report.AppendLine($"solved: base={fit.BaselineWatts:0.00} cpu={fit.CpuCoef:0.000} bl={fit.BrightnessCoef:0.0000} chg={fit.ChargeCoef:0.000}");
        report.AppendLine($"samples={fit.SampleCount} rms={fit.RmsErrorWatts:0.00}");

        foreach (ChargeMonitor.Core.Services.CalibrationPoint row in rows)
        {
            double predicted = ChargeMonitor.Core.Services.CalibrationSolver.Predict(
                fit.BaselineWatts, fit.CpuCoef, fit.BrightnessCoef, fit.ChargeCoef,
                row.CpuWatts, row.BrightnessPercent, row.ChargeWatts);
            report.AppendLine($"  true={row.TrueWatts:0.0} pred={predicted:0.0} err={predicted - row.TrueWatts:+0.00;-0.00}");
        }

        // 单点场景：只应该把整体偏差吃掉，不应把 CPU 系数拟合飞
        var single = new List<ChargeMonitor.Core.Services.CalibrationPoint>
        {
            new(38.0, 11, 60, 12)
        };
        ChargeMonitor.Core.Services.CalibrationFit one =
            ChargeMonitor.Core.Services.CalibrationSolver.Solve(single);
        report.AppendLine($"single: base={one.BaselineWatts:0.00} cpu={one.CpuCoef:0.000} bl={one.BrightnessCoef:0.0000} chg={one.ChargeCoef:0.000} rms={one.RmsErrorWatts:0.00}");

        File.WriteAllText(Path.Combine(dir, "caltest.txt"), report.ToString());
    }

    /// <summary>
    /// 电池自校准算法回归测试：造一组「已知基线 + 已知 CPU 系数」的放电样本，
    /// 看求解器能否还原，并验证换算到 USB-C 侧的结果。
    /// </summary>
    private static void RunDcTest()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "shots");
        Directory.CreateDirectory(dir);

        var report = new System.Text.StringBuilder();

        // 真值：直流侧 9.5 W 基线、CPU 折算 ×1.02
        const double truthBaseline = 9.5, truthCpu = 1.02;

        var random = new Random(20261202);

        var points = new List<(double Cpu, double Watts)>();
        foreach (double cpu in new[] { 6.0, 34.0 })
        {
            for (int i = 0; i < 10; i++)
            {
                double noise = (random.NextDouble() - 0.5) * 1.2;
                points.Add((cpu + (random.NextDouble() - 0.5) * 0.8,
                    truthBaseline + truthCpu * cpu + noise));
            }
        }

        ChargeMonitor.Core.Services.DcFit fit =
            ChargeMonitor.Core.Services.CalibrationSolver.FitDc(points);

        report.AppendLine($"truth : base={truthBaseline:0.00} cpu={truthCpu:0.000}");
        report.AppendLine($"solved: base={fit.BaselineWatts:0.00} cpu={fit.CpuCoef:0.000} " +
                          $"rms={fit.RmsErrorWatts:0.00} n={fit.SampleCount} " +
                          $"spread={fit.CpuSpread:0.0}");
        report.AppendLine();

        // 换算到适配器侧：η = 0.91
        var profile = new ChargeMonitor.Core.Services.CalibrationProfile
        {
            DcBaselineWatts = fit.BaselineWatts,
            DcCpuCoef = fit.CpuCoef,
            DcSampleCount = fit.SampleCount,
            DcRmsErrorWatts = fit.RmsErrorWatts,
            DcUpdatedAt = DateTimeOffset.Now,
            ConversionEfficiency = 0.91
        };
        profile.ApplyDcModel();

        report.AppendLine($"ac(eta=0.91): base={profile.BaselineWatts:0.00} cpu={profile.CpuCoef:0.000} " +
                          $"chg={profile.ChargeCoef:0.000} enabled={profile.Enabled}");

        double dcLoad = fit.BaselineWatts + fit.CpuCoef * 12.0;
        report.AppendLine($"cpu=12W 时直流负载 {dcLoad:0.0} W → 预估 USB-C 输入 " +
                          $"{profile.BaselineWatts + profile.CpuCoef * 12.0:0.0} W");

        // 再用一个「充电器读数」反推 η，验证能回到 0.91 附近
        const double realEta = 0.91;
        double charge = 10.0;
        double measured = (dcLoad + charge / ChargeMonitor.Core.Services.CalibrationProfile.ChargePathEfficiency) / realEta;
        double recovered = (dcLoad + charge / ChargeMonitor.Core.Services.CalibrationProfile.ChargePathEfficiency) / measured;
        report.AppendLine($"eta recover: measured={measured:0.0} W → eta={recovered:0.000}（应等于 {realEta:0.00}）");

        // 两点离得太近时应该被「跨度」判据拦下
        var close = new List<(double Cpu, double Watts)>
        {
            (10.0, 19.7), (10.2, 20.1), (10.1, 19.9), (10.3, 20.0)
        };
        ChargeMonitor.Core.Services.DcFit tight =
            ChargeMonitor.Core.Services.CalibrationSolver.FitDc(close);
        report.AppendLine($"tight : base={tight.BaselineWatts:0.00} cpu={tight.CpuCoef:0.000} " +
                          $"spread={tight.CpuSpread:0.0}（跨度 <4 W 时界面会拦下）");

        File.WriteAllText(Path.Combine(dir, "dctest.txt"), report.ToString());
    }

    /// <summary>诊断：验证亮度读数可用性与耗时，并输出估算分解。</summary>
    private static void RunProbe()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "shots");
        Directory.CreateDirectory(dir);
        var report = new System.Text.StringBuilder();

        try
        {
            var sensor = new Interop.BrightnessSensor(TimeSpan.Zero);
            for (int i = 0; i < 3; i++)
            {
                double? value = sensor.ReadNow();
                report.AppendLine($"brightness[{i}] = {(value?.ToString("0.0") ?? "null")}  cost={sensor.LastCost.TotalMilliseconds:0.0} ms  supported={sensor.IsSupported}");
            }

            AppSettings settings = new() { RefreshIntervalMs = 1000 };
            var store = new ChargeMonitor.Core.Services.CalibrationStore();
            using var pipeline = new Sources.PowerPipeline(() => settings);
            ChargeMonitor.Core.Services.CalibrationProfile profile = store.Load();
            pipeline.ApplyProfile(profile);
            report.AppendLine($"profile: enabled={profile.Enabled} base={profile.BaselineWatts} cpu={profile.CpuCoef} bl={profile.BrightnessCoef} chg={profile.ChargeCoef}");

            for (int i = 0; i < 3; i++)
            {
                ChargeMonitor.Core.Models.PowerSnapshot s = pipeline.Read();
                report.AppendLine(
                    $"input={s.InputWatts:0.0} cpu={s.CpuWatts:0.0} bl={s.BrightnessPercent:0} " +
                    $"batt={s.BatteryWatts:0.0} base={s.PlatformBaselineWatts:0.0} " +
                    $"learned={s.BaselineLearned} caliber={s.Calibrated} note={s.Note}");
                Thread.Sleep(1000);
            }
        }
        catch (Exception ex)
        {
            report.AppendLine("EXCEPTION: " + ex);
        }

        File.WriteAllText(Path.Combine(dir, "probe.txt"), report.ToString());
    }

    /// <summary>把托盘图标渲染成 PNG，用于核对数字与圆角是否正常。</summary>
    private static void RunIconShot()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "shots");
        Directory.CreateDirectory(dir);

        (string Text, uint Color, string Name)[] cases =
        {
            ("27", 0xFFF2705A, "icon-charging"),
            ("12", 0xFF4FD1A5, "icon-discharging"),
            ("", 0xFFEFB04A, "icon-idle"),
            ("100", 0xFF4FD1A5, "icon-3digits")
        };

        foreach ((string text, uint color, string name) in cases)
        {
            IntPtr icon = Interop.TrayIcon.RenderPreview(text, color, 32);
            if (icon == IntPtr.Zero)
                continue;

            try
            {
                var source = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                    icon, Int32Rect.Empty,
                    System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());

                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(source));

                using FileStream stream = File.Create(Path.Combine(dir, name + ".png"));
                encoder.Save(stream);
            }
            finally
            {
                Interop.TrayIcon.DestroyPreview(icon);
            }
        }
    }
}
