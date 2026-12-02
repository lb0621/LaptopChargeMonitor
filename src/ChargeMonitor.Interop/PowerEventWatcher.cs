using System.Runtime.InteropServices;

namespace ChargeMonitor.Interop;

/// <summary>
/// 订阅系统电源设置变更（AC 插拔、剩余电量、电源方案）。
/// 系统广播事件时立刻触发一次采样，不必等下一个轮询周期，
/// 这样在 5~10 秒的采样间隔下也不会漏掉插拔瞬间的功率跳变。
/// </summary>
public sealed class PowerEventWatcher : IDisposable
{
    private const string WindowClassName = "ChargeMonitorPowerHost";

    private static readonly Guid GuidAcDcPowerSource = new("5D3E9A59-E9D5-4B00-A6BD-FF34FF516548");
    private static readonly Guid GuidBatteryPercentage = new("A7AD8041-B45A-4CAE-87A3-EECBB468A9E1");

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    private static PowerEventWatcher? s_instance;
    private static WndProcDelegate? s_wndProc;
    private static bool s_classRegistered;

    private readonly IntPtr _hwnd;
    private readonly List<IntPtr> _registrations = new();
    private bool _disposed;

    /// <summary>电源状态发生变化。回调运行在创建该对象的线程（UI 线程）上。</summary>
    public event Action? Changed;

    public bool IsActive => _registrations.Count > 0;

    public PowerEventWatcher()
    {
        RegisterWindowClass();

        s_instance = this;
        _hwnd = NativeMethods.CreateWindowExW(
            0, WindowClassName, "ChargeMonitor.PowerHost", 0,
            0, 0, 0, 0,
            new IntPtr(-3), // HWND_MESSAGE
            IntPtr.Zero,
            NativeMethods.GetModuleHandleW(null),
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
            return;

        Subscribe(GuidAcDcPowerSource);
        Subscribe(GuidBatteryPercentage);
    }

    private void Subscribe(Guid guid)
    {
        Guid local = guid;
        IntPtr handle = NativeMethods.RegisterPowerSettingNotification(
            _hwnd, ref local, NativeMethods.DEVICE_NOTIFY_WINDOW_HANDLE);

        if (handle != IntPtr.Zero)
            _registrations.Add(handle);
    }

    private static void RegisterWindowClass()
    {
        if (s_classRegistered)
            return;

        s_wndProc = StaticWndProc;
        var windowClass = new NativeMethods.WNDCLASS
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_wndProc),
            hInstance = NativeMethods.GetModuleHandleW(null),
            lpszClassName = WindowClassName
        };

        NativeMethods.RegisterClassW(ref windowClass);
        s_classRegistered = true;
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == NativeMethods.WM_POWERBROADCAST && wParam.ToInt64() == NativeMethods.PBT_POWERSETTINGCHANGE)
        {
            s_instance?.Raise();
            return new IntPtr(1);
        }

        return NativeMethods.DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private void Raise()
    {
        if (_disposed)
            return;

        try
        {
            Changed?.Invoke();
        }
        catch
        {
            // 订阅方异常不应打断消息循环
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        foreach (IntPtr handle in _registrations)
            NativeMethods.UnregisterPowerSettingNotification(handle);
        _registrations.Clear();

        if (_hwnd != IntPtr.Zero)
            NativeMethods.DestroyWindow(_hwnd);

        if (ReferenceEquals(s_instance, this))
            s_instance = null;
    }
}
