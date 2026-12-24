using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Autodesk.Revit.UI;
using revit_mcp_plugin.Core;

namespace revit_mcp_plugin.UI;

public partial class ApprovalDockablePaneView : UserControl, IComponentConnector
{
	private readonly ObservableCollection<WriteApprovalProposal> _items = new ObservableCollection<WriteApprovalProposal>();

	private readonly DispatcherTimer _refreshTimer;

	private bool _initializing = true;

	public ApprovalDockablePaneView()
	{
		//IL_0069: Unknown result type (might be due to invalid IL or missing references)
		//IL_006e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0088: Expected Obj, but got Unknown
		InitializeComponent();
		ProposalList.ItemsSource = _items;
		UpdateModeDescription(WriteApprovalCoordinator.Instance.Mode);
		_initializing = false;
		RefreshProposals();
		_refreshTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromSeconds(1.0)
		};
		_refreshTimer.Tick += (object sender, EventArgs args) =>
		{
			RefreshProposals();
		};
		_refreshTimer.Start();
		Unloaded += (object sender, RoutedEventArgs args) =>
		{
			_refreshTimer.Stop();
		};
	}

	private void RefreshProposals()
	{
		string[] selectedIds = (from WriteApprovalProposal writeApprovalProposal in ProposalList.SelectedItems
			select writeApprovalProposal.ProposalId).ToArray();
		List<WriteApprovalProposal> proposals = WriteApprovalCoordinator.Instance.GetProposals();
		AiUndoService.UndoState undoState = AiUndoService.Instance.GetState();
		_items.Clear();
		foreach (WriteApprovalProposal proposal in proposals)
		{
			bool isLatestUndoTarget = proposal.ProposalId == undoState.ProposalId;
			proposal.CanUndo = isLatestUndoTarget && undoState.CanUndo;
			proposal.CanRedo = isLatestUndoTarget && undoState.CanRedo;
			bool isFinished = proposal.Status == "完了" || proposal.Status == "自動完了" || proposal.Status == "失敗" || proposal.Status == "自動失敗";
			// Keep the latest row's arrows clickable even when native Undo/Redo is
			// unavailable. The service rejects unsafe requests and returns the exact
			// reason, which is shown inline instead of silently swallowing the click.
			proposal.UndoActionEnabled = isLatestUndoTarget && isFinished;
			proposal.RedoActionEnabled = isLatestUndoTarget && isFinished;
			proposal.UndoToolTip = proposal.CanUndo
				? undoState.Message
				: isLatestUndoTarget && undoState.CanRedo
					? "Undo済みのこのAI操作をやり直します。"
					: isLatestUndoTarget && !string.IsNullOrWhiteSpace(undoState.Message)
						? undoState.Message
						: "この履歴は現在のUndo/Redo対象ではありません。対象にできるのは最新のAI操作だけです。";
			proposal.RedoToolTip = proposal.CanRedo
				? undoState.Message
				: isLatestUndoTarget && undoState.CanUndo
					? "先にこの操作をUndoすると、やり直しができます。"
					: isLatestUndoTarget && !string.IsNullOrWhiteSpace(undoState.Message)
						? undoState.Message
						: "この履歴は現在のUndo/Redo対象ではありません。Redoできるのは直前にUndoした最新のAI操作だけです.";
			if (isLatestUndoTarget)
			{
				proposal.UndoStatus = undoState.Message;
			}
			_items.Add(proposal);
		}
		string[] array = selectedIds;
		foreach (string id in array)
		{
			WriteApprovalProposal item = _items.FirstOrDefault((WriteApprovalProposal writeApprovalProposal) => writeApprovalProposal.ProposalId == id);
			if (item != null)
			{
				ProposalList.SelectedItems.Add(item);
			}
		}
		if (ProposalList.SelectedItems.Count == 0)
		{
			WriteApprovalProposal pending = _items.FirstOrDefault((WriteApprovalProposal writeApprovalProposal) => writeApprovalProposal.Status == "承認待ち");
			if (pending != null)
			{
				ProposalList.SelectedItem = pending;
			}
		}
		PendingCountText.Text = "承認待ち " + WriteApprovalCoordinator.Instance.PendingCount + " 件";
		UpdateSelectedDetails();
		UpdateScriptMonitor(proposals, WriteApprovalCoordinator.Instance.Mode);
	}

	private void ProposalList_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		UpdateSelectedDetails();
	}

	private void UpdateScriptMonitor(List<WriteApprovalProposal> proposals, WriteApprovalMode mode)
	{
		ScriptModeDescription.Text = mode switch
		{
			WriteApprovalMode.AskEveryChange => "現在のモード：常に承認 — AIのC#コードは実行前に個別承認が必要です。",
			WriteApprovalMode.ReviewHighRisk => "現在のモード：高リスクのみ承認 — 任意C#コードは高リスクのため、実行前に個別承認が必要です。",
			WriteApprovalMode.FullAccess => "現在のモード：フルアクセス — AIが送信したC#コードも自動実行されます。このRevitセッション中のみ有効です。",
			WriteApprovalMode.HistoryOnly => "現在の設定：自動実行 — 承認は行わず、実行履歴だけを表示します。",
			_ => "承認モードを確認できません。"
		};

		WriteApprovalProposal latest = proposals
			.Where(item => item.Method == "send_code_to_revit")
			.OrderByDescending(item => item.CreatedAt)
			.FirstOrDefault();
		if (latest == null)
		{
			ScriptStatusDisplay.Text = "AIからのスクリプトはまだありません。AIにRevit用C#コードの作成・実行を依頼すると、ここに表示されます。";
			ScriptPurposeDisplay.Clear();
			ScriptCodeDisplay.Clear();
			ScriptResultDisplay.Clear();
			return;
		}

		JObject args = null;
		try { args = JObject.Parse(latest.ParametersJson ?? "{}"); }
		catch { }
		string purpose = args?["purpose"]?.Value<string>();
		if (string.IsNullOrWhiteSpace(purpose))
		{
			const string marker = " · 任意C#コード";
			string summary = latest.Summary ?? "";
			int markerIndex = summary.IndexOf(marker, StringComparison.Ordinal);
			purpose = markerIndex >= 0 ? summary.Substring(0, markerIndex) : summary;
		}

		ScriptStatusDisplay.Text = $"{latest.Status}  ·  {latest.Risk}  ·  {latest.CreatedAt.ToLocalTime():yyyy/MM/dd HH:mm:ss}";
		ScriptPurposeDisplay.Text = purpose;
		ScriptCodeDisplay.Text = args?["code"]?.Value<string>() ?? "";
		if (!string.IsNullOrWhiteSpace(latest.Error))
		{
			ScriptResultDisplay.Text = "エラー: " + latest.Error;
		}
		else if (!string.IsNullOrWhiteSpace(latest.ResultJson))
		{
			try { ScriptResultDisplay.Text = JToken.Parse(latest.ResultJson).ToString(Formatting.Indented); }
			catch { ScriptResultDisplay.Text = latest.ResultJson; }
		}
		else
		{
			ScriptResultDisplay.Text = latest.Status == "承認待ち"
				? "承認待ちです。内容を確認し、「承認・履歴」タブで個別に承認してください。"
				: "実行結果を待っています。";
		}
	}

	private void UpdateSelectedDetails()
	{
		List<WriteApprovalProposal> selected = ProposalList.SelectedItems.Cast<WriteApprovalProposal>().ToList();
		if (selected.Count == 1)
		{
			WriteApprovalProposal item = selected[0];
			ProposalDetails.Text = item.ParametersJson;
			ProposalMessage.Text = ((item.Risk == "影響大") ? "影響の大きい操作です。内容を慎重に確認してください。" : (item.Title + " · " + item.Summary));
		}
		else if (selected.Count > 1)
		{
			ProposalDetails.Text = string.Join(Environment.NewLine + Environment.NewLine, selected.Select((WriteApprovalProposal writeApprovalProposal) => writeApprovalProposal.Title + " | " + writeApprovalProposal.Summary + Environment.NewLine + writeApprovalProposal.ParametersJson));
			ProposalMessage.Text = "選択中 " + selected.Count + " 件";
		}
		else
		{
			ProposalDetails.Text = string.Empty;
			ProposalMessage.Text = "提案を選ぶと、対象コマンドと送信内容を確認できます。";
		}
		ApproveSelectedButton.IsEnabled = ((selected.Count == 1) ? (selected[0].Status == "承認待ち") : WriteApprovalCoordinator.Instance.CanApproveMany(selected.Select((WriteApprovalProposal writeApprovalProposal) => writeApprovalProposal.ProposalId)));
	}

	private void ProposalUndo_Click(object sender, RoutedEventArgs e)
	{
		if (sender is Button { DataContext: WriteApprovalProposal proposal } && proposal.UndoActionEnabled)
		{
			RunUndoAction(proposal, redo: false);
		}
	}

	private void ProposalRedo_Click(object sender, RoutedEventArgs e)
	{
		if (sender is Button { DataContext: WriteApprovalProposal proposal } && proposal.RedoActionEnabled)
		{
			RunUndoAction(proposal, redo: true);
		}
	}

	private void RunUndoAction(WriteApprovalProposal proposal, bool redo)
	{
		bool accepted = redo
			? AiUndoService.Instance.RequestRedo(proposal.ProposalId, out string message)
			: AiUndoService.Instance.RequestUndo(proposal.ProposalId, out message);
		proposal.UndoStatus = accepted
			? (redo ? "RedoをRevitに要求しました。" : "UndoをRevitに要求しました。")
			: message;
		ProposalMessage.Text = proposal.UndoStatus;
		RefreshProposals();
	}

	private void ApprovalModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		//IL_00d4: Unknown result type (might be due to invalid IL or missing references)
		//IL_007f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0084: Unknown result type (might be due to invalid IL or missing references)
		//IL_0086: Unknown result type (might be due to invalid IL or missing references)
		//IL_0089: Invalid comparison between Unknown and I4
		if (_initializing || !(ApprovalModeCombo.SelectedItem is ComboBoxItem { Tag: var tag }) || !Enum.TryParse<WriteApprovalMode>(tag?.ToString(), out var mode))
		{
			return;
		}
		WriteApprovalCoordinator coordinator = WriteApprovalCoordinator.Instance;
		if (mode == WriteApprovalMode.FullAccess && coordinator.Mode != WriteApprovalMode.FullAccess)
		{
			TaskDialogResult confirmation = TaskDialog.Show("Revit MCP フルアクセス", "このRevitセッションでは削除・Dynamo・C#コードを含むMCP操作を承認なしで実行します。C#コードはファイルやネットワークにもアクセスできます。続けますか？", (TaskDialogCommonButtons)6);
			if ((int)confirmation != 6)
			{
				RestoreModeSelection();
				return;
			}
		}
		try
		{
			coordinator.SetMode(mode);
			UpdateModeDescription(mode);
		}
		catch (Exception ex)
		{
			RestoreModeSelection();
			TaskDialog.Show("Revit MCP", "承認モードを保存できませんでした。\n" + ex.Message);
		}
	}

	private void RestoreModeSelection()
	{
		_initializing = true;
		ApprovalModeCombo.SelectedIndex = (int)WriteApprovalCoordinator.Instance.Mode;
		_initializing = false;
	}

	private void UpdateModeDescription(WriteApprovalMode mode)
	{
		switch (mode)
		{
		case WriteApprovalMode.AskEveryChange:
			ApprovalModeDescription.Text = "読み取りは自動。RevitやDynamoの変更は毎回承認します。";
			break;
		case WriteApprovalMode.ReviewHighRisk:
			ApprovalModeDescription.Text = "通常の変更は自動。削除・Dynamo・C#コード・50件超の変更などは承認します。";
			break;
		case WriteApprovalMode.FullAccess:
			ApprovalModeDescription.Text = "すべてのMCP操作を自動実行します。実行履歴は下に表示します。Revit再起動で毎回承認に戻ります。";
			break;
		}
	}

	private void Approve_Click(object sender, RoutedEventArgs e)
	{
		List<WriteApprovalProposal> selected = ProposalList.SelectedItems.Cast<WriteApprovalProposal>().ToList();
		if (selected.Count != 0 && (selected.Count <= 1 || WriteApprovalCoordinator.Instance.CanApproveMany(selected.Select((WriteApprovalProposal item) => item.ProposalId))))
		{
			WriteApprovalCoordinator.Instance.DecideMany(selected.Select((WriteApprovalProposal item) => item.ProposalId), approve: true);
			RefreshProposals();
		}
	}

	private void Reject_Click(object sender, RoutedEventArgs e)
	{
		List<WriteApprovalProposal> selected = ProposalList.SelectedItems.Cast<WriteApprovalProposal>().ToList();
		if (selected.Count != 0)
		{
			WriteApprovalCoordinator.Instance.DecideMany(selected.Select((WriteApprovalProposal item) => item.ProposalId), approve: false);
			RefreshProposals();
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

		if (dialog.ShowDialog(Window.GetWindow(this)) != true)
		{
			return;
		}

		try
		{
			int exportedCount = WriteApprovalCoordinator.Instance.ExportAuditCsv(dialog.FileName);
			TaskDialog.Show("Revit MCP", $"{exportedCount} 件の履歴をCSVに書き出しました。\n{dialog.FileName}");
		}
		catch (Exception ex)
		{
			TaskDialog.Show("Revit MCP", "履歴を書き出せませんでした。\n" + ex.Message);
		}
	}
}
