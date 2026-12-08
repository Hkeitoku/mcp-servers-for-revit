using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace RevitChatPrototype;

internal static class ChatIcon
{
    internal static Geometry? Outline { get; } = LoadOutline();

    internal static ImageSource? RenderRibbonImage(int pixels)
    {
        if (Outline is not { } outline)
            return null;

        var tile = new SolidColorBrush(Color.FromRgb(230, 240, 235));
        var stroke = new Pen(new SolidColorBrush(Color.FromRgb(24, 104, 94)), pixels == 16 ? 4.8 : 3.4)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            double scale = pixels / 64.0;
            drawing.PushTransform(new ScaleTransform(scale, scale));
            drawing.DrawRoundedRectangle(tile, null, new Rect(2, 2, 60, 60), 14, 14);
            drawing.DrawGeometry(null, stroke, outline);
            drawing.Pop();
        }

        var bitmap = new RenderTargetBitmap(pixels, pixels, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static Geometry? LoadOutline()
    {
        using var icon = typeof(ChatIcon).Assembly.GetManifestResourceStream("RevitChatPrototype.ChatMark.svg");
        if (icon is null || XDocument.Load(icon).Root?.Elements().FirstOrDefault()?.Attribute("d") is not { } path)
            return null;

        var outline = Geometry.Parse(path.Value);
        outline.Freeze();
        return outline;
    }
}
