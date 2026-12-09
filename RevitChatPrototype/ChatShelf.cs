using System.IO;
using System.Text.Json;

namespace RevitChatPrototype;

internal sealed record DisplayMessage(string Author, string Text, bool IsUser,
    [property: System.Text.Json.Serialization.JsonIgnore] RevitTarget? Result = null);

internal sealed class PanelChat
{
    public string Key { get; init; } = Guid.NewGuid().ToString("N");
    public string? CodexId { get; set; }
    public bool Shared { get; set; }
    public bool AutoApproveRevitMcp { get; set; }
    public string Title { get; set; } = "新しいチャット";
    public List<DisplayMessage> Messages { get; init; } = [];
}

internal sealed class ChatShelf
{
    internal static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RevitChatPrototype", "CodexChats");
    internal static string WorkspacePath => Path.Combine(DirectoryPath, "workspace");

    private readonly string _directory;
    private readonly string _path;

    public ChatShelf(string? directory = null)
    {
        _directory = directory ?? DirectoryPath;
        _path = Path.Combine(_directory, "history.json");
    }
    public List<PanelChat> Chats { get; private set; } = [];
    public string? SelectedKey { get; set; }

    public void Load()
    {
        if (!File.Exists(_path))
            return;
        var saved = JsonSerializer.Deserialize<SavedChats>(File.ReadAllText(_path))
            ?? throw new JsonException("Chat history is missing.");
        Chats = saved.Chats;
        SelectedKey = saved.SelectedKey;
    }

    public void Save()
    {
        Directory.CreateDirectory(_directory);
        string pending = Path.Combine(_directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(new SavedChats(SelectedKey, Chats)));
            File.Move(pending, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(pending))
                File.Delete(pending);
        }
    }

    private sealed record SavedChats(string? SelectedKey, List<PanelChat> Chats);
}
