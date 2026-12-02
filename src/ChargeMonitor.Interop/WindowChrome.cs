using System.Runtime.InteropServices;

namespace ChargeMonitor.Interop;

public static class WindowChrome
{
    /// <summary>让系统标题栏跟随深色主题。</summary>
    public static void EnableDarkTitleBar(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return;

        int enabled = 1;
        try
        {
            NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE,
                ref enabled, Marshal.SizeOf<int>());
        }
        catch
        {
            // 老版本系统上属性不存在，忽略即可
        }
    }
}
