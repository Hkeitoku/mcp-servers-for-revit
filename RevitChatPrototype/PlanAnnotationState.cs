using System.Windows;

namespace RevitChatPrototype;

internal enum DrawingMode { Rectangle, Point, Arrow }

internal readonly record struct PlanLine(Point Start, Point End)
{
    public double Length => (End - Start).Length;
}

internal sealed record ImageAnnotation(int Id, DrawingMode Mode, PlanLine Geometry)
{
    public string Label => Mode switch
    {
        DrawingMode.Rectangle => $"矩形 {Id}",
        DrawingMode.Point => $"点 {Id}",
        DrawingMode.Arrow => $"矢印 {Id}",
        _ => $"印 {Id}"
    };
}

internal sealed class PlanAnnotationState
{
    private readonly List<ImageAnnotation> _marks = [];
    private int _lastId;
    public IReadOnlyList<ImageAnnotation> Marks => _marks;
    public ImageAnnotation? Selected { get; private set; }

    public void Reset()
    {
        _marks.Clear();
        Selected = null;
        _lastId = 0;
    }

    public bool Commit(DrawingMode mode, PlanLine line)
    {
        if (mode == DrawingMode.Rectangle &&
            (Math.Abs(line.End.X - line.Start.X) < 2 || Math.Abs(line.End.Y - line.Start.Y) < 2))
            return false;
        if (mode != DrawingMode.Point && line.Length < 2)
            return false;
        var mark = new ImageAnnotation(++_lastId, mode, line);
        _marks.Add(mark);
        Selected = mark;
        return true;
    }

    public void Select(int? id) => Selected = _marks.Find(mark => mark.Id == id);

    public void Remove(int id)
    {
        _marks.RemoveAll(mark => mark.Id == id);
        if (Selected?.Id == id)
            Selected = null;
    }

}
