using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace RevitChatPrototype;

internal sealed record CodexWindow(nint Handle, uint ProcessId, string Title);

internal static class CodexWindows
{
    internal static IReadOnlyList<CodexWindow> Find()
    {
        var processIds = new HashSet<uint>();
        foreach (var name in new[] { "ChatGPT", "codex" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                    processIds.Add((uint)process.Id);
            }
        }

        var windows = new List<CodexWindow>();
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle) || GetWindowThreadProcessId(handle, out uint pid) == 0 ||
                !processIds.Contains(pid))
                return true;

            var caption = new StringBuilder(512);
            if (GetWindowText(handle, caption, caption.Capacity) > 0)
                windows.Add(new CodexWindow(handle, pid, caption.ToString()));
            return true;
        }, 0);
        return windows;
    }

    internal static CodexWindow? Choose(nint owner, IReadOnlyList<CodexWindow> candidates)
    {
        var selection = new ListBox { Margin = new Thickness(0, 8, 0, 12), MinHeight = 92 };
        foreach (var candidate in candidates)
            selection.Items.Add($"{selection.Items.Count + 1}. {candidate.Title}");

        var open = new Button { Content = "切り替え", Padding = new Thickness(12, 4, 12, 4), IsDefault = true };
        var cancel = new Button
        {
            Content = "キャンセル", Padding = new Thickness(12, 4, 12, 4), IsCancel = true,
            Margin = new Thickness(8, 0, 0, 0)
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(open);
        buttons.Children.Add(cancel);

        var content = new DockPanel { Margin = new Thickness(16) };
        var instructions = new TextBlock { Text = "Revitから開くCodexウィンドウを選択" };
        DockPanel.SetDock(instructions, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        content.Children.Add(instructions);
        content.Children.Add(buttons);
        content.Children.Add(selection);

        var dialog = new Window
        {
            Title = "Codexウィンドウを選択", Width = 420, Height = 270, ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = content
        };
        new WindowInteropHelper(dialog).Owner = owner;
        selection.SelectedIndex = 0;
        open.Click += (_, _) => dialog.DialogResult = true;
        selection.MouseDoubleClick += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(selection, source) is ListBoxItem)
                dialog.DialogResult = true;
        };
        return dialog.ShowDialog() == true && selection.SelectedIndex >= 0
            ? candidates[selection.SelectedIndex] : null;
    }

    internal static bool Activate(CodexWindow window)
    {
        if (GetWindowThreadProcessId(window.Handle, out uint pid) == 0 || pid != window.ProcessId)
            return false;
        if (IsIconic(window.Handle))
            return OpenIcon(window.Handle);
        return SetForegroundWindow(window.Handle);
    }

    private delegate bool EnumWindowCallback(nint handle, nint state);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowCallback callback, nint state);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint handle);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint handle, StringBuilder caption, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint handle);

    [DllImport("user32.dll")]
    private static extern bool OpenIcon(nint handle);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint handle);
}
