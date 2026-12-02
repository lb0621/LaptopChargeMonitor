using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ChargeMonitor.Core.Services;
using ChargeMonitor.Interop;

namespace ChargeMonitor.App;

/// <summary>迷你条的独立设置：是否显示，以及四套样式（点一下即时生效）。</summary>
public partial class MiniBarSettingsWindow : Window
{
    private static readonly Brush AccentBrush = Freeze("#EF9F27");
    private static readonly Brush AccentBackground = Freeze("#26211A");
    private static readonly Brush NormalBrush = Freeze("#2E2E38");
    private static readonly Brush NormalBackground = Freeze("#1F1F25");

    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly Action _onChanged;

    public MiniBarSettingsWindow(AppSettings settings, SettingsStore store, Action onChanged)
    {
        _settings = settings;
        _store = store;
        _onChanged = onChanged;

        InitializeComponent();

        SourceInitialized += (_, _) => WindowChrome.EnableDarkTitleBar(new WindowInteropHelper(this).Handle);
        Refresh();
    }

    private static Brush Freeze(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    /// <summary>外部（托盘菜单）改了设置时，同步回窗口上的状态。</summary>
    public void Refresh()
    {
        bool show = _settings.ShowMiniBar;

        ShowToggle.IsChecked = show;
        ShowToggle.Content = show ? "已开启" : "已关闭";
        SwitchHint.Text = show
            ? "主窗口最小化或关闭后，在任务栏右下角显示这个小条"
            : "已关闭：最小化后只保留托盘图标，不再显示悬浮小条";

        string current = MiniBarWindow.Normalize(_settings.MiniBarStyle);

        Highlight(CardDual, current == "Dual");
        Highlight(CardSingle, current == "Single");
        Highlight(CardTriple, current == "Triple");
        Highlight(CardStacked, current == "Stacked");

        // 关掉显示时，样式选择没有意义，整块压暗并禁用以避免误操作
        StyleGrid.IsEnabled = show;
        StyleGrid.Opacity = show ? 1.0 : 0.45;
    }

    private static void Highlight(Border card, bool selected)
    {
        card.BorderBrush = selected ? AccentBrush : NormalBrush;
        card.Background = selected ? AccentBackground : NormalBackground;
        card.BorderThickness = new Thickness(selected ? 1.6 : 1);
    }

    private void OnShowToggle(object sender, RoutedEventArgs e)
    {
        _settings.ShowMiniBar = ShowToggle.IsChecked == true;
        _store.Save(_settings);

        Refresh();
        _onChanged();
    }

    private void OnStylePick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border card || card.Tag is not string style)
            return;

        _settings.MiniBarStyle = MiniBarWindow.Normalize(style);
        _store.Save(_settings);

        Refresh();
        _onChanged();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
