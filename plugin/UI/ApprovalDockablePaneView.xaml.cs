using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Autodesk.Revit.UI;
using revit_mcp_plugin.Core;

namespace revit_mcp_plugin.UI;

public partial class ApprovalDockablePaneView : Page, IComponentConnector
{
    private readonly ObservableCollection<WriteApprovalProposal> _items = new();
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _agentFrameTimer;
    private string _latestScriptId;
    private string _scriptLanguage = "C#";
    private bool _agentMotionActive;
    private int _agentFrameIndex;

    public ApprovalDockablePaneView()
    {
        InitializeComponent();
        ProposalList.ItemsSource = _items;
        SetWorkspace(0);
        RefreshProposals();
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _refreshTimer.Tick += (_, _) => RefreshProposals();
        _refreshTimer.Start();
        _agentFrameTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _agentFrameTimer.Tick += (_, _) => AdvanceAgentFrame();
        Unloaded += (_, _) => _refreshTimer.Stop();
        Unloaded += (_, _) => _agentFrameTimer.Stop();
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
        SetAgentMotion(proposals.Any(item => item.Status is "実行中" or "自動実行中"));
        UpdateScriptMonitor(proposals);
    }

    private void SetAgentMotion(bool active)
    {
        AgentIdleCanvas.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        AgentMotionCanvas.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (_agentMotionActive == active) return;
        _agentMotionActive = active;
        _agentFrameIndex = 0;
        AgentFrameImage.Source = LoadAgentFrame(_agentFrameIndex);
        if (active) _agentFrameTimer.Start();
        else _agentFrameTimer.Stop();
    }

    private void AdvanceAgentFrame()
    {
        _agentFrameIndex = (_agentFrameIndex + 1) % 6;
        AgentFrameImage.Source = LoadAgentFrame(_agentFrameIndex);
    }

    private static BitmapImage LoadAgentFrame(int index)
    {
        return new BitmapImage(new Uri($"pack://application:,,,/revit_mcp_plugin;component/UI/Assets/agent-frames/frame-{index}.png", UriKind.Absolute));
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

    private void LanguageSwitch_Click(object sender, MouseButtonEventArgs e)
    {
        SetScriptLanguage(sender == PythonSwitch ? "Python" : "C#");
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

    private void SetScriptLanguage(string language)
    {
        _scriptLanguage = language;
        Brush active = new SolidColorBrush(Color.FromRgb(114, 230, 138));
        Brush inactive = new SolidColorBrush(Color.FromRgb(108, 112, 122));
        CSharpSwitch.Foreground = language == "C#" ? active : inactive;
        PythonSwitch.Foreground = language == "Python" ? active : inactive;
        var glow = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = Color.FromRgb(114, 230, 138),
            BlurRadius = 10,
            ShadowDepth = 0,
            Opacity = 0.9
        };
        CSharpSwitch.Effect = language == "C#" ? glow : null;
        PythonSwitch.Effect = language == "Python" ? glow : null;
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
            ScriptResultDisplay.Text = $"実行する{_scriptLanguage}コードがありません。コードを貼り付けてください。";
            return;
        }

        ScriptResultDisplay.Text = _scriptLanguage == "Python"
            ? "Pythonをローカル実行中…\nこれはDynamoではなく、PCのPythonで実行します。"
            : "C#をRevitで実行中…\nHistory only のため、この操作は自動実行されます。";
        SetAgentMotion(true);
        try
        {
            string response = _scriptLanguage == "Python"
                ? await RunPythonAsync(code)
                : await Task.Run(() => SocketService.Instance.ExecuteScriptFromUi(ScriptPurposeInput.Text, code));
            ScriptResultDisplay.Text = response;
            if (_scriptLanguage == "C#") RefreshProposals();
        }
        catch (Exception ex)
        {
            ScriptResultDisplay.Text = "実行エラー: " + ex.Message;
        }
        finally
        {
            SetAgentMotion(false);
        }
    }

    private static async Task<string> RunPythonAsync(string code)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "python",
            Arguments = "-u -",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start()) return "Pythonを起動できませんでした。";
        }
        catch (Exception ex)
        {
            return "Pythonを起動できませんでした。PATHにPythonを追加してください。\n" + ex.Message;
        }

        await process.StandardInput.WriteAsync(code);
        await process.StandardInput.FlushAsync();
        process.StandardInput.Close();

        Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
        Task<string> errorTask = process.StandardError.ReadToEndAsync();
        Task completedTask = Task.Run(() => process.WaitForExit(30000));
        await Task.WhenAll(outputTask, errorTask, completedTask);

        if (!process.HasExited)
        {
            try { process.Kill(); } catch { }
            return "Pythonが30秒以内に終了しませんでした。";
        }

        string output = outputTask.Result;
        string error = errorTask.Result;
        return process.ExitCode == 0
            ? (string.IsNullOrWhiteSpace(output) ? "Python実行完了（出力なし）" : output)
            : $"Python実行エラー（終了コード {process.ExitCode}）\n{error}{output}";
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
