using System.Windows;
using System.Windows.Controls;
using revit_mcp_plugin.Core;

namespace revit_mcp_plugin.UI;

public partial class ApprovalLauncherView : UserControl
{
    public ApprovalLauncherView()
    {
        InitializeComponent();
    }

    private void OpenHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        ApprovalPaneController.ToggleHistoryPane();
    }
}
