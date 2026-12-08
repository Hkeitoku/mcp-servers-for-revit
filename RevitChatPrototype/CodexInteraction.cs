using System.Text.Json;

namespace RevitChatPrototype;

internal sealed record CodexOption(string Label, string? Description = null);
internal sealed record CodexAccessChoice(string Label, string Description, Func<object> Answer);
internal sealed record CodexQuestion(string Id, string Prompt, IReadOnlyList<CodexOption> Options,
    bool FreeText, bool Secret = false);

internal sealed record CodexInteraction(string Title, string Details, IReadOnlyList<CodexQuestion> Questions,
    Func<IReadOnlyDictionary<string, string>?, object> Answer, IReadOnlyList<CodexAccessChoice>? AccessChoices = null,
    bool CanBatch = false)
{
    internal static CodexInteraction? Parse(string method, JsonElement data)
    {
        switch (method)
        {
            case "item/tool/requestUserInput":
                return ParseQuestions(data);

            case "mcpServer/elicitation/request" when Text(data, "mode") is "form" or "openai/form" or "openaiForm":
                if (!data.TryGetProperty("requestedSchema", out var schema) ||
                    schema.ValueKind != JsonValueKind.Object ||
                    (schema.TryGetProperty("properties", out var properties) &&
                     (properties.ValueKind != JsonValueKind.Object || properties.EnumerateObject().Any())) ||
                    (schema.TryGetProperty("required", out var required) &&
                     (required.ValueKind != JsonValueKind.Array || required.GetArrayLength() != 0)) ||
                    Text(data, "message") is not { Length: > 0 } prompt)
                    return null;

                string server = Text(data, "serverName") ?? "MCP";
                string details = prompt;
                IReadOnlyList<CodexAccessChoice>? access = null;
                bool canBatch = false;
                if (data.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
                {
                    if (Text(meta, "tool_name") is { Length: > 0 } tool)
                    {
                        details += $"\n\nツール　{tool}";
                        canBatch = Text(meta, "codex_approval_kind") == "mcp_tool_call";
                    }
                    if (Text(meta, "tool_params_display") is { Length: > 0 } display)
                        details += $"\n{display}";
                    else if (meta.TryGetProperty("tool_params", out var arguments) &&
                        arguments.ValueKind != JsonValueKind.Null)
                        details += $"\n{arguments.GetRawText()}";
                    access = GetAccessChoices(meta);
                }
                return new($"{server} の実行確認", details, [],
                    answer => McpApproval(answer is not null), access, canBatch);

            case "mcpServer/elicitation/request":
                return null;

            case "item/commandExecution/requestApproval":
                string? command = Text(data, "command");
                string? directory = Text(data, "cwd");
                string? reason = Text(data, "reason");
                string? host = data.TryGetProperty("networkApprovalContext", out var network)
                    ? Text(network, "host") : null;
                if (string.IsNullOrWhiteSpace(command) && string.IsNullOrWhiteSpace(host))
                    return null;
                if (data.TryGetProperty("availableDecisions", out var decisions) &&
                    decisions.ValueKind == JsonValueKind.Array &&
                    !decisions.EnumerateArray().Any(decision => decision.ValueKind == JsonValueKind.String &&
                        decision.GetString() == "accept"))
                    return null;
                string commandDetails = string.Join("\n\n", new[] { reason, command,
                    directory is null ? null : $"作業フォルダ　{directory}",
                    host is null ? null : $"接続先　{host}" }.Where(text => !string.IsNullOrWhiteSpace(text)));
                return new("コマンドの実行確認", commandDetails, [],
                    answer => new { decision = answer is null ? "decline" : "accept" });

            default:
                return null;
        }
    }

    private static IReadOnlyList<CodexAccessChoice>? GetAccessChoices(JsonElement meta)
    {
        if (Text(meta, "codex_approval_kind") != "mcp_tool_call" || !meta.TryGetProperty("persist", out var modes))
            return null;

        bool Supports(string mode) => modes.ValueKind switch
        {
            JsonValueKind.String => modes.GetString() == mode,
            JsonValueKind.Array => modes.EnumerateArray().Any(option =>
                option.ValueKind == JsonValueKind.String && option.GetString() == mode),
            _ => false
        };

        var choices = new List<CodexAccessChoice>
        {
            new("今回だけ", "この要求を1回だけ許可します。", () => McpApproval(true))
        };
        if (Supports("session"))
            choices.Add(new("この応答中", "今回の応答が終わるまで、同じツールの許可を記憶します。",
                () => McpApproval(true, "session")));
        if (Supports("always"))
            choices.Add(new("今後もこのツールを許可", "Codexの設定に保存され、別のチャットにも適用されます。",
                () => McpApproval(true, "always")));
        return choices.Count > 1 ? choices : null;
    }

    private static object McpApproval(bool accepted, string? persist = null) => new
    {
        action = accepted ? "accept" : "decline",
        content = accepted ? new Dictionary<string, object>() : null,
        _meta = persist is null ? null : new { persist }
    };

    private static CodexInteraction? ParseQuestions(JsonElement data)
    {
        if (!data.TryGetProperty("questions", out var questions) || questions.ValueKind != JsonValueKind.Array)
            return null;

        var fields = new List<CodexQuestion>();
        var ids = new HashSet<string>();
        foreach (var question in questions.EnumerateArray())
        {
            if (Text(question, "id") is not { Length: > 0 } id ||
                Text(question, "question") is not { Length: > 0 } prompt || !ids.Add(id))
                return null;

            var choices = new List<CodexOption>();
            if (question.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array)
            {
                foreach (var option in options.EnumerateArray())
                {
                    if (Text(option, "label") is { Length: > 0 } label)
                        choices.Add(new(label, Text(option, "description")));
                }
            }

            string? header = Text(question, "header");
            fields.Add(new(id, string.IsNullOrWhiteSpace(header) ? prompt : $"{header}\n{prompt}", choices,
                choices.Count == 0 || Flag(question, "isOther"), Flag(question, "isSecret")));
        }

        if (fields.Count == 0)
            return null;
        return new("Codexからの確認", "", fields, answer => new
        {
            answers = answer?.ToDictionary(pair => pair.Key, pair => new { answers = new[] { pair.Value } }) ?? []
        });
    }

    private static string? Text(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.True;
}
