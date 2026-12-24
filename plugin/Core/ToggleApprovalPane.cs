using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using revit_mcp_plugin.UI;

namespace revit_mcp_plugin.Core;

[Transaction(TransactionMode.Manual)]
public sealed class ToggleApprovalPane : IExternalCommand
{
	public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
	{
		//IL_002d: Unknown result type (might be due to invalid IL or missing references)
		//IL_0030: Unknown result type (might be due to invalid IL or missing references)
		DockablePane pane = commandData.Application.GetDockablePane(ApprovalDockablePaneProvider.PaneId);
		if (pane.IsShown())
		{
			pane.Hide();
		}
		else
		{
			pane.Show();
		}
		return (Result)0;
	}
}
