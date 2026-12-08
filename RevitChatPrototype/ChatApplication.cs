using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System.Windows.Input;

namespace RevitChatPrototype;

public sealed class ChatApplication : IExternalApplication
{
    internal static readonly DockablePaneId PaneId = new(new Guid("F06D082E-253B-4118-AAF1-81668F74E342"));
    private RevitRequests? _requests;
    private ChatPane? _chatPane;

    public Result OnStartup(UIControlledApplication application)
    {
        _requests = new RevitRequests();
        _chatPane = new ChatPane(_requests);
        application.RegisterDockablePane(PaneId, "Revit チャット", _chatPane);

        RibbonPanel panel = application.CreateRibbonPanel("Revit チャット");
        var button = new PushButtonData("RevitChatPrototype.Show", "チャット",
            typeof(ChatApplication).Assembly.Location, typeof(ShowChat).FullName!)
        {
            ToolTip = "開いているCodexウィンドウに切り替えます。",
            LongDescription = "Shiftを押しながらクリックすると切り替え先を選び直せます。Ctrlを押しながらクリックするとRevitのチャットパネルを開きます。",
            LargeImage = ChatIcon.RenderRibbonImage(32),
            Image = ChatIcon.RenderRibbonImage(16)
        };
        panel.AddItem(button);
        return Result.Succeeded;
    }

    public Result OnShutdown(UIControlledApplication application)
    {
        _chatPane?.Dispose();
        _requests?.Dispose();
        return Result.Succeeded;
    }
}

[Transaction(TransactionMode.ReadOnly)]
public sealed class ShowChat : IExternalCommand
{
    private static CodexWindow? _preferredWindow;

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            commandData.Application.GetDockablePane(ChatApplication.PaneId).Show();
            return Result.Succeeded;
        }

        var windows = CodexWindows.Find();
        if (windows.Count == 0)
        {
            commandData.Application.GetDockablePane(ChatApplication.PaneId).Show();
            TaskDialog.Show("Revit チャット", "Codexのウィンドウを開いてから、リボンの［チャット］を押すと切り替えられます。");
            return Result.Succeeded;
        }

        var preferred = windows.FirstOrDefault(window =>
            window.Handle == _preferredWindow?.Handle && window.ProcessId == _preferredWindow?.ProcessId);
        var target = (Keyboard.Modifiers & ModifierKeys.Shift) != 0
            ? CodexWindows.Choose(commandData.Application.MainWindowHandle, windows)
            : preferred ?? (windows.Count == 1 ? windows[0] :
                CodexWindows.Choose(commandData.Application.MainWindowHandle, windows));
        if (target is null)
            return Result.Cancelled;

        _preferredWindow = target;
        if (!CodexWindows.Activate(target))
            TaskDialog.Show("Revit チャット", "Codexを前面に表示できませんでした。ウィンドウが開いているか確認してください。");
        return Result.Succeeded;
    }
}
