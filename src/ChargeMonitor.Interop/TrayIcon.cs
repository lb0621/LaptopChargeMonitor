using System.Runtime.InteropServices;

namespace ChargeMonitor.Interop;

/// <summary>
/// 原生托盘图标：用 Win32 消息窗口接收回调，用 GDI 生成带数字的 HICON。
/// 不依赖 WinForms / WPF，内存开销可忽略。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const uint TrayCallbackMessage = NativeMethods.WM_APP + 1;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;

    private const string WindowClassName = "ChargeMonitorTrayHost";

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    private static TrayIcon? s_instance;
    private static WndProcDelegate? s_wndProc;
    private static bool s_classRegistered;

    private readonly IntPtr _hwnd;
    private readonly uint _taskbarCreatedMessage;

    private IntPtr _icon;
    private bool _added;
    private bool _disposed;
    private string _tooltip = string.Empty;

    public event Action? LeftClick;
    public event Action? DoubleClick;
    public event Action? RightClick;

    public TrayIcon()
    {
        RegisterWindowClass();

        s_instance = this;
        _hwnd = NativeMethods.CreateWindowExW(
            0, WindowClassName, "ChargeMonitor.TrayHost", 0,
            0, 0, 0, 0,
            new IntPtr(-3), // HWND_MESSAGE
            IntPtr.Zero,
            NativeMethods.GetModuleHandleW(null),
            IntPtr.Zero);

        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
    }

    /// <summary>弹出菜单前把宿主窗口提到前台，否则点击别处菜单不会自动关闭。</summary>
    public void SetForeground() => NativeMethods.SetForegroundWindow(_hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);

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
        TrayIcon? instance = s_instance;
        if (instance is not null)
        {
            IntPtr result = instance.HandleMessage(message, lParam);
            if (result != IntPtr.Zero)
                return result;
        }

        return NativeMethods.DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private IntPtr HandleMessage(uint message, IntPtr lParam)
    {
        if (message == TrayCallbackMessage)
        {
            switch ((uint)lParam.ToInt64())
            {
                case WM_LBUTTONUP:
                    LeftClick?.Invoke();
                    return new IntPtr(1);
                case WM_LBUTTONDBLCLK:
                    DoubleClick?.Invoke();
                    return new IntPtr(1);
                case WM_RBUTTONUP:
                    RightClick?.Invoke();
                    return new IntPtr(1);
            }
        }
        else if (_taskbarCreatedMessage != 0 && message == _taskbarCreatedMessage)
        {
            // 资源管理器重启后重新注册图标
            _added = false;
            if (_icon != IntPtr.Zero)
            {
                var data = BuildData(_icon, _tooltip);
                _added = NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_ADD, ref data);
            }
        }

        return IntPtr.Zero;
    }

    public void Show(string text, uint backgroundArgb, string tooltip)
    {
        _tooltip = tooltip;

        IntPtr newIcon = CreateTextIcon(text, backgroundArgb, IconSize);
        if (newIcon == IntPtr.Zero)
            return;

        var data = BuildData(newIcon, tooltip);
        bool ok = NativeMethods.Shell_NotifyIconW(_added ? NativeMethods.NIM_MODIFY : NativeMethods.NIM_ADD, ref data);
        if (ok)
            _added = true;

        if (_icon != IntPtr.Zero)
            NativeMethods.DestroyIcon(_icon);
        _icon = newIcon;
    }

    public void UpdateTooltip(string tooltip)
    {
        if (!_added || tooltip == _tooltip)
            return;

        _tooltip = tooltip;
        var data = BuildData(_icon, tooltip);
        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref data);
    }

    private static int IconSize
    {
        get
        {
            int size = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSMICON);
            return size <= 0 ? 16 : size;
        }
    }

    private NativeMethods.NOTIFYICONDATA BuildData(IntPtr icon, string tooltip)
    {
        return new NativeMethods.NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NativeMethods.NIF_ICON | NativeMethods.NIF_MESSAGE | NativeMethods.NIF_TIP,
            uCallbackMessage = TrayCallbackMessage,
            hIcon = icon,
            szTip = tooltip.Length > 120 ? tooltip[..120] : tooltip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
    }

    /// <summary>供自检与预览使用：直接生成 HICON，调用方负责 DestroyIcon。</summary>
    public static IntPtr RenderPreview(string text, uint accentArgb, int size) =>
        CreateTextIcon(text, accentArgb, size);

    public static void DestroyPreview(IntPtr icon)
    {
        if (icon != IntPtr.Zero)
            NativeMethods.DestroyIcon(icon);
    }

    /// <summary>
    /// GDI 生成图标：深色圆角底 + 状态色描边 + 背景波形 + 状态色数字。
    /// 与 exe 图标保持同一套视觉，只是把波形压到背景、让数字成为主体。
    /// </summary>
    private static IntPtr CreateTextIcon(string text, uint accentArgb, int size)
    {
        if (size <= 0)
            return IntPtr.Zero;

        IntPtr screenDc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            return IntPtr.Zero;

        IntPtr colorBitmap = IntPtr.Zero;
        IntPtr maskBitmap = IntPtr.Zero;
        IntPtr font = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        IntPtr oldFont = IntPtr.Zero;

        try
        {
            var header = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = size,
                biHeight = -size,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = NativeMethods.BI_RGB
            };

            colorBitmap = NativeMethods.CreateDIBSection(
                screenDc, ref header, NativeMethods.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
            if (colorBitmap == IntPtr.Zero || bits == IntPtr.Zero)
                return IntPtr.Zero;

            oldBitmap = NativeMethods.SelectObject(screenDc, colorBitmap);

            PaintBackground(bits, size, accentArgb, !string.IsNullOrEmpty(text));

            if (!string.IsNullOrEmpty(text))
            {
                byte ar = (byte)(accentArgb >> 16);
                byte ag = (byte)(accentArgb >> 8);
                byte ab = (byte)accentArgb;

                NativeMethods.SetBkMode(screenDc, NativeMethods.TRANSPARENT);
                // COLORREF 是 0x00BBGGRR，不能直接塞 ARGB
                NativeMethods.SetTextColor(screenDc, (ab << 16) | (ag << 8) | ar);

                int fontHeight = text.Length >= 3 ? (int)(size * 0.46) : (int)(size * 0.62);
                font = NativeMethods.CreateFontW(
                    -fontHeight, 0, 0, 0, 700, 0, 0, 0, 1, 0, 0, 3, 0, "Segoe UI");
                if (font != IntPtr.Zero)
                    oldFont = NativeMethods.SelectObject(screenDc, font);

                // 数字放在偏上的区域，把底部让给波形
                var rect = new NativeMethods.RECT
                {
                    Left = 0,
                    Top = 0,
                    Right = size,
                    Bottom = string.IsNullOrEmpty(text) ? size : (int)(size * 0.86)
                };
                NativeMethods.DrawTextW(screenDc, text, text.Length, ref rect,
                    NativeMethods.DT_CENTER | NativeMethods.DT_VCENTER |
                    NativeMethods.DT_SINGLELINE | NativeMethods.DT_NOCLIP);

                FixTextAlpha(bits, size);
            }

            maskBitmap = BuildMaskBitmap(size);

            var info = new NativeMethods.ICONINFO
            {
                fIcon = true,
                hbmMask = maskBitmap,
                hbmColor = colorBitmap
            };

            return NativeMethods.CreateIconIndirect(ref info);
        }
        catch
        {
            return IntPtr.Zero;
        }
        finally
        {
            if (oldFont != IntPtr.Zero)
                NativeMethods.SelectObject(screenDc, oldFont);
            if (oldBitmap != IntPtr.Zero)
                NativeMethods.SelectObject(screenDc, oldBitmap);
            if (font != IntPtr.Zero)
                NativeMethods.DeleteObject(font);
            if (maskBitmap != IntPtr.Zero)
                NativeMethods.DeleteObject(maskBitmap);
            if (colorBitmap != IntPtr.Zero)
                NativeMethods.DeleteObject(colorBitmap);
            NativeMethods.DeleteDC(screenDc);
        }
    }

    // 波形折点：X 为宽度比例，Y 为所在band内的比例，形成一段心电式脉冲
    private static readonly float[] WaveX = { 0.10f, 0.28f, 0.36f, 0.44f, 0.55f, 0.64f, 0.78f, 0.90f };
    private static readonly float[] WaveY = { 0.55f, 0.55f, 0.30f, 0.96f, 0.44f, 0.64f, 0.48f, 0.52f };

    /// <summary>深色渐变底 + 状态色描边 + 波形。有数字时波形压到 22% 透明度当背景。</summary>
    private static void PaintBackground(IntPtr bits, int size, uint accent, bool withText)
    {
        byte ar = (byte)(accent >> 16);
        byte ag = (byte)(accent >> 8);
        byte ab = (byte)accent;

        double radius = Math.Max(2.0, size * 0.22);

        for (int y = 0; y < size; y++)
        {
            double t = size <= 1 ? 0 : y / (double)(size - 1);
            byte r = (byte)(0x2B + (0x11 - 0x2B) * t);
            byte g = (byte)(0x2B + (0x11 - 0x2B) * t);
            byte b = (byte)(0x36 + (0x16 - 0x36) * t);

            for (int x = 0; x < size; x++)
            {
                if (!InsideRoundedRect(x + 0.5, y + 0.5, 0, 0, size, size, radius))
                    continue;

                int offset = (y * size + x) * 4;
                Marshal.WriteByte(bits, offset + 0, b);
                Marshal.WriteByte(bits, offset + 1, g);
                Marshal.WriteByte(bits, offset + 2, r);
                Marshal.WriteByte(bits, offset + 3, 255);
            }
        }

        // 描边：小尺寸下透明度更高，否则会糊成一个实心色块
        double borderAlpha = size >= 24 ? 0.55 : 0.40;
        double inner = 1.0;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double px = x + 0.5, py = y + 0.5;

                if (!InsideRoundedRect(px, py, 0, 0, size, size, radius))
                    continue;

                if (InsideRoundedRect(px, py, inner, inner, size - inner, size - inner, Math.Max(1.0, radius - 1.0)))
                    continue;

                BlendPixel(bits, (y * size + x) * 4, ar, ag, ab, borderAlpha);
            }
        }

        // 有数字时波形压到底部当下划线，避免和字重叠；没有数字时它才是主角
        if (withText)
            DrawWave(bits, size, ar, ag, ab, 0.42,
                Math.Max(1.0, size * 0.075), size * 0.66, size * 0.29);
        else
            DrawWave(bits, size, ar, ag, ab, 0.95,
                Math.Max(1.8, size * 0.11), size * 0.20, size * 0.60);
    }

    private static void DrawWave(IntPtr bits, int size, byte r, byte g, byte b,
        double alpha, double thickness, double bandTop, double bandHeight)
    {
        double half = thickness / 2;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double px = x + 0.5, py = y + 0.5;
                double distance = double.MaxValue;

                for (int i = 0; i < WaveX.Length - 1; i++)
                {
                    double x1 = WaveX[i] * size;
                    double y1 = bandTop + WaveY[i] * bandHeight;
                    double x2 = WaveX[i + 1] * size;
                    double y2 = bandTop + WaveY[i + 1] * bandHeight;

                    distance = Math.Min(distance, DistanceToSegment(px, py, x1, y1, x2, y2));
                }

                double coverage = Math.Clamp(half + 0.5 - distance, 0, 1) * alpha;
                if (coverage <= 0.004)
                    continue;

                BlendPixel(bits, (y * size + x) * 4, r, g, b, coverage);
            }
        }
    }

    private static double DistanceToSegment(double px, double py, double x1, double y1, double x2, double y2)
    {
        double dx = x2 - x1;
        double dy = y2 - y1;
        double lengthSquared = dx * dx + dy * dy;

        if (lengthSquared < 1e-9)
            return Math.Sqrt((px - x1) * (px - x1) + (py - y1) * (py - y1));

        double t = Math.Clamp(((px - x1) * dx + (py - y1) * dy) / lengthSquared, 0, 1);
        double cx = x1 + t * dx;
        double cy = y1 + t * dy;
        return Math.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
    }

    /// <summary>32 位 DIB 的通道顺序是 B、G、R、A。</summary>
    private static void BlendPixel(IntPtr bits, int offset, byte r, byte g, byte b, double alpha)
    {
        if (alpha <= 0)
            return;

        if (alpha > 1)
            alpha = 1;

        byte db = Marshal.ReadByte(bits, offset + 0);
        byte dg = Marshal.ReadByte(bits, offset + 1);
        byte dr = Marshal.ReadByte(bits, offset + 2);

        Marshal.WriteByte(bits, offset + 0, (byte)(db + (b - db) * alpha));
        Marshal.WriteByte(bits, offset + 1, (byte)(dg + (g - dg) * alpha));
        Marshal.WriteByte(bits, offset + 2, (byte)(dr + (r - dr) * alpha));
        Marshal.WriteByte(bits, offset + 3, 255);
    }

    /// <summary>浮点版圆角矩形判定，用于描边与渐变底色。</summary>
    private static bool InsideRoundedRect(double px, double py,
        double left, double top, double right, double bottom, double radius)
    {
        if (px < left || py < top || px > right || py > bottom)
            return false;

        if (px >= left + radius && px <= right - radius)
            return true;

        if (py >= top + radius && py <= bottom - radius)
            return true;

        double cx = Math.Clamp(px, left + radius, right - radius);
        double cy = Math.Clamp(py, top + radius, bottom - radius);
        double dx = px - cx;
        double dy = py - cy;

        return dx * dx + dy * dy <= radius * radius;
    }

    /// <summary>GDI 往 32 位 DIB 写文字时不写 alpha，这里把字形像素补成不透明。</summary>
    private static void FixTextAlpha(IntPtr bits, int size)
    {
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int offset = (y * size + x) * 4;
                if (Marshal.ReadByte(bits, offset + 3) != 0)
                    continue;

                byte b = Marshal.ReadByte(bits, offset + 0);
                byte g = Marshal.ReadByte(bits, offset + 1);
                byte r = Marshal.ReadByte(bits, offset + 2);
                if ((b | g | r) == 0)
                    continue;

                Marshal.WriteByte(bits, offset + 3, 255);
            }
        }
    }

    private static IntPtr BuildMaskBitmap(int size)
    {
        int stride = ((size + 31) / 32) * 4;
        var mask = new byte[stride * size];
        int radius = Math.Max(2, size / 5);

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (InsideRounded(x, y, size, radius))
                    continue;
                mask[y * stride + (x / 8)] |= (byte)(0x80 >> (x % 8));
            }
        }

        IntPtr buffer = Marshal.AllocHGlobal(mask.Length);
        try
        {
            Marshal.Copy(mask, 0, buffer, mask.Length);
            return NativeMethods.CreateBitmap(size, size, 1, 1, buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool InsideRounded(int x, int y, int size, int radius)
    {
        if (x < 0 || y < 0 || x >= size || y >= size)
            return false;

        int innerLeft = radius;
        int innerRight = size - radius - 1;
        int innerTop = radius;
        int innerBottom = size - radius - 1;

        if ((x >= innerLeft && x <= innerRight) || (y >= innerTop && y <= innerBottom))
            return true;

        int cx = x < innerLeft ? innerLeft : innerRight;
        int cy = y < innerTop ? innerTop : innerBottom;
        int dx = x - cx;
        int dy = y - cy;
        return dx * dx + dy * dy <= radius * radius;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_added)
        {
            var data = BuildData(_icon, _tooltip);
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, ref data);
            _added = false;
        }

        if (_icon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }

        if (_hwnd != IntPtr.Zero)
            NativeMethods.DestroyWindow(_hwnd);

        if (ReferenceEquals(s_instance, this))
            s_instance = null;
    }
}
