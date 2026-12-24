using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Autodesk.Revit.UI;
using revit_mcp_plugin.Core;

namespace revit_mcp_plugin.UI;

public partial class ApprovalDockablePaneView : UserControl, IComponentConnector
{
    private readonly ObservableCollection<WriteApprovalProposal> _items = new();
    private readonly DispatcherTimer _refreshTimer;
    private string _latestScriptId;

    public ApprovalDockablePaneView()
    {
        InitializeComponent();
        ProposalList.ItemsSource = _items;
        SetWorkspace(0);
        RefreshProposals();
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _refreshTimer.Tick += (_, _) => RefreshProposals();
        _refreshTimer.Start();
        Unloaded += (_, _) => _refreshTimer.Stop();
    }

    private void RefreshProposals()
    {
        string selectedId = (ProposalList.SelectedItem as WriteApprovalProposal)?.ProposalId;
        List<WriteApprovalProposal> proposals = WriteApprovalCoordinator.Instance.GetProposals();
        AiUndoService.UndoState undoState = AiUndoService.Instance.GetState();
        _items.Clear();

        foreach (WriteApprovalProposal proposal in proposals.OrderByDescending(item => item.CreatedAt))
        {
            bool isLatest = proposal.ProposalId == undoState.ProposalId;
            bool finished = proposal.Status is "完了" or "自動完了" or "失敗" or "自動失敗";
            proposal.CanUndo = isLatest && undoState.CanUndo;
            proposal.CanRedo = isLatest && undoState.CanRedo;
            proposal.UndoActionEnabled = isLatest && finished;
            proposal.RedoActionEnabled = isLatest && finished;
            proposal.UndoToolTip = proposal.CanUndo ? undoState.Message : "最新のAI操作だけがUndo対象です。";
            proposal.RedoToolTip = proposal.CanRedo ? undoState.Message : "直前にUndoした最新操作だけがRedo対象です。";
            if (isLatest) proposal.UndoStatus = undoState.Message;
            _items.Add(proposal);
        }

        if (!string.IsNullOrWhiteSpace(selectedId))
        {
            ProposalList.SelectedItem = _items.FirstOrDefault(item => item.ProposalId == selectedId);
        }

        PendingCountText.Text = $"history only · {_items.Count}件 · 承認待ち {WriteApprovalCoordinator.Instance.PendingCount}件";
        UpdateScriptMonitor(proposals);
    }

    private void ProposalList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // The selected history item is intentionally kept compact; the full request is shown in the result area.
        if (ProposalList.SelectedItem is WriteApprovalProposal proposal)
        {
            ScriptResultDisplay.Text = FormatProposal(proposal);
        }
    }

    private void WorkspaceSwitch_Click(object sender, MouseButtonEventArgs e)
    {
        SetWorkspace(sender == ScriptSwitch ? 1 : 0);
    }

    private void SetWorkspace(int index)
    {
        WorkspaceTabs.SelectedIndex = index;
        Brush active = new SolidColorBrush(Color.FromRgb(114, 230, 138));
        Brush inactive = new SolidColorBrush(Color.FromRgb(108, 112, 122));
        HistorySwitch.Foreground = index == 0 ? active : inactive;
        ScriptSwitch.Foreground = index == 1 ? active : inactive;
        var glow = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = Color.FromRgb(114, 230, 138),
            BlurRadius = 10,
            ShadowDepth = 0,
            Opacity = 0.9
        };
        HistorySwitch.Effect = index == 0 ? glow : null;
        ScriptSwitch.Effect = index == 1 ? glow : null;
    }

    private void UpdateScriptMonitor(List<WriteApprovalProposal> proposals)
    {
        WriteApprovalProposal latest = proposals
            .Where(item => item.Method == "send_code_to_revit")
            .OrderByDescending(item => item.CreatedAt)
            .FirstOrDefault();
        if (latest == null) return;

        if (_latestScriptId != latest.ProposalId)
        {
            _latestScriptId = latest.ProposalId;
            try
            {
                JObject args = JObject.Parse(latest.ParametersJson ?? "{}");
                ScriptPurposeInput.Text = args["purpose"]?.Value<string>() ?? "AIから受け取ったスクリプト";
                ScriptCodeInput.Text = args["code"]?.Value<string>() ?? "";
            }
            catch { }
        }

        ScriptResultDisplay.Text = FormatProposal(latest);
    }

    private static string FormatProposal(WriteApprovalProposal proposal)
    {
        string result = proposal.ResultJson;
        if (!string.IsNullOrWhiteSpace(result))
        {
            try { result = JToken.Parse(result).ToString(Formatting.Indented); } catch { }
        }

        return $"[{proposal.Status}] {proposal.Title}\n{proposal.Summary}\n{proposal.CreatedAt.ToLocalTime():yyyy/MM/dd HH:mm:ss}\n\n{(string.IsNullOrWhiteSpace(proposal.Error) ? result : "エラー: " + proposal.Error)}";
    }

    private void ProposalUndo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: WriteApprovalProposal proposal } && proposal.UndoActionEnabled)
        {
            bool accepted = AiUndoService.Instance.RequestUndo(proposal.ProposalId, out string message);
            proposal.UndoStatus = accepted ? "UndoをRevitに要求しました。" : message;
            RefreshProposals();
        }
    }

    private void ProposalRedo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: WriteApprovalProposal proposal } && proposal.RedoActionEnabled)
        {
            bool accepted = AiUndoService.Instance.RequestRedo(proposal.ProposalId, out string message);
            proposal.UndoStatus = accepted ? "RedoをRevitに要求しました。" : message;
            RefreshProposals();
        }
    }

    private void ExportHistoryLink_Click(object sender, MouseButtonEventArgs e)
    {
        ExportHistory_Click(sender, e);
    }

    private async void ScriptCodeInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        e.Handled = true;
        await RunScriptAsync();
    }

    private async Task RunScriptAsync()
    {
        string code = ScriptCodeInput.Text;
        if (string.IsNullOrWhiteSpace(code))
        {
            ScriptResultDisplay.Text = "実行するC#コードがありません。.csを開くか、コードを貼り付けてください。";
            return;
        }

        ScriptResultDisplay.Text = "実行中…\nHistory only のため、この操作は自動実行されます。";
        try
        {
            string response = await Task.Run(() => SocketService.Instance.ExecuteScriptFromUi(ScriptPurposeInput.Text, code));
            ScriptResultDisplay.Text = response;
            RefreshProposals();
        }
        catch (Exception ex)
        {
            ScriptResultDisplay.Text = "実行エラー: " + ex.Message;
        }
    }

    private void ExportHistory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "今回のRevit起動中のAI操作履歴をCSVに書き出し",
            Filter = "CSVファイル (*.csv)|*.csv",
            DefaultExt = ".csv",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = "RevitMCP履歴_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        try
        {
            int count = WriteApprovalCoordinator.Instance.ExportAuditCsv(dialog.FileName);
            TaskDialog.Show("Revit MCP", $"{count}件の履歴を書き出しました。\n{dialog.FileName}");
        }
        catch (Exception ex)
        {
            TaskDialog.Show("Revit MCP", "履歴を書き出せませんでした。\n" + ex.Message);
        }
    }
}
