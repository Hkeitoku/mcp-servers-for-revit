using System;
using Autodesk.Revit.UI;
using System.Windows;
using System.Windows.Media;
using Autodesk.Revit.UI.Events;
using revit_mcp_plugin.UI;
using System.Reflection;
using System.Windows.Media.Imaging;



namespace revit_mcp_plugin.Core
{
    public class Application : IExternalApplication
    {
        private PushButton _approvalButton;
        private UIApplication _uiApplication;
        private bool _launcherShown;
        private bool _consentCheckCompleted;

        public Result OnStartup(UIControlledApplication application)
        {
            AiUndoService.Instance.Initialize(application);
            application.RegisterDockablePane(ApprovalDockablePaneProvider.PaneId, "Revit MCP", new ApprovalDockablePaneProvider());
            application.RegisterDockablePane(ApprovalLauncherPaneProvider.PaneId, "MCP履歴", new ApprovalLauncherPaneProvider());
            ApprovalPromptService.Initialize();
            RibbonPanel mcpPanel = application.CreateRibbonPanel("Revit MCP Plugin");

            PushButtonData pushButtonData = new PushButtonData("ID_EXCMD_TOGGLE_REVIT_MCP", "Revit MCP\r\n Switch",
                Assembly.GetExecutingAssembly().Location, "revit_mcp_plugin.Core.MCPServiceConnection");
            pushButtonData.ToolTip = "Open / Close mcp server";
            pushButtonData.Image = new BitmapImage(new Uri("/RevitMCPPlugin;component/Core/Ressources/icon-16-HOST.png", UriKind.RelativeOrAbsolute));
            pushButtonData.LargeImage = new BitmapImage(new Uri("/RevitMCPPlugin;component/Core/Ressources/icon-32.png", UriKind.RelativeOrAbsolute));
            mcpPanel.AddItem(pushButtonData);

            PushButtonData mcp_settings_pushButtonData = new PushButtonData("ID_EXCMD_MCP_SETTINGS", "Settings",
                Assembly.GetExecutingAssembly().Location, "revit_mcp_plugin.Core.Settings");
            mcp_settings_pushButtonData.ToolTip = "MCP Settings";
            mcp_settings_pushButtonData.Image = new BitmapImage(new Uri("/RevitMCPPlugin;component/Core/Ressources/settings-16.png", UriKind.RelativeOrAbsolute));
            mcp_settings_pushButtonData.LargeImage = new BitmapImage(new Uri("/RevitMCPPlugin;component/Core/Ressources/settings-32.png", UriKind.RelativeOrAbsolute));
            mcpPanel.AddItem(mcp_settings_pushButtonData);

            PushButtonData approvalButtonData = new PushButtonData("ID_EXCMD_MCP_APPROVAL", "MCP履歴",
                Assembly.GetExecutingAssembly().Location, "revit_mcp_plugin.Core.ToggleApprovalPane");
            approvalButtonData.ToolTip = "MCPの実行履歴とAIターミナルを表示します。";
            ImageSource approvalIcon = CreateApprovalIcon();
            approvalButtonData.Image = approvalIcon;
            approvalButtonData.LargeImage = approvalIcon;
            _approvalButton = mcpPanel.AddItem(approvalButtonData) as PushButton;
            application.Idling += ShowConsentOnce;
            application.Idling += UpdateApprovalButton;

            return Result.Succeeded;
        }

        private void ShowLauncherPaneOnce(object sender, IdlingEventArgs args)
        {
            if (_launcherShown) return;

            try
            {
                UIApplication uiApplication = sender as UIApplication;
                if (uiApplication == null) return;
                _uiApplication = uiApplication;
                uiApplication.GetDockablePane(ApprovalLauncherPaneProvider.PaneId).Show();
                _launcherShown = true;
            }
            catch
            {
                // Revit may not have finished creating the docking host yet; retry on the next Idling event.
            }
        }

        private void UpdateApprovalButton(object sender, IdlingEventArgs args)
        {
            if (_approvalButton == null) return;

            int pending = WriteApprovalCoordinator.Instance.PendingCount;
            string text = pending > 0 ? $"MCP履歴 ({pending})" : "MCP履歴";
            if (_approvalButton.ItemText != text)
            {
                _approvalButton.ItemText = text;
            }
        }

        private void ShowConsentOnce(object sender, IdlingEventArgs args)
        {
            if (_consentCheckCompleted) return;
            _consentCheckCompleted = true;
            ConsentPromptService.ShowIfNeeded();
        }

        private static ImageSource CreateApprovalIcon()
        {
            DrawingGroup drawing = new DrawingGroup();
            drawing.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 32, 32))));
            drawing.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(34, 126, 206)),
                new Pen(Brushes.White, 1.2), Geometry.Parse("M 16,2 L 28,7 L 27,17 C 26,24 21,28 16,30 C 11,28 6,24 5,17 L 4,7 Z")));
            drawing.Children.Add(new GeometryDrawing(null, new Pen(Brushes.White, 3.2)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            }, Geometry.Parse("M 10,16 L 14,20 L 22,12")));

            DrawingImage image = new DrawingImage(drawing);
            image.Freeze();
            return image;
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            application.Idling -= UpdateApprovalButton;
            application.Idling -= ShowConsentOnce;
            ApprovalPromptService.Shutdown();
            AiUndoService.Instance.Shutdown(application);
            try
            {
                if (SocketService.Instance.IsRunning)
                {
                    SocketService.Instance.Stop();
                }
            }
            catch { }
            ApprovalPaneController.Clear();
            _uiApplication = null;

            return Result.Succeeded;
        }
    }
}
