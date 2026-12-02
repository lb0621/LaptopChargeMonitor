namespace ChargeMonitor.Core.Services;

public sealed class AppSettings
{
    /// <summary>采样间隔（毫秒）。可选项：500 / 1000 / 2000 / 5000 / 10000。</summary>
    public int RefreshIntervalMs { get; set; } = 1000;

    /// <summary>主窗口隐藏后是否显示任务栏右下角的迷你条（可在主界面「迷你条」里单独开关）。</summary>
    public bool ShowMiniBar { get; set; } = true;

    /// <summary>迷你条样式：Dual / Single / Triple / Stacked。</summary>
    public string MiniBarStyle { get; set; } = "Dual";

    /// <summary>托盘图标内是否绘制功率数字。</summary>
    public bool TrayShowsNumber { get; set; } = true;

    /// <summary>适配器额定功率（瓦），用于计算负载百分比。</summary>
    public int AdapterRatedWatts { get; set; } = 100;

    /// <summary>
    /// 固定件基线功耗（瓦）：内存、SSD、WiFi、风扇、屏幕面板基础、主板静态损耗。
    /// 早期默认值 5 W 明显偏低（漏算屏幕与 VRM），这里改成 8 W。
    /// </summary>
    public double PlatformBaselineWatts { get; set; } = 8.0;

    /// <summary>主面板显示模式：Power / Electrical。</summary>
    public string ViewMode { get; set; } = "Power";

    /// <summary>功率趋势是否显示适配器输入曲线。</summary>
    public bool TrendShowAdapter { get; set; } = true;

    /// <summary>功率趋势是否显示电池功率曲线。</summary>
    public bool TrendShowBattery { get; set; } = true;

    public static readonly int[] AllowedIntervals = { 500, 1000, 2000, 5000, 10000 };
}

public sealed class SettingsStore
{
    private readonly string _path;

    public SettingsStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ChargeMonitor",
            "settings.json");
    }

    public string FilePath => _path;

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_path))
                return new AppSettings();

            string json = File.ReadAllText(_path);
            var settings = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            return Sanitize(settings);
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        try
        {
            string? directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            string json = System.Text.Json.JsonSerializer.Serialize(
                Sanitize(settings),
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

            string temp = _path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _path, overwrite: true);
        }
        catch
        {
            // 设置写入失败不影响主流程
        }
    }

    private static AppSettings Sanitize(AppSettings settings)
    {
        if (!AppSettings.AllowedIntervals.Contains(settings.RefreshIntervalMs))
            settings.RefreshIntervalMs = 1000;

        if (settings.AdapterRatedWatts is < 20 or > 500)
            settings.AdapterRatedWatts = 100;

        if (settings.PlatformBaselineWatts is < 0 or > 60)
            settings.PlatformBaselineWatts = 8.0;

        // 旧版本默认值 5 W 从未在界面上暴露过，读到它说明是历史配置，顺手迁移到新默认
        if (Math.Abs(settings.PlatformBaselineWatts - 5.0) < 0.001)
            settings.PlatformBaselineWatts = 8.0;

        if (settings.ViewMode is not ("Power" or "Electrical"))
            settings.ViewMode = "Power";

        if (settings.MiniBarStyle is not ("Dual" or "Single" or "Triple" or "Stacked"))
            settings.MiniBarStyle = "Dual";

        if (!settings.TrendShowAdapter && !settings.TrendShowBattery)
        {
            settings.TrendShowAdapter = true;
            settings.TrendShowBattery = true;
        }

        return settings;
    }
}
