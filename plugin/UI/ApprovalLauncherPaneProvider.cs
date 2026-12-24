using System;
using Autodesk.Revit.UI;

namespace revit_mcp_plugin.UI;

public sealed class ApprovalLauncherPaneProvider : IDockablePaneProvider
{
    public static readonly DockablePaneId PaneId = new DockablePaneId(new Guid("A1B7B4B0-2E1D-4E26-9C32-7A5A9F1D0C44"));

    public void SetupDockablePane(DockablePaneProviderData data)
    {
        data.FrameworkElement = new ApprovalLauncherView();
        data.InitialState = new DockablePaneState
        {
            DockPosition = DockPosition.Bottom
        };
    }
}
