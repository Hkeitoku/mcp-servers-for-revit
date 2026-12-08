using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RevitChatPrototype;

public sealed class PlanMarkup : FrameworkElement
{
    private static readonly Pen AnnotationPen = MakePen(Color.FromRgb(119, 56, 179), 2.5);
    private static readonly Brush RectangleFill = new SolidColorBrush(Color.FromArgb(52, 140, 74, 202));
    private static readonly Pen SelectedPen = MakePen(Color.FromRgb(114, 54, 180), 4);
    internal PlanAnnotationState Annotations { get; } = new();
    private BitmapSource? _image;
    private Point? _start;
    private Point _cursor;

    internal DrawingMode Mode { get; set; }
    internal bool HasImage => _image is not null;
    internal bool HasMarks => Annotations.Marks.Count > 0;
    internal event Action? Changed;

    internal void LoadImage(BitmapSource image)
    {
        _image = image;
        Annotations.Reset();
        Mode = DrawingMode.Rectangle;
        NotifyChange();
    }

    internal void SelectMark(int? id)
    {
        Annotations.Select(id);
        NotifyChange();
    }

    internal void RemoveMark(int id)
    {
        Annotations.Remove(id);
        NotifyChange();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var viewport = new Rect(RenderSize);
        dc.DrawRectangle(Brushes.WhiteSmoke, null, viewport);
        if (_image is null || viewport.IsEmpty || viewport.Width == 0 || viewport.Height == 0)
            return;

        var bounds = ImageBounds();
        dc.PushClip(new RectangleGeometry(bounds));
        dc.DrawImage(_image, bounds);
        foreach (var mark in Annotations.Marks)
            DrawAnnotation(dc, bounds, mark, mark == Annotations.Selected ? SelectedPen : AnnotationPen);

        if (_start is { } start)
        {
            var preview = new PlanLine(start, _cursor);
            DrawAnnotation(dc, bounds, new ImageAnnotation(0, Mode, preview), SelectedPen);
        }
        dc.Pop();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var bounds = ImageBounds();
        Point position = e.GetPosition(this);
        if (!bounds.Contains(position) || !CaptureMouse())
            return;

        _start = _cursor = ToImage(position, bounds);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_start is null || !IsMouseCaptured)
            return;

        _cursor = ToImage(e.GetPosition(this), ImageBounds());
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_start is not { } start || !IsMouseCaptured)
            return;

        var line = new PlanLine(start, ToImage(e.GetPosition(this), ImageBounds()));
        _start = null;
        ReleaseMouseCapture();
        CommitMark(Mode, line);
        InvalidateVisual();
        e.Handled = true;
    }

    internal void CommitMark(DrawingMode mode, PlanLine line)
    {
        if (Annotations.Commit(mode, line))
            NotifyChange();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _start = null;
        InvalidateVisual();
        base.OnLostMouseCapture(e);
    }

    private Rect ImageBounds()
    {
        if (_image is null || ActualWidth <= 0 || ActualHeight <= 0)
            return Rect.Empty;

        double scale = Math.Min(ActualWidth / _image.PixelWidth, ActualHeight / _image.PixelHeight);
        double width = _image.PixelWidth * scale;
        double height = _image.PixelHeight * scale;
        return new Rect((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height);
    }

    private Point ToImage(Point point, Rect bounds) =>
        new(Math.Clamp((point.X - bounds.X) / bounds.Width, 0, 1) * _image!.PixelWidth,
            Math.Clamp((point.Y - bounds.Y) / bounds.Height, 0, 1) * _image!.PixelHeight);

    private Point ToCanvas(Point p, Rect bounds) => new(bounds.X + p.X / _image!.PixelWidth * bounds.Width,
        bounds.Y + p.Y / _image.PixelHeight * bounds.Height);

    private void DrawAnnotation(DrawingContext dc, Rect bounds, ImageAnnotation annotation, Pen pen)
    {
        Point start = ToCanvas(annotation.Geometry.Start, bounds);
        Point end = ToCanvas(annotation.Geometry.End, bounds);
        switch (annotation.Mode)
        {
            case DrawingMode.Rectangle:
                dc.DrawRectangle(RectangleFill, pen, new Rect(start, end));
                break;
            case DrawingMode.Point:
                double radius = pen == SelectedPen ? 7 : 5;
                dc.DrawEllipse(pen.Brush, new Pen(Brushes.White, 1), end, radius, radius);
                break;
            case DrawingMode.Arrow:
                Vector along = end - start;
                if (along.Length < 1)
                    break;
                double size = Math.Min(12, along.Length / 2);
                along.Normalize();
                var across = new Vector(-along.Y, along.X);
                dc.DrawLine(pen, start, end);
                dc.DrawLine(pen, end, end - along * size + across * (size * .45));
                dc.DrawLine(pen, end, end - along * size - across * (size * .45));
                break;
        }
    }

    private void NotifyChange()
    {
        InvalidateVisual();
        Changed?.Invoke();
    }

    private static Pen MakePen(Color color, double thickness)
    {
        var pen = new Pen(new SolidColorBrush(color), thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();
        return pen;
    }
}
