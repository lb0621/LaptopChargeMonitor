using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ChargeMonitor.App;

/// <summary>
/// 应用图标：深色圆角底 + 一条监测波形。
/// 用矢量绘制后按需要的尺寸逐个栅格化，避免缩放糊边；ICO 里每帧都是独立 PNG。
/// </summary>
internal static class AppIconArt
{
    private const double DesignSize = 64;

    private static readonly Color BackgroundTop = Color.FromRgb(0x2B, 0x2B, 0x36);
    private static readonly Color BackgroundBottom = Color.FromRgb(0x10, 0x10, 0x14);
    private static readonly Color BorderColor = Color.FromRgb(0x44, 0x44, 0x54);
    private static readonly Color WaveColor = Color.FromRgb(0xEF, 0x9F, 0x27);
    private static readonly Color DotColor = Color.FromRgb(0x5D, 0xCA, 0xA5);

    // 波形折点（64×64 坐标系）：一段心电式脉冲，小尺寸下也能认出是「监测」
    private static readonly Point[] Wave =
    {
        new(9, 36), new(19, 36), new(24, 42), new(29, 22),
        new(35, 46), new(40, 36), new(47, 32), new(55, 34)
    };

    private static DrawingVisual CreateVisual()
    {
        var visual = new DrawingVisual();

        using (DrawingContext dc = visual.RenderOpen())
        {
            var background = new LinearGradientBrush(
                BackgroundTop, BackgroundBottom, new Point(0.5, 0), new Point(0.5, 1));
            background.Freeze();

            var borderBrush = new SolidColorBrush(BorderColor);
            borderBrush.Freeze();

            const double inset = 0.6;
            var rect = new Rect(inset, inset, DesignSize - inset * 2, DesignSize - inset * 2);
            const double radius = 14;

            dc.DrawRoundedRectangle(background, new Pen(borderBrush, 1.2), rect, radius, radius);

            var geometry = new StreamGeometry();
            using (StreamGeometryContext ctx = geometry.Open())
            {
                ctx.BeginFigure(Wave[0], isFilled: false, isClosed: false);
                ctx.PolyLineTo(Wave[1..], isStroked: true, isSmoothJoin: true);
            }
            geometry.Freeze();

            var waveBrush = new SolidColorBrush(WaveColor);
            waveBrush.Freeze();

            var pen = new Pen(waveBrush, 4.4)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            pen.Freeze();

            dc.DrawGeometry(null, pen, geometry);

            var dotBrush = new SolidColorBrush(DotColor);
            dotBrush.Freeze();
            dc.DrawEllipse(dotBrush, null, Wave[^1], 3.2, 3.2);
        }

        return visual;
    }

    public static BitmapSource Render(int size)
    {
        DrawingVisual visual = CreateVisual();

        double scale = size / DesignSize;
        visual.Transform = new ScaleTransform(scale, scale);

        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] EncodePng(int size)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Render(size)));

        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        return buffer.ToArray();
    }

    public static void SavePng(string path, int size)
    {
        using FileStream stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Render(size)));
        encoder.Save(stream);
    }

    /// <summary>写多尺寸 ICO：每帧用 PNG 压缩（Vista 以后都支持），16~256 各有独立栅格化结果。</summary>
    public static void SaveIco(string path, int[] sizes)
    {
        var frames = new List<(int Size, byte[] Png)>(sizes.Length);
        foreach (int size in sizes)
            frames.Add((size, EncodePng(size)));

        using FileStream stream = File.Create(path);
        using var writer = new BinaryWriter(stream);

        writer.Write((ushort)0);              // reserved
        writer.Write((ushort)1);              // type: icon
        writer.Write((ushort)frames.Count);

        int offset = 6 + 16 * frames.Count;
        foreach ((int size, byte[] png) in frames)
        {
            writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)0);            // palette
            writer.Write((byte)0);            // reserved
            writer.Write((ushort)1);          // planes
            writer.Write((ushort)32);         // bpp
            writer.Write(png.Length);
            writer.Write(offset);
            offset += png.Length;
        }

        foreach ((_, byte[] png) in frames)
            writer.Write(png);
    }
}
