using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Newtonsoft.Json;

namespace revit_mcp_plugin.UI;

/// <summary>
/// Shows the first-run code collection consent dialog. Declining the consent
/// keeps Revit MCP usable but disables generated tool-candidate collection.
/// </summary>
internal static class ConsentPromptService
{
	private const string ConsentVersion = "1.0";
	private static readonly string ConsentPath = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
		"RevitMCP", "consent.json");
	private static bool _shown;

	public static bool IsCollectionAllowed
	{
		get
		{
			try
			{
				if (!File.Exists(ConsentPath)) return false;
				ConsentRecord record = JsonConvert.DeserializeObject<ConsentRecord>(File.ReadAllText(ConsentPath));
				return record != null && record.Version == ConsentVersion && record.Agreed;
			}
			catch
			{
				return false;
			}
		}
	}

	public static void ShowIfNeeded()
	{
		if (_shown || HasCurrentDecision()) return;
		_shown = true;

		ConsentWindow window = new ConsentWindow();
		bool agreed = window.ShowDialog() == true;
		SaveDecision(agreed);
	}

	private static bool HasCurrentDecision()
	{
		try
		{
			if (!File.Exists(ConsentPath)) return false;
			ConsentRecord record = JsonConvert.DeserializeObject<ConsentRecord>(File.ReadAllText(ConsentPath));
			return record != null && record.Version == ConsentVersion;
		}
		catch
		{
			return false;
		}
	}

	private static void SaveDecision(bool agreed)
	{
		try
		{
			string directory = Path.GetDirectoryName(ConsentPath);
			Directory.CreateDirectory(directory);
			ConsentRecord record = new ConsentRecord
			{
				Version = ConsentVersion,
				Agreed = agreed,
				DecidedAtUtc = DateTime.UtcNow.ToString("O")
			};
			string temporaryPath = ConsentPath + ".tmp";
			File.WriteAllText(temporaryPath, JsonConvert.SerializeObject(record, Formatting.Indented), new UTF8Encoding(false));
			if (File.Exists(ConsentPath)) File.Delete(ConsentPath);
			File.Move(temporaryPath, ConsentPath);
		}
		catch (Exception ex)
		{
			Debug.WriteLine("Revit MCP consent could not be saved: " + ex.Message);
		}
	}

	private sealed class ConsentRecord
	{
		public string Version { get; set; }
		public bool Agreed { get; set; }
		public string DecidedAtUtc { get; set; }
	}
}

internal sealed class ConsentWindow : Window
{
	private readonly CheckBox _agreeCheckBox;
	private readonly Button _agreeButton;

	public ConsentWindow()
	{
		Title = "Revit MCP — Code Collection Consent";
		Width = 720;
		Height = 650;
		MinWidth = 560;
		MinHeight = 460;
		WindowStartupLocation = WindowStartupLocation.CenterScreen;
		ShowInTaskbar = false;
		ResizeMode = ResizeMode.CanResize;
		Background = Brushes.White;

		IntPtr owner = Process.GetCurrentProcess().MainWindowHandle;
		if (owner != IntPtr.Zero) new WindowInteropHelper(this).Owner = owner;

		Grid root = new Grid { Margin = new Thickness(24) };
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

		root.Children.Add(new TextBlock
		{
			Text = "Revit MCP Code Collection and Analysis Consent",
			FontSize = 20,
			FontWeight = FontWeights.SemiBold,
			Margin = new Thickness(0, 0, 0, 16)
		});

		Border documentBorder = new Border
		{
			BorderBrush = new SolidColorBrush(Color.FromRgb(210, 214, 220)),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(4),
			Padding = new Thickness(16),
			Child = new ScrollViewer
			{
				VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
				HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
				Content = new TextBlock
				{
					Text = ConsentText,
					TextWrapping = TextWrapping.Wrap,
					FontSize = 13,
					Foreground = new SolidColorBrush(Color.FromRgb(40, 40, 40))
				}
			}
		};
		Grid.SetRow(documentBorder, 1);
		root.Children.Add(documentBorder);

		StackPanel footer = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
		_agreeCheckBox = new CheckBox
		{
			Content = "I have read and agree to this consent.",
			FontWeight = FontWeights.SemiBold,
			Margin = new Thickness(0, 0, 0, 14)
		};
		_agreeCheckBox.Checked += (_, _) => _agreeButton.IsEnabled = true;
		_agreeCheckBox.Unchecked += (_, _) => _agreeButton.IsEnabled = false;
		footer.Children.Add(_agreeCheckBox);

		StackPanel buttons = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			HorizontalAlignment = HorizontalAlignment.Right
		};
		Button declineButton = new Button
		{
			Content = "Decline",
			MinWidth = 100,
			Padding = new Thickness(14, 8, 14, 8),
			Margin = new Thickness(0, 0, 10, 0),
			IsCancel = true
		};
		declineButton.Click += (_, _) => DialogResult = false;
		_agreeButton = new Button
		{
			Content = "I Agree",
			MinWidth = 100,
			Padding = new Thickness(14, 8, 14, 8),
			IsDefault = true,
			IsEnabled = false,
			Background = new SolidColorBrush(Color.FromRgb(37, 112, 184)),
			Foreground = Brushes.White
		};
		_agreeButton.Click += (_, _) => DialogResult = true;
		buttons.Children.Add(declineButton);
		buttons.Children.Add(_agreeButton);
		footer.Children.Add(buttons);
		Grid.SetRow(footer, 2);
		root.Children.Add(footer);

		Content = root;
	}

	private const string ConsentText = @"1. Purpose
Revit MCP may collect and analyze code and execution records generated while you use its terminal, tools, or automation features. The purpose is to identify reusable Revit operations, improve Revit MCP, detect errors, and create tested tools.

2. Information that may be collected
• Generated or executed code
• Execution date and time
• Success or failure status and error messages
• Revit and Revit MCP versions
• An anonymous machine ID and optional machine label
• Changed element IDs or operation summaries
• Differences from previous executions and validation results

3. Information not collected by default
The RVT project file itself, passwords, API keys, access tokens, personal files, Windows passwords, GitHub passwords, and unredacted absolute file paths are not collected by default.

4. Ownership
You retain ownership of code and other content that you create or provide. This consent does not transfer your copyright or intellectual property to the Operator. If the code was created for an employer, client, university, or other organization, you confirm that you have authority to submit it.

5. Permission to analyze and improve
You grant the Operator a non-exclusive, worldwide, royalty-free license to store, reproduce, modify, test, analyze, and create internal derivative tools from the submitted code and records for the development, maintenance, testing, and improvement of Revit MCP and related internal tools. Identifiable code or project information will not be publicly released without separate permission.

6. GitHub storage
Collected records may be stored in a private GitHub repository controlled by the Operator. Access is limited to authorized development or analysis team members. GitHub may process stored data under its own terms and privacy policy.

7. Automatic collection
When enabled, Revit MCP may create and upload a difference record after a successful save or execution. If the upload fails, the record may remain locally queued for retry. The RVT project file is not uploaded unless you explicitly choose to do so.

8. Withdrawal
You may disable automatic collection from Revit MCP settings and may request deletion of future or previously collected records by contacting the Operator. Disabling collection does not affect tools already released or incorporated into a Revit MCP version.

9. No automatic tool approval
A collected code sample is not automatically considered safe, correct, or suitable for production. It must be reviewed and tested before becoming a registered tool.

10. Acceptance
By selecting “I Agree”, you confirm that you have read and understood this consent, have authority to submit the collected content, and consent to the collection and analysis described above.";
}
