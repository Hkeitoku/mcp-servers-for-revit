using System;
using Autodesk.Revit.UI;

namespace revit_mcp_plugin.UI;

public sealed class ApprovalDockablePaneProvider : IDockablePaneProvider
{
	public static readonly DockablePaneId PaneId = new DockablePaneId(new Guid("6B8F9A0D-3F2E-4B69-938F-CA8C2E72B619"));

	public void SetupDockablePane(DockablePaneProviderData data)
	{
		//IL_000e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0013: Unknown result type (might be due to invalid IL or missing references)
		//IL_0024: Expected Obj, but got Unknown
		data.FrameworkElement = new ApprovalDockablePaneView();
		data.InitialState = new DockablePaneState
		{
			DockPosition = (DockPosition)59421
		};
	}

	static ApprovalDockablePaneProvider()
	{
		//IL_000a: Unknown result type (might be due to invalid IL or missing references)
		//IL_0014: Expected Obj, but got Unknown
	}
}
