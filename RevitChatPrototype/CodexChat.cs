using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RevitChatPrototype;

internal class ChatException(string message) : Exception(message);
internal sealed class CodexWriterConflictException() :
    ChatException("このチャットは別のCodexで開かれています。送信文は下書きに残しました。");

internal sealed record CodexThreadSummary(string Id, string Title,
    string ProjectKey = "unassigned", string ProjectName = "プロジェクト未設定");
internal sealed record CodexPage<T>(IReadOnlyList<T> Items, string? NextCursor);

internal sealed class CodexChat : IDisposable
{
    private const string RevitMcpServer = "revitMcpPhase5";
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly Regex CurrentViewQuestion = new(
        @"^(?:revit(?:で|の)?)?(?:(?:今|いま|現在|アクティブ)(?:の)?(?:開いている|表示中の)?|開いている|表示中(?:の)?)(?:ビュー|view)(?:名|の名前)?(?:って|を|は|が)?(?:どれ|何|なに|教えて|表示して|何ですか|どれですか|教えてください|確認したい)?[?？!！。]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ConnectionQuestion = new(
        @"^(?:revit)?(?:mcp)?(?:の)?(?:(?:つないでるけど|繋いでるけど)?(?:接続)?確認(?:して(?:ください)?|でき(?:る|ますか|た)|できたか)?|接続(?:でき(?:る|ますか|た)|状況を教えて)|(?:は)?(?:使える|使えますか))[?？。!！]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string Instructions = "Revitパネルの会話担当です。Revitの操作には設定済みのMCPツールを使ってください。モデルを変更する際に対象や寸法が曖昧なら確認し、ツールの結果を確かめてから報告してください。";
    private readonly HashSet<string> _loaded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ephemeral = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _writeLock = new(1);
    private string? _viewProbeThread;
    private Process? _process;
    private int _nextId;
    private bool _disposed;
    private bool _autoApproveRevitMcp;

    public async Task SetRevitMcpAccessAsync(bool autoApprove)
    {
        if (_autoApproveRevitMcp == autoApprove)
            return;

        await ReleaseSharedWriterAsync().ConfigureAwait(false);
        _autoApproveRevitMcp = autoApprove;
    }

    public static bool IsCurrentViewQuestion(string prompt) =>
        CurrentViewQuestion.IsMatch(Regex.Replace(prompt, @"\s+", ""));

    public static bool IsRevitMcpQuestion(string prompt)
    {
        string compact = Regex.Replace(prompt.Normalize(NormalizationForm.FormKC), @"\s+", "");
        return IsCurrentViewQuestion(compact) || (ConnectionQuestion.IsMatch(compact) &&
            (compact.Contains("mcp", StringComparison.OrdinalIgnoreCase) || compact.Contains("接続", StringComparison.Ordinal)));
    }

    public async Task<string> ReadRevitViewAsync()
    {
        await EnsureConnectedAsync().ConfigureAwait(false);
        _viewProbeThread ??= await StartAsync(ephemeral: true).ConfigureAwait(false);
        var reply = await CallWithTimeoutAsync("mcpServer/tool/call", new
        {
            threadId = _viewProbeThread,
            server = RevitMcpServer,
            tool = "get_current_view_info",
            arguments = new { }
        }).ConfigureAwait(false);
        return FormatRevitView(reply);
    }

    internal static string FormatRevitView(JsonElement reply)
    {
        if (reply.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in content.EnumerateArray())
            {
                if (GetString(part, "type") != "text" || GetString(part, "text") is not { } text)
                    continue;
                try
                {
                    using var details = JsonDocument.Parse(text);
                    var root = details.RootElement;
                    if (GetString(root, "Name") is not { Length: > 0 } name ||
                        GetString(root, "ViewType") is not { Length: > 0 } kind)
                        continue;
                    string scale = root.TryGetProperty("Scale", out var value) && value.ValueKind == JsonValueKind.Number &&
                        value.TryGetInt32(out int ratio) && ratio > 0
                        ? $"\n縮尺 1:{ratio}" : "";
                    return $"Revit MCPで現在のビューを確認しました。\n{ name }（{kind}）{scale}";
                }
                catch (JsonException)
                {
                    if (text.Contains("ECONNREFUSED", StringComparison.OrdinalIgnoreCase))
                        throw new ChatException("Revit MCPに接続できません。プロジェクトを開き、Revit MCP Switchをオンにしてください。");
                    throw new ChatException($"Revit MCPのビュー取得に失敗しました。{text}");
                }
            }
        }
        throw new ChatException("Revit MCPからビュー情報が返りませんでした。Revitでプロジェクトとビューを開いてください。");
    }

    public Task<string> StartAsync() => StartAsync(ephemeral: false);

    internal async Task<string> StartAsync(bool ephemeral)
    {
        await EnsureConnectedAsync().ConfigureAwait(false);
        var response = await CallWithTimeoutAsync("thread/start", new
        {
            cwd = ChatShelf.WorkspacePath,
            approvalPolicy = ephemeral ? "never" : "on-request",
            sandbox = "read-only",
            developerInstructions = ephemeral ? null : Instructions,
            ephemeral
        }).ConfigureAwait(false);
        var id = RequiredString(response.GetProperty("thread"), "id");
        _loaded.Add(id);
        if (ephemeral)
            _ephemeral.Add(id);
        return id;
    }

    public async Task<CodexPage<CodexThreadSummary>> ListChatsAsync(string? query, string? cursor)
    {
        await EnsureConnectedAsync().ConfigureAwait(false);
        var result = await CallWithTimeoutAsync("thread/list", new
        {
            cursor,
            limit = 25,
            sortKey = "updated_at",
            searchTerm = query,
            sourceKinds = new[] { "cli", "vscode", "appServer" },
            modelProviders = Array.Empty<string>()
        }).ConfigureAwait(false);
        var items = result.GetProperty("data").EnumerateArray()
            .Select(SummarizeThread).ToArray();
        return new CodexPage<CodexThreadSummary>(items, GetString(result, "nextCursor"));
    }

    public async Task<CodexPage<DisplayMessage>> ReadHistoryAsync(string threadId, string? cursor = null,
        bool refreshConnection = false)
    {
        if (refreshConnection && _loaded.Contains(threadId))
            await ReleaseSharedWriterAsync().ConfigureAwait(false);
        await EnsureConnectedAsync().ConfigureAwait(false);
        var response = await CallWithTimeoutAsync("thread/turns/list", new
        {
            threadId,
            cursor,
            limit = 25,
            sortDirection = "desc",
            itemsView = "full"
        }).ConfigureAwait(false);
        var messages = new List<DisplayMessage>();
        foreach (var turn in response.GetProperty("data").EnumerateArray().Reverse())
        {
            if (!turn.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var item in items.EnumerateArray())
            {
                if (GetString(item, "type") == "agentMessage" && GetString(item, "text") is { Length: > 0 } reply)
                    messages.Add(new DisplayMessage("Codex", reply, false));
                else if (GetString(item, "type") == "userMessage" &&
                         item.TryGetProperty("content", out var input) && input.ValueKind == JsonValueKind.Array)
                {
                    string text = string.Join("\n", input.EnumerateArray().Select(part =>
                        GetString(part, "type") switch
                        {
                            "text" => GetString(part, "text"),
                            "image" or "localImage" => "［画像添付］",
                            _ => null
                        }).Where(text => !string.IsNullOrWhiteSpace(text)));
                    if (text.Length > 0)
                        messages.Add(new DisplayMessage("あなた", text, true));
                }
            }
        }
        return new CodexPage<DisplayMessage>(messages, GetString(response, "nextCursor"));
    }

    public async Task<CodexThreadSummary> ForkAsync(string threadId, string title)
    {
        await EnsureConnectedAsync().ConfigureAwait(false);
        var result = await CallWithTimeoutAsync("thread/fork", new
        {
            threadId,
            approvalPolicy = "on-request",
            sandbox = "read-only",
            excludeTurns = true
        }).ConfigureAwait(false);
        string id = RequiredString(result.GetProperty("thread"), "id");
        _loaded.Add(id);
        return new CodexThreadSummary(id, title + "（Revitのコピー）");
    }

    public async Task<string> ReplyAsync(string threadId, string prompt, bool sharedThread = false,
        string? turnInstruction = null, IProgress<string>? replyProgress = null,
        Func<CodexInteraction, CancellationToken, Task<object>>? interact = null,
        IProgress<string>? activityProgress = null)
    {
        // A desktop client may have appended turns since this panel last opened the chat.
        if (sharedThread && _loaded.Contains(threadId))
            await ReleaseSharedWriterAsync().ConfigureAwait(false);
        await EnsureConnectedAsync().ConfigureAwait(false);
        if (!_loaded.Contains(threadId))
        {
            await CallWithTimeoutAsync("thread/resume", new
            {
                threadId,
                cwd = sharedThread ? null : ChatShelf.WorkspacePath,
                approvalPolicy = "on-request",
                sandbox = "read-only",
                developerInstructions = sharedThread ? turnInstruction : Instructions,
                excludeTurns = true
            }).ConfigureAwait(false);
            _loaded.Add(threadId);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var requests = new Dictionary<string, (CancellationTokenSource Cancellation, Task Work)>();
        try
        {
            async Task RespondAsync(JsonElement id, CodexInteraction? prompt, CancellationToken ct)
            {
                try
                {
                    if (prompt is null || interact is null)
                        await WriteUnsupportedRequestAsync(id, ct).ConfigureAwait(false);
                    else
                    {
                        var result = await interact(prompt, ct).ConfigureAwait(false);
                        await WriteAsync(new { id, result }, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception)
                {
                    timeout.Cancel();
                }
            }

            void QueueRequest(JsonElement request)
            {
                var id = request.GetProperty("id");
                string key = id.GetRawText();
                if (requests.ContainsKey(key))
                    return;
                var prompt = request.TryGetProperty("params", out var parameters) &&
                    GetString(parameters, "threadId") == threadId && GetString(request, "method") is { } method
                    ? CodexInteraction.Parse(method, parameters) : null;
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                requests.Add(key, (cancellation, RespondAsync(id, prompt, cancellation.Token)));
            }

            var buffered = new List<JsonElement>();
            var result = await CallAsync("turn/start", new
            {
                threadId,
                input = new[] { new { type = "text", text = prompt } }
            }, timeout.Token, buffered, QueueRequest).ConfigureAwait(false);
            string turnId = RequiredString(result.GetProperty("turn"), "id");
            var replies = new Dictionary<string, string>(StringComparer.Ordinal);
            var visibleReplies = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
            var runningTools = new Dictionary<string, string>(StringComparer.Ordinal);
            string? lastActivity = null;
            void PublishActivity(string status)
            {
                string activity = runningTools.Count > 0 ? runningTools.Values.Last() : status;
                if (activity == lastActivity)
                    return;
                lastActivity = activity;
                activityProgress?.Report(activity);
            }
            PublishActivity("Codexが応答を準備中…");

            long lastProgress = 0;
            void PublishPreview(bool force = false)
            {
                if (replyProgress is null || visibleReplies.Count == 0)
                    return;
                long now = Environment.TickCount64;
                if (!force && lastProgress != 0 && now - lastProgress < 45)
                    return;
                lastProgress = now;
                replyProgress.Report(string.Join("\n\n", visibleReplies.Values));
            }

            int index = 0;
            while (true)
            {
                var message = index < buffered.Count ? buffered[index++] :
                    await ReadAsync(timeout.Token, QueueRequest).ConfigureAwait(false);
                if (!message.TryGetProperty("params", out var parameters) ||
                    GetString(parameters, "threadId") != threadId)
                    continue;

                switch (GetString(message, "method"))
                {
                    case "serverRequest/resolved":
                        if (parameters.TryGetProperty("requestId", out var resolved) &&
                            requests.TryGetValue(resolved.GetRawText(), out var pending))
                            await pending.Cancellation.CancelAsync().ConfigureAwait(false);
                        break;

                    case "item/started" when GetString(parameters, "turnId") == turnId:
                        if (parameters.TryGetProperty("item", out var started) &&
                            GetString(started, "id") is { } startedId &&
                            DescribeRunningTool(started) is { } label)
                        {
                            runningTools[startedId] = label;
                            PublishActivity("Codexが応答を準備中…");
                        }
                        break;

                    case "item/agentMessage/delta" when replyProgress is not null &&
                        GetString(parameters, "turnId") == turnId &&
                        GetString(parameters, "itemId") is { } itemId &&
                        GetString(parameters, "delta") is { Length: > 0 } delta:
                        if (!visibleReplies.TryGetValue(itemId, out var builder))
                            visibleReplies[itemId] = builder = new StringBuilder();
                        builder.Append(delta);
                        PublishActivity("Codexの返信を受信中…");
                        PublishPreview();
                        break;

                    case "item/completed" when GetString(parameters, "turnId") == turnId:
                        if (!parameters.TryGetProperty("item", out var item) ||
                            GetString(item, "id") is not { } completedId)
                            break;
                        if (runningTools.Remove(completedId))
                            PublishActivity("Codexが応答を準備中…");
                        if (GetString(item, "type") == "agentMessage" &&
                            GetString(item, "text") is { Length: > 0 } text)
                        {
                            AddReply(item, replies);
                            if (replyProgress is not null)
                            {
                                visibleReplies[completedId] = new StringBuilder(text);
                                PublishPreview(force: true);
                            }
                        }
                        break;

                    case "turn/completed" when parameters.TryGetProperty("turn", out var turn)
                        && GetString(turn, "id") == turnId:
                        if (GetString(turn, "status") != "completed")
                            throw new ChatException($"Codexの応答が完了しませんでした。{ReadError(turn)}");
                        if (turn.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                            foreach (var finalItem in items.EnumerateArray())
                                AddReply(finalItem, replies);
                        if (replies.Count == 0)
                            throw new ChatException("Codexから表示できる返信が返りませんでした。");
                        return string.Join("\n\n", replies.Values);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException)
        {
            Disconnect();
            throw new ChatException("Codexとの通信が中断されたか、応答が時間内に届きませんでした。");
        }
        finally
        {
            await timeout.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(requests.Values.Select(request => request.Work)).ConfigureAwait(false);
            foreach (var request in requests.Values)
                request.Cancellation.Dispose();
            if (_loaded.Contains(threadId) && !_ephemeral.Contains(threadId))
                await ReleaseSharedWriterAsync().ConfigureAwait(false);
        }
    }

    private async Task EnsureConnectedAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_process is { HasExited: false })
            return;

        Disconnect();
        try
        {
            Directory.CreateDirectory(ChatShelf.WorkspacePath);
            var start = new ProcessStartInfo(ResolveExecutable())
            {
                WorkingDirectory = ChatShelf.WorkspacePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = Utf8,
                StandardOutputEncoding = Utf8,
                StandardErrorEncoding = Utf8
            };
            start.ArgumentList.Add("app-server");
            start.ArgumentList.Add("--listen");
            start.ArgumentList.Add("stdio://");
            if (_autoApproveRevitMcp)
            {
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add($"mcp_servers.{RevitMcpServer}.default_tools_approval_mode=\"approve\"");
            }
            var process = Process.Start(start) ?? throw new ChatException("Codex App Serverを起動できませんでした。");
            _process = process;
            // Drain diagnostics so a full stderr pipe cannot block protocol output.
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();

            await CallWithTimeoutAsync("initialize", new
            {
                clientInfo = new { name = "revit_chat_panel", title = "Revit Chat Panel", version = "0.1.0" },
                capabilities = new { experimentalApi = true, optOutNotificationMethods = new[] { "item/reasoning/textDelta" } }
            }).ConfigureAwait(false);
            await WriteAsync(new { method = "initialized", @params = new { } }, CancellationToken.None).ConfigureAwait(false);
            var account = await CallWithTimeoutAsync("account/read", new { refreshToken = false }).ConfigureAwait(false);
            if (account.TryGetProperty("requiresOpenaiAuth", out var requires) && requires.ValueKind == JsonValueKind.True &&
                (!account.TryGetProperty("account", out var user) || user.ValueKind == JsonValueKind.Null))
                throw new ChatException("Codexにログインしてから再試行してください。");
        }
        catch (Exception ex)
        {
            Disconnect();
            if (ex is Win32Exception or IOException)
                throw new ChatException("Codex App Serverを起動できません。Codex CLIを確認してください。");
            throw;
        }
    }

    private async Task<JsonElement> CallWithTimeoutAsync(string method, object parameters)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            return await CallAsync(method, parameters, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException)
        {
            Disconnect();
            throw new ChatException("Codex App Serverから応答がありません。Codexの起動とログインを確認してください。");
        }
    }

    private async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken ct,
        List<JsonElement>? buffered = null,
        Action<JsonElement>? queueRequest = null)
    {
        int id = ++_nextId;
        await WriteAsync(new { id, method, @params = parameters }, ct).ConfigureAwait(false);

        while (true)
        {
            var message = await ReadAsync(ct, queueRequest).ConfigureAwait(false);
            if (message.TryGetProperty("id", out var responseId) &&
                responseId.ValueKind == JsonValueKind.Number && responseId.GetInt32() == id)
            {
                if (message.TryGetProperty("error", out var error))
                {
                    string? description = GetString(error, "message");
                    if (description?.Contains("already has an active writer", StringComparison.OrdinalIgnoreCase) == true)
                        throw new CodexWriterConflictException();
                    throw new ChatException($"Codexからエラーが返りました。{description}");
                }
                return message.GetProperty("result");
            }

            if (buffered is not null && GetString(message, "method") is "item/started" or "item/completed" or
                "turn/completed" or "item/agentMessage/delta" or "serverRequest/resolved")
                buffered.Add(message);
        }
    }

    private async Task<JsonElement> ReadAsync(CancellationToken ct, Action<JsonElement>? queueRequest = null)
    {
        var stdout = (_process ?? throw new IOException()).StandardOutput;
        while (true)
        {
            string line = await stdout.ReadLineAsync(ct).ConfigureAwait(false) ?? throw new EndOfStreamException();
            if (string.IsNullOrWhiteSpace(line))
                continue;
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (GetString(root, "method") is not null && root.TryGetProperty("id", out var id))
            {
                if (queueRequest is not null)
                    queueRequest(root.Clone());
                else
                    await WriteUnsupportedRequestAsync(id, ct).ConfigureAwait(false);
                continue;
            }
            return root.Clone();
        }
    }

    private Task WriteUnsupportedRequestAsync(JsonElement id, CancellationToken ct) =>
        WriteAsync(new { id, error = new { code = -32601, message = "Request is unavailable in Revit Chat Panel." } }, ct);

    private async Task WriteAsync(object message, CancellationToken ct)
    {
        var stdin = (_process ?? throw new IOException()).StandardInput;
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Keep each JSONL message intact even if one of the pending approvals is withdrawn.
            ct.ThrowIfCancellationRequested();
            await stdin.WriteLineAsync(JsonSerializer.Serialize(message)).ConfigureAwait(false);
            await stdin.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static void AddReply(JsonElement item, Dictionary<string, string> replies)
    {
        if (GetString(item, "type") == "agentMessage" && GetString(item, "id") is { } id &&
            GetString(item, "text") is { Length: > 0 } text)
            replies[id] = text;
    }

    private static string? DescribeRunningTool(JsonElement item) => GetString(item, "type") switch
    {
        "mcpToolCall" when GetString(item, "server")?.StartsWith("revit", StringComparison.OrdinalIgnoreCase) == true
            => "Revit MCPを実行中…",
        "mcpToolCall" or "dynamicToolCall" => "Codexがツールを実行中…",
        "commandExecution" => "Codexがコマンドを実行中…",
        "webSearch" => "Codexがウェブを検索中…",
        "fileChange" => "Codexがファイルを更新中…",
        _ => null
    };

    private static string ReadError(JsonElement turn) =>
        turn.TryGetProperty("error", out var error) ? GetString(error, "message") ?? "" : "";

    private static string RequiredString(JsonElement obj, string property) =>
        GetString(obj, property) ?? throw new ChatException("CodexがチャットIDを返しませんでした。");

    internal static CodexThreadSummary SummarizeThread(JsonElement thread)
    {
        string? projectId = GetString(thread, "projectId");
        string? cwd = GetString(thread, "cwd")?.TrimEnd('/', '\\');
        string? origin = thread.TryGetProperty("gitInfo", out var git) ? GetString(git, "originUrl") : null;
        string? repo = null;
        if (!string.IsNullOrWhiteSpace(origin))
        {
            repo = Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Host.Length > 0
                ? uri.Host + uri.AbsolutePath
                : origin;
            repo = repo.TrimEnd('/');
            if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                repo = repo[..^4];
        }

        string key = !string.IsNullOrWhiteSpace(projectId) ? "project:" + projectId
            : !string.IsNullOrWhiteSpace(repo) ? "repo:" + repo.ToLowerInvariant()
            : !string.IsNullOrWhiteSpace(cwd) ? "cwd:" + cwd.Replace('/', '\\').ToUpperInvariant()
            : "unassigned";
        string? label = LeafName(repo) ?? LeafName(cwd);
        if (string.Equals(cwd, ChatShelf.WorkspacePath, StringComparison.OrdinalIgnoreCase))
            label = "Revitチャット";
        return new CodexThreadSummary(RequiredString(thread, "id"), TitleOrPreview(thread), key,
            label ?? "プロジェクト未設定");
    }

    private static string? LeafName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var name = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static string TitleOrPreview(JsonElement thread)
    {
        var name = GetString(thread, "name");
        if (!string.IsNullOrWhiteSpace(name))
            return name;
        var preview = GetString(thread, "preview");
        if (string.IsNullOrWhiteSpace(preview))
            return "無題のCodexチャット";
        var text = preview.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return text.Length > 100 ? text[..100] + "…" : text;
    }

    private static string? GetString(JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out var content) &&
        content.ValueKind == JsonValueKind.String ? content.GetString() : null;

    private static string ResolveExecutable()
    {
        string? configured = Environment.GetEnvironmentVariable("REVIT_CODEX_EXE", EnvironmentVariableTarget.User)
            ?? Environment.GetEnvironmentVariable("REVIT_CODEX_EXE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (Path.IsPathFullyQualified(configured) && File.Exists(configured) &&
                string.Equals(Path.GetExtension(configured), ".exe", StringComparison.OrdinalIgnoreCase))
                return configured;
            throw new ChatException("REVIT_CODEX_EXE にCodex実行ファイルの絶対パスを設定してください。");
        }

        string arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture ==
            System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";
        string triple = arch == "arm64" ? "aarch64-pc-windows-msvc" : "x86_64-pc-windows-msvc";
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
        foreach (string entry in directories)
        {
            string directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory))
                continue;
            string native = Path.Combine(directory, "node_modules", "@openai", "codex", "node_modules", "@openai",
                $"codex-win32-{arch}", "vendor", triple, "bin", "codex.exe");
            if (File.Exists(native))
                return native;
            string exe = Path.Combine(directory, "codex.exe");
            if (File.Exists(exe))
                return exe;
        }
        throw new ChatException("Codex CLIが見つかりません。インストールするか、REVIT_CODEX_EXE に実行ファイルを指定してください。");
    }

    private async Task ReleaseSharedWriterAsync()
    {
        if (_process is not { } process)
            return;
        _process = null;
        _loaded.Clear();
        _ephemeral.Clear();
        _viewProbeThread = null;
        try
        {
            process.StandardInput.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(1250));
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
        {
            StopProcess(process);
            using var stopped = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
            try { await process.WaitForExitAsync(stopped.Token).ConfigureAwait(false); }
            catch (Exception waitError) when (waitError is OperationCanceledException or InvalidOperationException) { }
        }
        finally
        {
            process.Dispose();
        }
    }

    private static void StopProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
    }

    private void Disconnect()
    {
        _loaded.Clear();
        _ephemeral.Clear();
        _viewProbeThread = null;
        if (_process is not { } process)
            return;
        _process = null;
        try { process.StandardInput.Close(); }
        catch (IOException) { }
        StopProcess(process);
        process.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        Disconnect();
    }
}
