using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitChatPrototype;

internal static class RevitTargetActions
{
    private static readonly List<(Document Document, string Key)> Documents = [];

    public static RevitTarget Capture(UIApplication app)
    {
        var ui = ActiveProject(app);
        var elements = ui.Selection.GetElementIds().Select(id => ui.Document.GetElement(id))
            .OfType<Element>().Where(element => element is not ElementType)
            .OrderBy(element => element.Id.Value).ToArray();
        if (elements.Length == 0)
            throw new ChatException("Revitで部材を選択してから対象に追加してください。");
        return MakeTarget(ui.Document, elements);
    }

    public static RevitTarget MakeTarget(Document doc, IReadOnlyList<Element> elements) =>
        new(ModelKey(doc), doc.Title, elements.All(element => element is Wall) ? "壁" : "部材",
            elements.Select(element => new RevitElementRef(element.Id.Value, element.UniqueId)).ToArray());

    public static string Select(UIApplication app, RevitTarget target)
    {
        var ui = RequireModel(app, target);
        var elements = Resolve(ui.Document, target);
        ui.Selection.SetElementIds(elements.Select(element => element.Id).ToArray());
        return $"{target.Label}{elements.Length}件をRevitで選択しました。";
    }

    public static RevitActionResult MeasureWalls(UIApplication app, RevitTarget target)
    {
        var walls = RequireWalls(RequireModel(app, target).Document, target);
        double total = 0;
        foreach (var wall in walls)
        {
            var length = wall.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH);
            if (length?.HasValue != true)
                throw new ChatException($"壁 {wall.Id.Value} の長さを取得できません。");
            total += UnitUtils.ConvertFromInternalUnits(length.AsDouble(), UnitTypeId.Millimeters);
        }
        return new RevitActionResult($"壁{walls.Length}本の合計長さは {total:N1} mm です。", target);
    }

    public static WallHeightPreview PrepareHeight(UIApplication app, RevitTarget target, double millimeters)
    {
        if (!double.IsFinite(millimeters) || millimeters <= 0)
            throw new ChatException("壁の高さは0より大きい寸法を指定してください。");
        var doc = RequireModel(app, target).Document;
        var walls = RequireWalls(doc, target);
        if (doc.IsReadOnly)
            throw new ChatException("読み取り専用のモデルです。");
        var previous = walls.Select(wall => HeightParameter(wall).AsDouble()).ToArray();
        var old = previous.Select(value => UnitUtils.ConvertFromInternalUnits(value, UnitTypeId.Millimeters)).ToArray();
        string before = old.Max() - old.Min() < 0.1 ? $"{old[0]:g} mm" : $"{old.Min():g}～{old.Max():g} mm";
        return new WallHeightPreview(target, millimeters, previous,
            $"「{target.DocumentTitle}」の壁{walls.Length}本\n高さ {before} → {millimeters:g} mm");
    }

    public static RevitActionResult ApplyHeight(UIApplication app, WallHeightPreview preview)
    {
        var doc = RequireModel(app, preview.Target).Document;
        var walls = RequireWalls(doc, preview.Target);
        var parameters = walls.Select(HeightParameter).ToArray();
        if (doc.IsReadOnly || parameters.Where((parameter, index) =>
            Math.Abs(parameter.AsDouble() - preview.PreviousInternal[index]) > 1e-8).Any())
            throw new ChatException("確認後にモデルが変わりました。高さの指示を送り直してください。");

        double next = UnitUtils.ConvertToInternalUnits(preview.NewMillimeters, UnitTypeId.Millimeters);
        using var tx = new Transaction(doc, "チャットから壁の高さを変更");
        if (tx.Start() != TransactionStatus.Started)
            throw new ChatException("壁の編集を開始できませんでした。");
        foreach (var parameter in parameters)
        {
            if (Math.Abs(parameter.AsDouble() - next) > 1e-8 && !parameter.Set(next))
                throw new ChatException("高さを変更できない壁があります。変更を取り消しました。");
        }
        if (tx.Commit() != TransactionStatus.Committed)
            throw new ChatException("Revitが変更を確定できませんでした。");
        return new RevitActionResult($"壁{walls.Length}本の高さを {preview.NewMillimeters:g} mm にしました。", preview.Target);
    }

    private static Parameter HeightParameter(Wall wall)
    {
        var height = wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM);
        if (wall.Pinned || wall.GroupId != ElementId.InvalidElementId || wall.WallType.Kind != WallKind.Basic ||
            wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)?.AsElementId() != ElementId.InvalidElementId ||
            wall.get_Parameter(BuiltInParameter.WALL_TOP_IS_ATTACHED)?.AsInteger() == 1 ||
            wall.get_Parameter(BuiltInParameter.WALL_BOTTOM_IS_ATTACHED)?.AsInteger() == 1 ||
            height is not { IsReadOnly: false, HasValue: true })
            throw new ChatException($"壁 {wall.Id.Value} は編集できません。固定・グループ化されておらず、上下がアタッチされていない、上部拘束なしの基本壁を選んでください。");
        return height;
    }

    private static Wall[] RequireWalls(Document doc, RevitTarget target) =>
        Resolve(doc, target).Select(element => element as Wall
            ?? throw new ChatException("壁だけを対象に選び直してください。")).ToArray();

    private static Element[] Resolve(Document doc, RevitTarget target) =>
        target.Elements.Select(reference => doc.GetElement(reference.UniqueId) is { } element && element.Id.Value == reference.Id
            ? element : throw new ChatException($"部材 {reference.Id} は現在のモデルにありません。対象を選び直してください。"))
            .ToArray();

    private static UIDocument ActiveProject(UIApplication app) =>
        app.ActiveUIDocument is { } ui && !ui.Document.IsFamilyDocument
            ? ui : throw new ChatException("Revitのプロジェクトを開いてください。");

    private static UIDocument RequireModel(UIApplication app, RevitTarget target)
    {
        var ui = ActiveProject(app);
        if (ModelKey(ui.Document) != target.ModelKey)
            throw new ChatException("この結果を作ったRevitモデルを、このセッションで開いてから選択してください。");
        return ui;
    }

    private static string ModelKey(Document doc)
    {
        Documents.RemoveAll(entry => !entry.Document.IsValidObject);
        foreach (var entry in Documents)
            if (doc.Equals(entry.Document) ||
                (!string.IsNullOrEmpty(doc.PathName) &&
                 string.Equals(doc.PathName, entry.Document.PathName, StringComparison.OrdinalIgnoreCase) &&
                 doc.ProjectInformation?.UniqueId == entry.Document.ProjectInformation?.UniqueId))
                return entry.Key;
        string key = Guid.NewGuid().ToString("N");
        Documents.Add((doc, key));
        return key;
    }
}
