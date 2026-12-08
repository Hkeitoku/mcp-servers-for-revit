using Autodesk.Revit.UI;

namespace RevitChatPrototype;

internal sealed class RevitRequests : IExternalEventHandler, IDisposable
{
    private readonly ExternalEvent _event;
    private (Action<UIApplication> Run, Action Cancel)? _request;

    public RevitRequests() => _event = ExternalEvent.Create(this);

    public Task<string> ReadAsync() => RunAsync(application =>
    {
        var view = application.ActiveUIDocument?.ActiveView;
        return view is null
            ? "現在のビューがありません。Revitでプロジェクトとビューを開いてください。"
            : $"現在のビューは「{view.Name}」です。\n種類　{view.ViewType}\nビュー ID　{view.Id.Value}";
    });

    public Task<RevitTarget> CaptureSelectionAsync() => RunAsync(RevitTargetActions.Capture);
    public Task<string> SelectResultAsync(RevitTarget target) => RunAsync(app => RevitTargetActions.Select(app, target));
    public Task<RevitActionResult> MeasureWallsAsync(RevitTarget target) => RunAsync(app => RevitTargetActions.MeasureWalls(app, target));
    public Task<WallHeightPreview> PrepareHeightAsync(RevitTarget target, double millimeters) =>
        RunAsync(app => RevitTargetActions.PrepareHeight(app, target, millimeters));
    public Task<RevitActionResult> ApplyHeightAsync(WallHeightPreview preview) =>
        RunAsync(app => RevitTargetActions.ApplyHeight(app, preview));

    private Task<T> RunAsync<T>(Func<UIApplication, T> action)
    {
        if (_request is not null)
            throw new ChatException("Revitで前の操作を実行中です。");

        var request = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _request = (app =>
        {
            try { request.SetResult(action(app)); }
            catch (Exception ex) { request.SetException(ex); }
        }, () => request.TrySetCanceled());
        try
        {
            if (_event.Raise() == ExternalEventRequest.Accepted)
                return request.Task;
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Revit can reject requests while closing or while an API context is unavailable.
        }

        _request = null;
        throw new ChatException("Revitが操作を受け付けませんでした。現在の操作を終えてから再試行してください。");
    }

    public void Execute(UIApplication application)
    {
        var pending = _request;
        _request = null;
        pending?.Run(application);
    }

    public string GetName() => "Revit チャットの操作";

    public void Dispose()
    {
        _request?.Cancel();
        _request = null;
        _event.Dispose();
    }
}
