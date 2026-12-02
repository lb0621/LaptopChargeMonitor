using System.Text.Json;

namespace ChargeMonitor.Core.Services;

/// <summary>一次校准采集：用户从充电器读到的真实功率 + 当时软件看到的各项指标。</summary>
public sealed class CalibrationSample
{
    public double TrueWatts { get; set; }
    public double CpuWatts { get; set; }
    public double BrightnessPercent { get; set; }
    public double ChargeWatts { get; set; }

    /// <summary>采集时的人工负载档位（0/30/60/85），仅用于回看与去重。</summary>
    public int LoadLevel { get; set; }

    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
}

/// <summary>求解时用的只读样本，避免把可变对象传进算法。</summary>
public readonly record struct CalibrationPoint(
    double TrueWatts,
    double CpuWatts,
    double BrightnessPercent,
    double ChargeWatts);

/// <summary>
/// 适配器输入功率的校准参数。模型：
/// P = 基线 + kCpu·P_cpu + kBl·亮度% + kChg·P_充电
/// 四个量各有物理含义，都可以从「充电器读数 − 软件读数」的多次采集里回归出来。
/// </summary>
public sealed class CalibrationProfile
{
    /// <summary>是否有可用的校准结果。false 时按默认系数估算。</summary>
    public bool Enabled { get; set; }

    /// <summary>固定件功耗：内存、SSD、WiFi、风扇、屏幕面板基础、主板静态损耗。</summary>
    public double BaselineWatts { get; set; } = DefaultBaseline;

    /// <summary>CPU 封装功耗折算到适配器侧的系数（含 VRM 损耗）。</summary>
    public double CpuCoef { get; set; } = DefaultCpuCoef;

    /// <summary>屏幕亮度每 1% 对应的功率（瓦）。</summary>
    public double BrightnessCoef { get; set; } = DefaultBrightnessCoef;

    /// <summary>电池侧每 1 W 充电功率需要的适配器功率（含充电链路损耗）。</summary>
    public double ChargeCoef { get; set; } = DefaultChargeCoef;

    public int SampleCount { get; set; }
    public double RmsErrorWatts { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public List<CalibrationSample> Samples { get; set; } = new();

    // ---------- 电池侧直流模型（电池自校准产出） ----------

    /// <summary>
    /// 电池放电时，整机直流功耗 = 基线 + k·CPU。这两个值由电池驱动实测反推，
    /// 不依赖充电器，是整条估算链路里精度最高的一段。
    /// </summary>
    public double DcBaselineWatts { get; set; }

    public double DcCpuCoef { get; set; } = 1.0;

    public int DcSampleCount { get; set; }

    public double DcRmsErrorWatts { get; set; }

    public DateTimeOffset DcUpdatedAt { get; set; }

    /// <summary>是否已有电池自校准得到的直流模型。</summary>
    public bool HasDcModel => DcSampleCount > 0 && DcBaselineWatts > 0;

    /// <summary>
    /// USB-C 输入折算到系统直流的效率。充电器屏幕显示的是 USB-C 输出功率，
    /// 而这部分电要经过主板 DC-DC 才能变成 CPU/内存/屏幕能用的低压直流，中间有损耗。
    /// </summary>
    public double ConversionEfficiency { get; set; } = DefaultConversionEfficiency;

    public const double DefaultBaseline = 8.0;
    public const double DefaultCpuCoef = 1.06;
    public const double DefaultBrightnessCoef = 0.045;
    public const double DefaultChargeCoef = 1.09;

    /// <summary>直流母线到电池的充电链路效率（电芯收到的 / 母线付出的）。</summary>
    public const double ChargePathEfficiency = 0.95;

    /// <summary>USB-C 输入 → 系统直流的默认折算效率，100 W 档 GaN 供电本通常在 0.88~0.93。</summary>
    public const double DefaultConversionEfficiency = 0.90;

    public static CalibrationProfile CreateDefault() => new();

    /// <summary>
    /// 把电池侧直流模型换算成适配器侧的估算系数。
    ///
    /// P_usbc = (P_dc负载 + P_充电 / η_chg) / η_conv
    ///        = (b_dc + k_dc·CPU)/η_conv + 充电/(η_conv·η_chg)
    /// </summary>
    public void ApplyDcModel()
    {
        double eta = Math.Clamp(ConversionEfficiency, 0.60, 1.05);
        ConversionEfficiency = eta;

        BaselineWatts = Math.Round(DcBaselineWatts / eta, 2);
        CpuCoef = Math.Round(DcCpuCoef / eta, 3);

        // 本机亮度读不到，屏幕功耗只能并在基线里，单独一项没有可测的自变量
        BrightnessCoef = 0;
        ChargeCoef = Math.Round(1.0 / (eta * ChargePathEfficiency), 3);

        Enabled = true;
        SampleCount = DcSampleCount;
        RmsErrorWatts = DcRmsErrorWatts;
        UpdatedAt = DcUpdatedAt;
    }

    public CalibrationProfile Clone() => new()
    {
        Enabled = Enabled,
        BaselineWatts = BaselineWatts,
        CpuCoef = CpuCoef,
        BrightnessCoef = BrightnessCoef,
        ChargeCoef = ChargeCoef,
        SampleCount = SampleCount,
        RmsErrorWatts = RmsErrorWatts,
        UpdatedAt = UpdatedAt,
        DcBaselineWatts = DcBaselineWatts,
        DcCpuCoef = DcCpuCoef,
        DcSampleCount = DcSampleCount,
        DcRmsErrorWatts = DcRmsErrorWatts,
        DcUpdatedAt = DcUpdatedAt,
        ConversionEfficiency = ConversionEfficiency,
        Samples = Samples.ConvertAll(s => new CalibrationSample
        {
            TrueWatts = s.TrueWatts,
            CpuWatts = s.CpuWatts,
            BrightnessPercent = s.BrightnessPercent,
            ChargeWatts = s.ChargeWatts,
            LoadLevel = s.LoadLevel,
            Timestamp = s.Timestamp
        })
    };
}

/// <summary>回归结果与拟合质量。</summary>
public sealed record CalibrationFit(
    double BaselineWatts,
    double CpuCoef,
    double BrightnessCoef,
    double ChargeCoef,
    double RmsErrorWatts,
    int SampleCount);

/// <summary>电池侧直流模型的拟合结果。</summary>
public sealed record DcFit(
    double BaselineWatts,
    double CpuCoef,
    double RmsErrorWatts,
    int SampleCount,
    double CpuMin,
    double CpuMax)
{
    /// <summary>两个负载档位之间的 CPU 功耗跨度，跨度太小则斜率不可信。</summary>
    public double CpuSpread => CpuMax - CpuMin;
}

/// <summary>
/// 带先验的线性最小二乘。样本很少时先验占主导，样本变多后数据逐步接管，
/// 避免「只采一个点就把 CPU 系数拟合到 3.0」这种过拟合。
/// </summary>
public static class CalibrationSolver
{
    // 先验：参数名目值 + 标准差（标准差越小，先验越强）
    private static readonly double[] PriorMean =
    {
        CalibrationProfile.DefaultBaseline,
        CalibrationProfile.DefaultCpuCoef,
        CalibrationProfile.DefaultBrightnessCoef,
        CalibrationProfile.DefaultChargeCoef
    };

    // 基线先验刻意放松：只有一个样本时，偏差应当整体落到基线上，
    // 而不是把 CPU 系数拟合飞。
    private static readonly double[] PriorSigma = { 12.0, 0.22, 0.025, 0.10 };

    // 把某个参数「钉死」用的极大权重（相当于该参数不参与拟合）
    private const double FrozenSigma = 1e-3;

    private static readonly (double Min, double Max)[] Bounds =
    {
        (0.0, 45.0),
        (0.80, 1.80),
        (0.0, 0.14),
        (1.00, 1.45)
    };

    public static CalibrationFit Solve(IReadOnlyList<CalibrationSample> samples)
    {
        var rows = samples
            .Select(s => new CalibrationPoint(s.TrueWatts, s.CpuWatts,
                Math.Clamp(s.BrightnessPercent, 0, 100), Math.Max(0, s.ChargeWatts)))
            .ToList();

        return Solve(rows);
    }

    public static CalibrationFit Solve(IReadOnlyList<CalibrationPoint> rows)
    {
        var matrix = new double[4, 5]; // 前三列系数，第五列常数项

        // 样本太少时按阶梯放开参数：1 个点只平移基线，2 个点再放开 CPU 系数，
        // 3 个点以上才解全部四项。否则欠定方程会给出看似精确、实则乱跳的系数。
        double[] sigma = (double[])PriorSigma.Clone();
        if (rows.Count <= 1)
        {
            sigma[1] = sigma[2] = sigma[3] = FrozenSigma;
        }
        else if (rows.Count == 2)
        {
            sigma[2] = sigma[3] = FrozenSigma;
        }

        // 先验项：diag(1/σ²) 加到对角线上
        for (int j = 0; j < 4; j++)
        {
            double weight = 1.0 / (sigma[j] * sigma[j]);
            matrix[j, j] += weight;
            matrix[j, 4] += weight * PriorMean[j];
        }

        foreach (CalibrationPoint row in rows)
        {
            double[] x = { 1.0, row.CpuWatts, row.BrightnessPercent, row.ChargeWatts };
            for (int i = 0; i < 4; i++)
            {
                for (int j = 0; j < 4; j++)
                    matrix[i, j] += x[i] * x[j];

                matrix[i, 4] += x[i] * row.TrueWatts;
            }
        }

        double[] solution = GaussianSolve(matrix);

        for (int j = 0; j < 4; j++)
            solution[j] = Math.Clamp(solution[j], Bounds[j].Min, Bounds[j].Max);

        double error = 0;
        foreach (CalibrationPoint row in rows)
        {
            double predicted = Predict(solution[0], solution[1], solution[2], solution[3],
                row.CpuWatts, row.BrightnessPercent, row.ChargeWatts);
            double diff = predicted - row.TrueWatts;
            error += diff * diff;
        }

        double rms = rows.Count > 0 ? Math.Sqrt(error / rows.Count) : 0;

        return new CalibrationFit(
            Math.Round(solution[0], 2),
            Math.Round(solution[1], 3),
            Math.Round(solution[2], 4),
            Math.Round(solution[3], 3),
            Math.Round(rms, 2),
            rows.Count);
    }

    public static double Predict(double baseline, double cpuCoef, double blCoef, double chgCoef,
        double cpuWatts, double brightnessPercent, double chargeWatts) =>
        baseline + cpuCoef * cpuWatts + blCoef * brightnessPercent + chgCoef * chargeWatts;

    // ---------- 电池侧直流模型 ----------

    private const double DcPriorBaseline = 8.0;
    private const double DcPriorCpuCoef = 1.00;
    private const double DcSigmaBaseline = 8.0;
    private const double DcSigmaCpuCoef = 0.30;

    /// <summary>
    /// 用电池放电实测反推直流模型：P_放电 = 基线 + k·P_cpu。
    ///
    /// 这里的真值来自电池驱动，误差 &lt;1 W，不需要充电器。加弱先验是因为
    /// 空载与半载两个点的 CPU 差往往只有几瓦，纯最小二乘会把斜率放得很大。
    /// </summary>
    public static DcFit FitDc(IReadOnlyList<(double Cpu, double Watts)> points)
    {
        double n = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
        double min = double.MaxValue, max = double.MinValue;

        foreach ((double cpu, double watts) in points)
        {
            n += 1;
            sx += cpu;
            sy += watts;
            sxx += cpu * cpu;
            sxy += cpu * watts;
            min = Math.Min(min, cpu);
            max = Math.Max(max, cpu);
        }

        if (n < 2)
            return new DcFit(CalibrationProfile.DefaultBaseline, 1.0, 0, (int)n,
                n > 0 ? min : 0, n > 0 ? max : 0);

        // 正规方程 (2×2) + 先验
        double a11 = n + 1.0 / (DcSigmaBaseline * DcSigmaBaseline);
        double a12 = sx;
        double a21 = sx;
        double a22 = sxx + 1.0 / (DcSigmaCpuCoef * DcSigmaCpuCoef);
        double b1 = sy + DcPriorBaseline / (DcSigmaBaseline * DcSigmaBaseline);
        double b2 = sxy + DcPriorCpuCoef / (DcSigmaCpuCoef * DcSigmaCpuCoef);

        double det = a11 * a22 - a12 * a21;
        double baseline, cpuCoef;

        if (Math.Abs(det) < 1e-9)
        {
            baseline = sy / n;
            cpuCoef = DcPriorCpuCoef;
        }
        else
        {
            baseline = (b1 * a22 - b2 * a12) / det;
            cpuCoef = (a11 * b2 - a21 * b1) / det;
        }

        baseline = Math.Clamp(baseline, 0.5, 35);
        cpuCoef = Math.Clamp(cpuCoef, 0.60, 1.80);

        double error = 0;
        foreach ((double cpu, double watts) in points)
        {
            double diff = baseline + cpuCoef * cpu - watts;
            error += diff * diff;
        }

        return new DcFit(
            Math.Round(baseline, 2),
            Math.Round(cpuCoef, 3),
            Math.Round(Math.Sqrt(error / n), 2),
            (int)n,
            Math.Round(min, 1),
            Math.Round(max, 1));
    }

    /// <summary>高斯消元（4×5 增广矩阵，列主元）。</summary>
    private static double[] GaussianSolve(double[,] matrix)
    {
        const int n = 4;

        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            for (int row = col + 1; row < n; row++)
            {
                if (Math.Abs(matrix[row, col]) > Math.Abs(matrix[pivot, col]))
                    pivot = row;
            }

            if (pivot != col)
            {
                for (int k = col; k <= n; k++)
                    (matrix[col, k], matrix[pivot, k]) = (matrix[pivot, k], matrix[col, k]);
            }

            double diagonal = matrix[col, col];
            if (Math.Abs(diagonal) < 1e-9)
                continue;

            for (int row = col + 1; row < n; row++)
            {
                double factor = matrix[row, col] / diagonal;
                if (factor == 0)
                    continue;

                for (int k = col; k <= n; k++)
                    matrix[row, k] -= factor * matrix[col, k];
            }
        }

        var result = new double[n];
        for (int row = n - 1; row >= 0; row--)
        {
            double sum = matrix[row, n];
            for (int col = row + 1; col < n; col++)
                sum -= matrix[row, col] * result[col];

            result[row] = Math.Abs(matrix[row, row]) < 1e-9 ? 0 : sum / matrix[row, row];
        }

        return result;
    }
}

/// <summary>校准参数持久化，与 settings.json 放在同一目录。</summary>
public sealed class CalibrationStore
{
    private readonly string _path;
    private readonly object _gate = new();

    public CalibrationStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ChargeMonitor",
            "calibration.json");
    }

    public string FilePath => _path;

    public CalibrationProfile Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path))
                    return CalibrationProfile.CreateDefault();

                string json = File.ReadAllText(_path);
                CalibrationProfile? profile = JsonSerializer.Deserialize<CalibrationProfile>(json);
                return Sanitize(profile ?? CalibrationProfile.CreateDefault());
            }
            catch
            {
                return CalibrationProfile.CreateDefault();
            }
        }
    }

    public void Save(CalibrationProfile profile)
    {
        lock (_gate)
        {
            try
            {
                string? directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                string json = JsonSerializer.Serialize(Sanitize(profile),
                    new JsonSerializerOptions { WriteIndented = true });

                string temp = _path + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, _path, overwrite: true);
            }
            catch
            {
                // 校准写入失败不影响实时显示
            }
        }
    }

    private static CalibrationProfile Sanitize(CalibrationProfile profile)
    {
        if (profile.BaselineWatts is < 0 or > 45)
            profile.BaselineWatts = CalibrationProfile.DefaultBaseline;

        if (profile.CpuCoef is < 0.5 or > 2.5)
            profile.CpuCoef = CalibrationProfile.DefaultCpuCoef;

        if (profile.BrightnessCoef is < 0 or > 0.2)
            profile.BrightnessCoef = CalibrationProfile.DefaultBrightnessCoef;

        if (profile.ChargeCoef is < 0.8 or > 1.6)
            profile.ChargeCoef = CalibrationProfile.DefaultChargeCoef;

        if (profile.DcBaselineWatts is < 0 or > 40)
            profile.DcBaselineWatts = 0;

        if (profile.DcCpuCoef is < 0.4 or > 2.2)
            profile.DcCpuCoef = 1.0;

        if (profile.ConversionEfficiency is < 0.60 or > 1.05)
            profile.ConversionEfficiency = CalibrationProfile.DefaultConversionEfficiency;

        if (profile.Samples.Count > 200)
            profile.Samples.RemoveRange(0, profile.Samples.Count - 200);

        return profile;
    }
}
