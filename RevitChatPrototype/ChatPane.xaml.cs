using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Autodesk.Revit.UI;
using Microsoft.Win32;

namespace RevitChatPrototype;

public partial class ChatPane : Page, IDockablePaneProvider, IDisposable
{
    private readonly RevitRequests _requests;
    private sealed record TargetChip(int Id, string Label, bool Selected);
    private readonly CodexChat _codex = new();
    private readonly ChatShelf _shelf;
    private readonly Dictionary<string, string> _drafts = new();
    private static readonly CodexThreadSummary OpenExisting = new("", "既存のCodexチャットを開く…");
    private readonly List<CodexThreadSummary> _pickerChats = [];
    private readonly List<DisplayMessage> _sharedHistory = [];
    private string? _pickerCursor;
    private string? _historyCursor;
    private string? _loadedSharedId;
    private string? _pickerQuery;
    private PanelChat _activeChat = new();
    private bool _refreshingChats;
    private bool _historyUnreadable;
    private bool _historySaveFailed;
    private bool _busy;
    private readonly Stopwatch _chatElapsed = new();
    private readonly DispatcherTimer _chatActivityTimer;
    private bool _chatDotsAnimating;
    private readonly List<PendingCodexInteraction> _pendingCodexInteractions = [];
    private readonly Dictionary<string, Func<string>> _codexFields = [];
    private PendingCodexInteraction? _displayedCodexRequest;
    private bool _refreshingCodexRequests;
    private RevitTarget? _modelTarget;
    private bool _modelTargetSelected;
    private (string Prompt, WallHeightPreview Preview)? _pendingHeight;

    private sealed record PendingCodexInteraction(CodexInteraction Request, TaskCompletionSource<object> Answer,
        CancellationToken Cancellation)
    {
        public string Label => Request.Title;
        public bool IsPending => !Answer.Task.IsCompleted && !Cancellation.IsCancellationRequested;
    }

    internal ChatPane(RevitRequests requests, ChatShelf? shelf = null)
    {
        _requests = requests;
        _shelf = shelf ?? new ChatShelf();
        InitializeComponent();
        _chatActivityTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _chatActivityTimer.Tick += (_, _) => UpdateChatElapsed();
        ChatMark.Data = ChatIcon.Outline;
        LoadChats();
        Markup.Changed += UpdatePlanHint;
        Loaded += async (_, _) =>
        {
            RefreshWorkspace();
            if (_activeChat is { Shared: true, CodexId: { } id } && _loadedSharedId != id && !_busy)
                await OpenSharedChatAsync(new CodexThreadSummary(id, _activeChat.Title));
        };
        RefreshWorkspace();
    }

    public void SetupDockablePane(DockablePaneProviderData data)
    {
        data.FrameworkElement = this;
        data.InitialState = new DockablePaneState { DockPosition = DockPosition.Right };
        data.VisibleByDefault = true;
    }

    private async void Send(object sender, RoutedEventArgs e) => await SendInputAsync();

    private async void AskCurrentView(object sender, RoutedEventArgs e)
    {
        if (!_busy && _pendingHeight is null)
            await SubmitAsync("今のビューは？");
    }

    private async void InputKeyDown(object sender, KeyEventArgs e)
    {
        if (!_busy && _pendingHeight is null && e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && PasteImage())
        {
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None)
            return;

        e.Handled = true;
        await SendInputAsync();
    }

    private Task SendInputAsync()
    {
        var prompt = Input.Text.Trim();
        if (_busy || _pendingHeight is not null || prompt.Length == 0)
            return Task.CompletedTask;

        Input.Clear();
        if (WallTargetCommands.TryHeight(prompt, out double millimeters))
            return HandleModelCommandAsync(prompt, millimeters);
        if (WallTargetCommands.IsLengthQuestion(prompt))
            return HandleModelCommandAsync(prompt, null);
        if (_modelTargetSelected && Regex.IsMatch(prompt.Normalize(), @"(?:この|選択中の|選んだ)壁"))
        {
            Input.Text = prompt;
            ShowStatus("対象の壁は「この壁の長さを合計して」または「この壁の高さを3mにして」で操作できます。");
            return Task.CompletedTask;
        }
        return SubmitAsync(prompt, restoreDraftOnError: true);
    }

    private async Task HandleModelCommandAsync(string prompt, double? height)
    {
        SetBusy(true);
        ShowStatus("選択した部材を確認中…");
        try
        {
            if (!_modelTargetSelected || _modelTarget is not { } target)
                throw new ChatException("Revitで壁を選択し、［＋］から対象に追加してください。");
            if (height is { } millimeters)
            {
                var preview = await _requests.PrepareHeightAsync(target, millimeters);
                _pendingHeight = (prompt, preview);
                ChangeSummary.Text = preview.Summary;
                ChangePreview.Visibility = Visibility.Visible;
                ShowStatus("");
            }
            else
            {
                RecordModelResult(prompt, await _requests.MeasureWallsAsync(target));
                ShowReadyStatus();
            }
        }
        catch (Exception ex)
        {
            Input.Text = prompt;
            ShowStatus(ex is ChatException ? ex.Message : "Revitの部材を確認できませんでした。");
        }
        finally { SetBusy(false); }
    }

    private async void ApplyHeight(object sender, RoutedEventArgs e)
    {
        if (_busy || _pendingHeight is not { } pending)
            return;
        SetBusy(true);
        try
        {
            RecordModelResult(pending.Prompt, await _requests.ApplyHeightAsync(pending.Preview));
            CloseHeightPreview();
            ShowReadyStatus();
        }
        catch (Exception ex)
        {
            CloseHeightPreview();
            Input.Text = pending.Prompt;
            ShowStatus(ex is ChatException ? ex.Message : "壁の高さを変更できませんでした。");
        }
        finally { SetBusy(false); }
    }

    private void CancelHeight(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        if (_pendingHeight is { } pending)
            Input.Text = pending.Prompt;
        CloseHeightPreview();
        SetBusy(false);
        ShowStatus("高さ変更をキャンセルしました。");
    }

    private void CloseHeightPreview()
    {
        _pendingHeight = null;
        ChangePreview.Visibility = Visibility.Collapsed;
    }

    private void RecordModelResult(string prompt, RevitActionResult result)
    {
        AppendMessage("あなた", prompt, user: true);
        AppendMessage("Revit", result.Text, result: result.Elements);
        _activeChat.Messages.Add(new DisplayMessage("あなた", prompt, true));
        _activeChat.Messages.Add(new DisplayMessage("Revit", result.Text, false, result.Elements));
        SaveChats();
    }

    private async Task SubmitAsync(string prompt, bool restoreDraftOnError = false)
    {
        if (_busy)
            return;

        bool useViewMcp = CodexChat.IsRevitMcpQuestion(prompt);
        ConflictActions.Visibility = Visibility.Collapsed;
        SetBusy(true);
        ShowStatus("");
        BeginChatActivity(useViewMcp ? "Revit MCPでビューを確認中…" : "Codexに接続中…");
        var userBubble = AppendMessage("あなた", prompt, user: true);
        System.Windows.Controls.TextBox? liveReply = null;
        bool receiving = false;

        try
        {
            string reply;
            if (useViewMcp)
            {
                reply = await _codex.ReadRevitViewAsync();
            }
            else
            {
                await _codex.SetRevitMcpAccessAsync(_activeChat.AutoApproveRevitMcp);
                if (_activeChat.CodexId is null)
                    _activeChat.CodexId = await _codex.StartAsync();
                receiving = true;
                void UpdatePreview(string text)
                {
                    if (!receiving)
                        return;
                    if (liveReply is null)
                        liveReply = AppendMessage("Codex", text);
                    else
                    {
                        liveReply.Text = text;
                        Transcript.ScrollToEnd();
                    }
                }
                var preview = new Progress<string>(text =>
                {
                    if (Dispatcher.CheckAccess())
                        UpdatePreview(text);
                    else if (!Dispatcher.HasShutdownStarted)
                        Dispatcher.BeginInvoke(new Action(() => UpdatePreview(text)));
                });
                void UpdateActivity(string text)
                {
                    if (receiving)
                        SetChatActivity(text);
                }
                var activity = new Progress<string>(text =>
                {
                    if (Dispatcher.CheckAccess())
                        UpdateActivity(text);
                    else if (!Dispatcher.HasShutdownStarted)
                        Dispatcher.BeginInvoke(new Action(() => UpdateActivity(text)));
                });
                reply = await _codex.ReplyAsync(_activeChat.CodexId, prompt, _activeChat.Shared,
                    replyProgress: preview, interact: ShowCodexInteractionAsync, activityProgress: activity);
                receiving = false;
            }
            string author = useViewMcp ? "Revit MCP" : "Codex";
            if (liveReply is null)
                AppendMessage(author, reply);
            else
            {
                liveReply.Text = reply;
                Transcript.ScrollToEnd();
            }
            var history = _activeChat.Shared && !useViewMcp ? _sharedHistory : _activeChat.Messages;
            history.Add(new DisplayMessage("あなた", prompt, true));
            history.Add(new DisplayMessage(author, reply, false));
            if (!_activeChat.Shared && _activeChat.Messages.Count == 2)
            {
                var title = prompt.Replace('\n', ' ').Replace('\r', ' ');
                _activeChat.Title = title.Length > 40 ? title[..40] + "…" : title;
                RefreshChatSelector();
            }
            SaveChats();
        }
        catch (Exception ex)
        {
            receiving = false;
            if (ex is CodexWriterConflictException)
            {
                if (userBubble.Parent is StackPanel { Parent: Border bubble })
                    Messages.Children.Remove(bubble);
                ConflictActions.Visibility = Visibility.Visible;
            }
            var message = ex switch
            {
                ChatException => ex.Message,
                OperationCanceledException => "処理が中断されたか、応答が時間内に届きませんでした。",
                JsonException => "Codexの応答形式を読み取れませんでした。",
                _ => "処理中にエラーが発生しました。RevitまたはCodexの状態を確認してください。"
            };
            if (restoreDraftOnError && Input.Text.Length == 0)
                Input.Text = prompt;
            AppendMessage("エラー", message);
        }
        finally
        {
            EndChatActivity();
            SetBusy(false);
            ShowReadyStatus();
        }
    }

    private void BeginChatActivity(string text)
    {
        _chatElapsed.Restart();
        _chatActivityTimer.Start();
        UpdateChatElapsed();
        SetChatActivity(text);
        ChatActivity.Visibility = Visibility.Visible;
    }

    private void SetChatActivity(string text, bool waitingForUser = false)
    {
        if (!_chatActivityTimer.IsEnabled ||
            (!waitingForUser && _pendingCodexInteractions.Any(item => item.IsPending)))
            return;
        ChatActivityText.Text = text;
        ChatActivityDots.Opacity = waitingForUser ? 0.45 : 1;
        AnimateChatDots(!waitingForUser && SystemParameters.ClientAreaAnimation);
    }

    private void AnimateChatDots(bool animate)
    {
        if (_chatDotsAnimating == animate)
            return;
        _chatDotsAnimating = animate;

        TranslateTransform[] dots = [ActivityDotFirst, ActivityDotSecond, ActivityDotThird];
        for (int index = 0; index < dots.Length; index++)
        {
            var dot = dots[index];
            if (!animate)
            {
                dot.BeginAnimation(TranslateTransform.YProperty, null);
                continue;
            }
            var bounce = new DoubleAnimationUsingKeyFrames
            {
                BeginTime = TimeSpan.FromMilliseconds(index * 125),
                Duration = TimeSpan.FromMilliseconds(960),
                RepeatBehavior = RepeatBehavior.Forever
            };
            bounce.KeyFrames.Add(new LinearDoubleKeyFrame(0, TimeSpan.Zero));
            bounce.KeyFrames.Add(new SplineDoubleKeyFrame(-4, TimeSpan.FromMilliseconds(165)));
            bounce.KeyFrames.Add(new SplineDoubleKeyFrame(0, TimeSpan.FromMilliseconds(370)));
            bounce.KeyFrames.Add(new LinearDoubleKeyFrame(0, TimeSpan.FromMilliseconds(960)));
            dot.BeginAnimation(TranslateTransform.YProperty, bounce);
        }
    }

    private void UpdateChatElapsed()
    {
        var elapsed = _chatElapsed.Elapsed;
        ChatElapsed.Text = $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
    }

    private void EndChatActivity()
    {
        _chatActivityTimer.Stop();
        _chatElapsed.Stop();
        AnimateChatDots(false);
        ChatActivity.Visibility = Visibility.Collapsed;
    }

    private void NewChat(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        var chat = new PanelChat();
        _shelf.Chats.Insert(0, chat);
        ActivateChat(chat);
        RefreshChatSelector();
        SaveChats();
        ShowReadyStatus();
        Input.Focus();
    }

    private void LoadChats()
    {
        try { _shelf.Load(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _historyUnreadable = true;
        }

        if (_shelf.Chats.Count == 0)
            _shelf.Chats.Add(_activeChat);
        _activeChat = _shelf.Chats.FirstOrDefault(chat => chat.Key == _shelf.SelectedKey) ?? _shelf.Chats[0];
        _shelf.SelectedKey = _activeChat.Key;
        RenderHistory();
        RefreshChatSelector();
    }

    private void SaveChats()
    {
        if (_historyUnreadable)
            return;
        try
        {
            _shelf.Save();
            _historySaveFailed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _historySaveFailed = true;
        }
    }

    private void RefreshChatSelector()
    {
        _refreshingChats = true;
        ChatSelector.ItemsSource = _shelf.Chats.Cast<object>().Append(OpenExisting).ToArray();
        ChatSelector.SelectedItem = _activeChat;
        _refreshingChats = false;
    }

    private async void SelectChat(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingChats || _busy)
            return;
        if (ReferenceEquals(ChatSelector.SelectedItem, OpenExisting))
        {
            RefreshChatSelector();
            await ShowPickerAsync();
            return;
        }
        if (ChatSelector.SelectedItem is not PanelChat selected || selected == _activeChat)
            return;
        if (selected.Shared && selected.CodexId is { } id)
        {
            await OpenSharedChatAsync(new CodexThreadSummary(id, selected.Title));
            return;
        }
        ActivateChat(selected);
        SaveChats();
        ShowReadyStatus();
    }

    private async void OpenPicker(object sender, RoutedEventArgs e) => await ShowPickerAsync();

    private async Task ShowPickerAsync()
    {
        if (_busy || _pendingHeight is not null)
            return;
        ExistingChatPicker.Visibility = Visibility.Visible;
        await LoadPickerAsync(more: false);
    }

    private void ClosePicker(object sender, RoutedEventArgs e) => ExistingChatPicker.Visibility = Visibility.Collapsed;

    private async void SearchChats(object sender, RoutedEventArgs e) => await LoadPickerAsync(more: false);

    private async void MoreChats(object sender, RoutedEventArgs e) => await LoadPickerAsync(more: true);

    private async void ChatSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        await LoadPickerAsync(more: false);
    }

    private void SelectExistingChat(object sender, SelectionChangedEventArgs e) =>
        OpenExistingButton.IsEnabled = !_busy && ExistingChatList.SelectedItem is CodexThreadSummary;

    private async void OpenExistingChat(object sender, RoutedEventArgs e)
    {
        if (e is MouseButtonEventArgs { OriginalSource: DependencyObject source } &&
            ItemsControl.ContainerFromElement(ExistingChatList, source) is not ListBoxItem)
            return;
        if (!_busy && ExistingChatList.SelectedItem is CodexThreadSummary selected)
            await OpenSharedChatAsync(selected);
    }

    private async Task LoadPickerAsync(bool more)
    {
        if (_busy || (more && _pickerCursor is null))
            return;
        if (!more)
        {
            _pickerQuery = ChatSearch.Text.Trim() is { Length: > 0 } query ? query : null;
            _pickerCursor = null;
            _pickerChats.Clear();
            ExistingChatList.ItemsSource = null;
        }
        SetBusy(true);
        PickerStatus.Text = "Codexのチャットを読み込み中…";
        try
        {
            var page = await _codex.ListChatsAsync(_pickerQuery, _pickerCursor);
            _pickerCursor = page.NextCursor;
            foreach (var chat in page.Items)
                if (!_pickerChats.Any(current => current.Id == chat.Id))
                    _pickerChats.Add(chat);
            var groups = new ListCollectionView(_pickerChats.ToArray());
            groups.GroupDescriptions.Add(new PropertyGroupDescription(nameof(CodexThreadSummary.ProjectKey)));
            ExistingChatList.ItemsSource = groups;
            PickerStatus.Text = _pickerChats.Count == 0 ? "一致するチャットがありません。" : "";
        }
        catch (Exception ex)
        {
            PickerStatus.Text = ex is ChatException ? ex.Message : "Codexのチャット一覧を読み込めませんでした。";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task OpenSharedChatAsync(CodexThreadSummary selected)
    {
        SetBusy(true);
        bool inPicker = ExistingChatPicker.Visibility == Visibility.Visible;
        if (inPicker)
            PickerStatus.Text = "会話の履歴を読み込み中…";
        else
            ShowStatus("会話の履歴を読み込み中…");
        try
        {
            var latest = await _codex.ReadHistoryAsync(selected.Id, refreshConnection: true);
            var chat = _shelf.Chats.Find(item => item.CodexId == selected.Id);
            if (chat is null)
            {
                chat = new PanelChat { CodexId = selected.Id };
                _shelf.Chats.Insert(0, chat);
            }
            else if (!chat.Shared)
            {
                // Codex supplies the canonical transcript. Keep only this panel's local Revit exchanges.
                var local = chat.Messages.Chunk(2).Where(pair => pair.Length == 2 && pair[1].Author is "Revit" or "Revit MCP")
                    .SelectMany(pair => pair).ToArray();
                chat.Messages.Clear();
                chat.Messages.AddRange(local);
            }
            chat.Title = selected.Title;
            chat.Shared = true;
            _sharedHistory.Clear();
            _sharedHistory.AddRange(latest.Items);
            _historyCursor = latest.NextCursor;
            _loadedSharedId = selected.Id;
            ActivateChat(chat);
            RefreshChatSelector();
            SaveChats();
            ExistingChatPicker.Visibility = Visibility.Collapsed;
            ShowReadyStatus();
        }
        catch (Exception ex)
        {
            RefreshChatSelector();
            var message = ex is ChatException ? ex.Message : "Codexの履歴を読み込めませんでした。";
            if (inPicker)
                PickerStatus.Text = message;
            else
                ShowStatus(message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OlderHistory(object sender, RoutedEventArgs e)
    {
        if (_busy || _activeChat.CodexId is not { } id || _historyCursor is not { } cursor)
            return;
        SetBusy(true);
        try
        {
            var page = await _codex.ReadHistoryAsync(id, cursor);
            _sharedHistory.InsertRange(0, page.Items);
            _historyCursor = page.NextCursor;
            double viewportBottom = Transcript.ExtentHeight - Transcript.VerticalOffset;
            RenderHistory();
            Transcript.UpdateLayout();
            Transcript.ScrollToVerticalOffset(Math.Max(0, Transcript.ExtentHeight - viewportBottom));
        }
        catch (Exception ex)
        {
            ShowStatus(ex is ChatException ? ex.Message : "前のメッセージを読み込めませんでした。");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ActivateChat(PanelChat chat)
    {
        _drafts[_activeChat.Key] = Input.Text;
        _activeChat = chat;
        _modelTarget = null;
        _modelTargetSelected = false;
        Markup.SelectMark(null);
        ConflictActions.Visibility = Visibility.Collapsed;
        _shelf.SelectedKey = chat.Key;
        Input.Text = _drafts.GetValueOrDefault(chat.Key, "");
        RenderHistory();
    }

    private void RenderHistory()
    {
        RefreshAccessMenu();
        Messages.Children.Clear();
        bool showShared = _activeChat.Shared && _activeChat.CodexId == _loadedSharedId;
        OlderHistoryButton.Visibility = showShared && _historyCursor is not null ? Visibility.Visible : Visibility.Collapsed;
        if (showShared)
            foreach (var message in _sharedHistory)
                AppendMessage(message.Author, message.Text, message.IsUser);
        foreach (var message in _activeChat.Messages)
            AppendMessage(message.Author, message.Text, message.IsUser, message.Result);
        RefreshEmptyConversation();
    }

    public void Dispose()
    {
        EndChatActivity();
        _codex.Dispose();
    }

    private void OpenInDesktop(object sender, RoutedEventArgs e)
    {
        if (_activeChat.CodexId is not { } id)
            return;
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                $"codex://threads/{Uri.EscapeDataString(id)}") { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            ShowStatus("Codexデスクトップアプリを開けませんでした。");
        }
    }

    private async void ForkInRevit(object sender, RoutedEventArgs e)
    {
        if (_busy || _activeChat.CodexId is not { } id)
            return;
        string draft = Input.Text;
        SetBusy(true);
        ShowStatus("この履歴を元に、Revit用のチャットを作成中…");
        try
        {
            var fork = await _codex.ForkAsync(id, _activeChat.Title);
            await OpenSharedChatAsync(fork);
            if (_activeChat.CodexId == fork.Id)
                Input.Text = draft;
        }
        catch (Exception ex)
        {
            ShowStatus(ex is ChatException ? ex.Message : "履歴を複製できませんでした。");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        bool locked = busy || _pendingHeight is not null;
        ChatSelector.IsEnabled = NewChatButton.IsEnabled = HistoryButton.IsEnabled = ViewSuggestion.IsEnabled = !locked;
        ConflictActions.IsEnabled = !locked;
        TargetStrip.IsEnabled = !locked;
        ClosePickerButton.IsEnabled = SearchChatButton.IsEnabled = ExistingChatList.IsEnabled = OlderHistoryButton.IsEnabled = !busy;
        MoreChatsButton.IsEnabled = !busy && _pickerCursor is not null;
        OpenExistingButton.IsEnabled = !busy && ExistingChatList.SelectedItem is CodexThreadSummary;
        PlanTools.IsEnabled = !locked;
        AddAttachmentButton.IsEnabled = AttachmentButton.IsEnabled = AccessButton.IsEnabled = !locked;
        ApplyHeightButton.IsEnabled = CancelHeightButton.IsEnabled = !busy;
        Input.IsReadOnly = _pendingHeight is not null;
        RefreshComposer();
    }

    private Task<object> ShowCodexInteractionAsync(CodexInteraction request, CancellationToken ct) =>
        Dispatcher.InvokeAsync(() => PromptCodexInteractionAsync(request, ct),
            System.Windows.Threading.DispatcherPriority.Normal, ct).Task.Unwrap();

    private async Task<object> PromptCodexInteractionAsync(CodexInteraction request, CancellationToken ct)
    {
        var pending = new PendingCodexInteraction(request, new(TaskCreationOptions.RunContinuationsAsynchronously), ct);
        _pendingCodexInteractions.Add(pending);
        CodexConfirmation.Visibility = Visibility.Visible;
        RefreshCodexRequests();
        try
        {
            return await pending.Answer.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await Dispatcher.InvokeAsync(() =>
            {
                _pendingCodexInteractions.Remove(pending);
                RefreshCodexRequests();
            }).Task.ConfigureAwait(false);
        }
    }

    private void RefreshCodexRequests()
    {
        var pending = _pendingCodexInteractions.Where(item => item.IsPending).ToArray();
        ApprovalsButton.IsEnabled = pending.Length > 0;
        ApprovalsButton.Content = pending.Length == 0 ? "承認" : $"承認 {pending.Length}";

        var selection = _displayedCodexRequest is { IsPending: true } current ? current : pending.FirstOrDefault();
        _refreshingCodexRequests = true;
        CodexPendingSelector.ItemsSource = pending;
        CodexPendingSelector.SelectedItem = selection;
        CodexPendingSelector.Visibility = pending.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        _refreshingCodexRequests = false;

        var batch = pending.Where(item => item.Request.CanBatch).ToArray();
        CodexBatchReview.IsExpanded = false;
        CodexBatchItems.ItemsSource = batch;
        CodexBatchReview.Visibility = batch.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        AcceptCodexBatchButton.Content = $"{batch.Length}件を今回だけ許可";

        DisplayCodexRequest(selection);
        if (pending.Length != 0)
            SetChatActivity($"{pending.Length}件の確認を待っています…", waitingForUser: true);
        else
        {
            CodexConfirmation.Visibility = Visibility.Collapsed;
            SetChatActivity("Codexの処理を再開中…");
        }
    }

    private void ToggleApprovals(object sender, RoutedEventArgs e)
    {
        if (_pendingCodexInteractions.Any(item => item.IsPending))
            CodexConfirmation.Visibility = CodexConfirmation.Visibility == Visibility.Visible
                ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SelectPendingCodexInteraction(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshingCodexRequests)
            DisplayCodexRequest(CodexPendingSelector.SelectedItem as PendingCodexInteraction);
    }

    private void DisplayCodexRequest(PendingCodexInteraction? pending)
    {
        if (ReferenceEquals(_displayedCodexRequest, pending))
            return;
        _displayedCodexRequest = pending;
        _codexFields.Clear();
        CodexConfirmationFields.Children.Clear();
        CodexAccessSelector.ItemsSource = null;
        if (pending is null)
            return;

        var request = pending.Request;
        bool asksQuestions = request.Questions.Count != 0;
        bool hasAccessChoices = request.AccessChoices is { Count: > 1 };
        CodexConfirmationTitle.Text = request.Title;
        CodexAccessSelector.ItemsSource = request.AccessChoices;
        CodexAccessSelector.SelectedIndex = hasAccessChoices ? 0 : -1;
        CodexAccessPanel.Visibility = hasAccessChoices ? Visibility.Visible : Visibility.Collapsed;
        if (request.Details.Length != 0)
            CodexConfirmationFields.Children.Add(new TextBlock { Text = request.Details, TextWrapping = TextWrapping.Wrap });
        foreach (var question in request.Questions)
        {
            CodexConfirmationFields.Children.Add(new TextBlock
            {
                Text = question.Prompt, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 3)
            });
            System.Windows.Controls.ComboBox? choices = null;
            if (question.Options.Count != 0)
            {
                choices = new System.Windows.Controls.ComboBox { MinHeight = 28 };
                foreach (var option in question.Options)
                    choices.Items.Add(new ComboBoxItem { Content = option.Label, ToolTip = option.Description });
                choices.SelectionChanged += (_, _) => UpdateCodexAccept();
                CodexConfirmationFields.Children.Add(choices);
            }

            Func<string> readChoice = () =>
                (choices?.SelectedItem as ComboBoxItem)?.Content as string ?? "";
            if (!question.FreeText)
                _codexFields.Add(question.Id, readChoice);
            else if (question.Secret)
            {
                var input = new PasswordBox { MinHeight = 28 };
                input.PasswordChanged += (_, _) => UpdateCodexAccept();
                CodexConfirmationFields.Children.Add(input);
                _codexFields.Add(question.Id, () => readChoice() is { Length: > 0 } option ? option : input.Password);
            }
            else
            {
                var input = new System.Windows.Controls.TextBox { MinHeight = 28 };
                input.TextChanged += (_, _) => UpdateCodexAccept();
                CodexConfirmationFields.Children.Add(input);
                _codexFields.Add(question.Id, () => readChoice() is { Length: > 0 } option ? option : input.Text);
            }
        }

        AcceptCodexButton.Content = asksQuestions ? "回答を送る" : hasAccessChoices ? "許可" : "今回だけ許可";
        DeclineCodexButton.Content = asksQuestions ? "キャンセル" : "拒否";
        UpdateCodexAccept();
    }

    private void UpdateCodexAccept() => AcceptCodexButton.IsEnabled =
        _displayedCodexRequest is { IsPending: true } && _codexFields.Values.All(read => !string.IsNullOrWhiteSpace(read()));

    private void AcceptCodexInteraction(object sender, RoutedEventArgs e)
    {
        if (_displayedCodexRequest is not { IsPending: true } pending || !AcceptCodexButton.IsEnabled)
            return;
        pending.Answer.TrySetResult(CodexAccessSelector.SelectedItem is CodexAccessChoice access
            ? access.Answer() : pending.Request.Answer(_codexFields.ToDictionary(pair => pair.Key, pair => pair.Value())));
        RefreshCodexRequests();
    }

    private void DeclineCodexInteraction(object sender, RoutedEventArgs e)
    {
        if (_displayedCodexRequest is { IsPending: true } pending)
        {
            pending.Answer.TrySetResult(pending.Request.Answer(null));
            RefreshCodexRequests();
        }
    }

    private void AcceptCodexBatch(object sender, RoutedEventArgs e)
    {
        if (!CodexBatchReview.IsExpanded || CodexBatchItems.ItemsSource is not PendingCodexInteraction[] batch)
            return;
        foreach (var pending in batch)
            if (pending.IsPending)
                pending.Answer.TrySetResult(pending.Request.Answer(new Dictionary<string, string>()));
        RefreshCodexRequests();
    }

    private void OpenAddMenu(object sender, RoutedEventArgs e)
    {
        var menu = AddAttachmentButton.ContextMenu;
        menu.PlacementTarget = AddAttachmentButton;
        menu.IsOpen = true;
    }

    private void OpenAccessMenu(object sender, RoutedEventArgs e)
    {
        RefreshAccessMenu();
        var menu = AccessButton.ContextMenu;
        menu.PlacementTarget = AccessButton;
        menu.IsOpen = true;
    }

    private void SelectRevitMcpAccess(object sender, RoutedEventArgs e)
    {
        if (_busy || _pendingHeight is not null)
            return;
        _activeChat.AutoApproveRevitMcp = ReferenceEquals(sender, AutomaticAccessOption);
        RefreshAccessMenu();
        SaveChats();
        ShowReadyStatus();
    }

    private void RefreshAccessMenu()
    {
        bool autoApprove = _activeChat.AutoApproveRevitMcp;
        AccessButton.Content = autoApprove ? "Revit MCP 自動許可 ⌄" : "通常アクセス ⌄";
        DefaultAccessOption.IsChecked = !autoApprove;
        AutomaticAccessOption.IsChecked = autoApprove;
    }

    private async void CaptureModelTarget(object sender, RoutedEventArgs e)
    {
        if (_busy || _pendingHeight is not null)
            return;
        SetBusy(true);
        try
        {
            _modelTarget = await _requests.CaptureSelectionAsync();
            _modelTargetSelected = true;
            Markup.SelectMark(null);
            SetAttachmentExpanded(false);
            Input.Focus();
            ShowReadyStatus();
        }
        catch (Exception ex)
        {
            ShowStatus(ex is ChatException ? ex.Message : "Revitの選択部材を取得できませんでした。");
        }
        finally { SetBusy(false); }
    }

    private void LoadPlan(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "図面画像を開く",
            Filter = "図面画像 (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg",
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true)
            return;

        TryAttachFile(dialog.FileName);
    }

    internal void AttachPlan(string path)
    {
        using var stream = File.OpenRead(path);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 2400;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        AttachImage(image, Path.GetFileName(path));
    }

    private void AttachImage(BitmapSource image, string name)
    {
        RectangleTool.IsChecked = true;
        PlanFile.Text = name;
        PlanFile.ToolTip = PlanFile.Text;
        AttachmentName.Text = name;
        AttachmentPreview.Source = image;
        Markup.LoadImage(image);
        SetAttachmentExpanded(true);
    }

    private static string? ImagePath(IDataObject data)
    {
        if (data.GetDataPresent(DataFormats.FileDrop, autoConvert: false) &&
            data.GetData(DataFormats.FileDrop, autoConvert: false) is string[] { Length: 1 } files)
        {
            string? extension = Path.GetExtension(files[0]);
            if (string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase))
                return files[0];
        }

        return null;
    }

    private void ImageDragOver(object sender, DragEventArgs e)
    {
        bool attachable = !_busy && _pendingHeight is null && ExistingChatPicker.Visibility != Visibility.Visible &&
            ImagePath(e.Data) is not null && (e.AllowedEffects & DragDropEffects.Copy) != 0;
        e.Effects = attachable ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.Visibility = attachable ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private void ImageDragLeave(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;

    private void ImageDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        e.Handled = true;
        if (_busy || _pendingHeight is not null || ExistingChatPicker.Visibility == Visibility.Visible ||
            (e.AllowedEffects & DragDropEffects.Copy) == 0 || ImagePath(e.Data) is not { } path)
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Effects = TryAttachFile(path) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private bool PasteImage()
    {
        try
        {
            if (Clipboard.GetDataObject() is { } data && ImagePath(data) is { } path)
            {
                TryAttachFile(path);
                return true;
            }

            if (!Clipboard.ContainsImage() || Clipboard.GetImage() is not { } image)
                return false;

            double scale = Math.Min(1, 2400.0 / Math.Max(image.PixelWidth, image.PixelHeight));
            BitmapSource preview = scale < 1 ? new TransformedBitmap(image, new ScaleTransform(scale, scale)) : image;
            preview.Freeze();
            AttachImage(preview, "貼り付けた画像");
            return true;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return false;
        }
    }

    private bool TryAttachFile(string path)
    {
        try
        {
            AttachPlan(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException
            or InvalidOperationException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            const string message = "画像を開けませんでした。PNGまたはJPEGを確認してください。";
            if (IsPlanSelected)
            {
                PlanHint.Text = message;
                PlanHint.Visibility = Visibility.Visible;
            }
            else
                ShowStatus(message);
            return false;
        }
    }

    private void SetDrawingMode(object sender, RoutedEventArgs e)
    {
        if (Markup is null)
            return;
        Markup.Mode = sender == PointTool ? DrawingMode.Point :
            sender == ArrowTool ? DrawingMode.Arrow : DrawingMode.Rectangle;
        UpdatePlanHint();
    }

    private void RemoveSelectedMark(object sender, RoutedEventArgs e)
    {
        if (!_busy && Markup.Annotations.Selected is { } mark)
            Markup.RemoveMark(mark.Id);
    }

    private void SelectTarget(object sender, RoutedEventArgs e)
    {
        if (!_busy && sender is System.Windows.Controls.Button { Tag: int id })
        {
            _modelTargetSelected = id == 0 && _modelTarget is not null;
            Markup.SelectMark(_modelTargetSelected ? null : id);
            if (_modelTargetSelected)
                SetAttachmentExpanded(false);
        }
    }

    private void ClearTarget(object sender, RoutedEventArgs e)
    {
        if (!_busy)
        {
            _modelTargetSelected = false;
            Markup.SelectMark(null);
        }
    }

    private void OpenAttachment(object sender, RoutedEventArgs e) => SetAttachmentExpanded(true);

    private void CollapseAttachment(object sender, RoutedEventArgs e) => SetAttachmentExpanded(false);

    private void SetAttachmentExpanded(bool expanded)
    {
        PlanTools.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        InlineImageRow.Height = expanded ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
        RefreshWorkspace();
    }

    private void UpdatePlanHint()
    {
        if (PlanHint is null || RemoveMarkButton is null)
            return;
        var selected = Markup.Annotations.Selected;
        if (selected is not null)
            _modelTargetSelected = false;
        RemoveMarkButton.IsEnabled = selected is not null;
        PlanHint.Text = Markup.Mode switch
        {
            DrawingMode.Rectangle => "囲みたい範囲をドラッグ",
            DrawingMode.Point => "示したい位置をクリック",
            DrawingMode.Arrow => "矢印の始点から先端へドラッグ",
            _ => ""
        };
        PlanHint.Visibility = PlanHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RefreshTargets();
        RefreshComposer();
    }

    private void RefreshTargets()
    {
        if (TargetStrip is null)
            return;
        var selected = Markup.Annotations.Selected;
        TargetStrip.Visibility = Markup.HasMarks || _modelTarget is not null ? Visibility.Visible : Visibility.Collapsed;
        ActiveTargetCard.Visibility = selected is not null || _modelTargetSelected ? Visibility.Visible : Visibility.Collapsed;
        var chips = Markup.Annotations.Marks
            .Select(mark => new TargetChip(mark.Id, mark.Label, mark == selected)).ToList();
        if (_modelTarget is { } model)
            chips.Insert(0, new TargetChip(0, $"{model.Label} {model.Elements.Count}件", _modelTargetSelected));
        TargetChips.ItemsSource = chips;
        TargetSummary.Text = _modelTargetSelected && _modelTarget is { } current
            ? $"対象  {current.Label}{current.Elements.Count}件 · {current.DocumentTitle}"
            : selected is null ? "" : $"画像の注釈  {selected.Label}";
    }

    private bool IsPlanSelected => PlanTools?.Visibility == Visibility.Visible;

    private void InputChanged(object sender, TextChangedEventArgs e) => RefreshComposer();

    private void RefreshWorkspace()
    {
        if (Status is null || Markup is null)
            return;
        RefreshComposer();
        RefreshEmptyConversation();
        if (!_busy)
            ShowReadyStatus();
        if (!IsPlanSelected)
            Transcript?.ScrollToEnd();
    }

    private void RefreshComposer()
    {
        if (Composer is null || SendButton is null || Placeholder is null || Markup is null || Input is null)
            return;

        bool plan = IsPlanSelected;
        bool hasText = !string.IsNullOrWhiteSpace(Input.Text);
        var attachmentVisible = !plan && Markup.HasImage;
        AttachmentButton.Visibility = attachmentVisible ? Visibility.Visible : Visibility.Collapsed;
        Placeholder.Text = _modelTargetSelected ? "選択した部材について入力"
            : _activeChat.Shared ? "会話の続きを入力" : "メッセージを書く";
        SendButton.IsEnabled = !_busy && _pendingHeight is null && hasText;
    }

    private void ShowReadyStatus() => ShowStatus(IsPlanSelected ? ""
        : _historyUnreadable ? "チャット履歴を読み込めません。新しい会話の履歴は保存されません。"
        : _historySaveFailed ? "チャット履歴を保存できませんでした。"
        : _activeChat.Shared ? "Codexの既存チャット · MCP設定を使用"
        : "Codex · 図面はRevit内で使用");

    private void ShowStatus(string message)
    {
        Status.Text = message;
        Status.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshEmptyConversation()
    {
        var visibility = Messages.Children.Count == 0 && !Markup.HasImage
            ? Visibility.Visible : Visibility.Collapsed;
        EmptyConversation.Visibility = ViewSuggestion.Visibility = visibility;
    }

    private System.Windows.Controls.TextBox AppendMessage(string author, string text, bool user = false, RevitTarget? result = null)
    {
        var body = new System.Windows.Controls.TextBox
        {
            Text = text,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0, user ? 0 : 3, 0, 0)
        };
        var block = new StackPanel();
        if (!user)
            block.Children.Add(new TextBlock
            {
                Text = author,
                FontSize = 12,
                Foreground = (Brush)FindResource("Muted"),
                FontWeight = FontWeights.SemiBold
            });
        block.Children.Add(body);
        if (result is not null)
        {
            var select = new System.Windows.Controls.Button
            {
                Content = $"Revitで{result.Label}{result.Elements.Count}件を選択",
                Style = (Style)FindResource("Action"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 4, 0, 0)
            };
            select.Click += async (_, _) =>
            {
                if (_busy || _pendingHeight is not null)
                    return;
                SetBusy(true);
                try { ShowStatus(await _requests.SelectResultAsync(result)); }
                catch (Exception ex) { ShowStatus(ex is ChatException ? ex.Message : "結果の部材を選択できませんでした。"); }
                finally { SetBusy(false); }
            };
            block.Children.Add(select);
        }
        Messages.Children.Add(new Border
        {
            Background = user ? new SolidColorBrush(Color.FromRgb(223, 241, 233)) : Brushes.Transparent,
            CornerRadius = new CornerRadius(15),
            Padding = user ? new Thickness(11, 8, 11, 8) : new Thickness(3, 5, 8, 5),
            Margin = new Thickness(user ? 28 : 0, 0, user ? 0 : 14, 8),
            HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Stretch,
            Child = block
        });
        RefreshEmptyConversation();
        Transcript.ScrollToEnd();
        return body;
    }
}
