using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using revit_mcp_plugin.Core;

namespace revit_mcp_plugin.UI;

/// <summary>
/// Shows one foreground approval prompt at a time on Revit's UI dispatcher.
/// The request remains pending until the user decides; closing the window rejects it.
/// </summary>
internal static class ApprovalPromptService
{
	private static readonly ConcurrentQueue<WriteApprovalProposal> Queue = new();
	private static Dispatcher _dispatcher;
	private static bool _draining;

	public static void Initialize()
	{
		_dispatcher = Dispatcher.CurrentDispatcher;
		WriteApprovalCoordinator.Instance.ProposalQueued -= OnProposalQueued;
		WriteApprovalCoordinator.Instance.ProposalQueued += OnProposalQueued;
	}

	public static void Shutdown()
	{
		WriteApprovalCoordinator.Instance.ProposalQueued -= OnProposalQueued;
		_dispatcher = null;
	}

	private static void OnProposalQueued(WriteApprovalProposal proposal)
	{
		if (proposal == null || WriteApprovalCoordinator.Instance.Mode != WriteApprovalMode.AskEveryChange)
			return;

		Dispatcher dispatcher = _dispatcher;
		if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
			return;

		dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
		{
			Queue.Enqueue(proposal);
			DrainQueue();
		}));
	}

	private static void DrainQueue()
	{
		if (_draining) return;
		_draining = true;
		try
		{
			while (Queue.TryDequeue(out WriteApprovalProposal proposal))
			{
				if (proposal.Status != "承認待ち") continue;
				try
				{
					ApprovalDecisionWindow dialog = new ApprovalDecisionWindow(proposal);
					bool? approved = dialog.ShowDialog();
					WriteApprovalCoordinator.Instance.Decide(proposal.ProposalId, approved == true);
				}
				catch
				{
					// Fail closed: a prompt that could not be shown is never approved.
					WriteApprovalCoordinator.Instance.Decide(proposal.ProposalId, approve: false);
				}
			}
		}
		finally
		{
			_draining = false;
			if (!Queue.IsEmpty) DrainQueue();
		}
	}
}

internal sealed class ApprovalDecisionWindow : Window
{
	public ApprovalDecisionWindow(WriteApprovalProposal proposal)
	{
		Title = "Revit MCP — 操作の承認";
		Width = 520;
		MinWidth = 440;
		SizeToContent = SizeToContent.Height;
		MaxHeight = 700;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;
		ShowInTaskbar = false;
		ResizeMode = ResizeMode.CanResizeWithGrip;
		Background = Brushes.White;
		Topmost = true;

		IntPtr owner = Process.GetCurrentProcess().MainWindowHandle;
		if (owner != IntPtr.Zero) new WindowInteropHelper(this).Owner = owner;

		StackPanel content = new StackPanel { Margin = new Thickness(22) };
		content.Children.Add(new TextBlock
		{
			Text = "承認が必要な操作",
			FontSize = 20,
			FontWeight = FontWeights.SemiBold,
			Margin = new Thickness(0, 0, 0, 14)
		});
		AddField(content, "対象の操作", proposal.Title);
		AddField(content, "影響", string.IsNullOrWhiteSpace(proposal.Risk) ? "未分類" : proposal.Risk);
		AddField(content, "変更内容", string.IsNullOrWhiteSpace(proposal.Summary) ? "詳細は承認・履歴パネルで確認してください。" : proposal.Summary);

		TextBlock note = new TextBlock
		{
			Text = "承認するまでRevitの操作は実行されません。閉じると却下になります。",
			TextWrapping = TextWrapping.Wrap,
			Foreground = new SolidColorBrush(Color.FromRgb(95, 95, 95)),
			Margin = new Thickness(0, 8, 0, 18)
		};
		content.Children.Add(note);

		StackPanel buttons = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			HorizontalAlignment = HorizontalAlignment.Right
		};
		Button reject = new Button
		{
			Content = "却下",
			MinWidth = 100,
			Padding = new Thickness(14, 8, 14, 8),
			Margin = new Thickness(0, 0, 10, 0),
			IsCancel = true
		};
		reject.Click += (_, _) => DialogResult = false;
		Button approve = new Button
		{
			Content = "承認・実行",
			MinWidth = 125,
			Padding = new Thickness(14, 8, 14, 8),
			IsDefault = true,
			Background = new SolidColorBrush(Color.FromRgb(37, 112, 184)),
			Foreground = Brushes.White
		};
		approve.Click += (_, _) => DialogResult = true;
		buttons.Children.Add(reject);
		buttons.Children.Add(approve);
		content.Children.Add(buttons);
		Content = content;

		SourceInitialized += (_, _) => Activate();
	}

	private static void AddField(Panel panel, string label, string value)
	{
		panel.Children.Add(new TextBlock
		{
			Text = label,
			FontWeight = FontWeights.SemiBold,
			Margin = new Thickness(0, 0, 0, 4)
		});
		Border valueBox = new Border
		{
			BorderBrush = new SolidColorBrush(Color.FromRgb(218, 222, 228)),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(3),
			Padding = new Thickness(10),
			Margin = new Thickness(0, 0, 0, 12),
			Child = new TextBlock
			{
				Text = value,
				TextWrapping = TextWrapping.Wrap,
				MaxHeight = 180
			}
		};
		panel.Children.Add(valueBox);
	}
}
