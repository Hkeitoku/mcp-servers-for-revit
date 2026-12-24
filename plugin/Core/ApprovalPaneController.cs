using Autodesk.Revit.UI;
using revit_mcp_plugin.UI;

namespace revit_mcp_plugin.Core;

public static class ApprovalPaneController
{
    private static UIApplication _uiApplication;

    public static void SetUIApplication(UIApplication uiApplication) => _uiApplication = uiApplication;

    public static void Clear() => _uiApplication = null;

    public static void ToggleHistoryPane()
    {
        if (_uiApplication == null) return;
        DockablePane pane = _uiApplication.GetDockablePane(ApprovalDockablePaneProvider.PaneId);
        if (pane.IsShown()) pane.Hide();
        else pane.Show();
    }
}
