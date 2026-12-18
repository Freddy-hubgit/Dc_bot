using System.Text.Json;
using System.Text.Json.Serialization;

namespace DcBot;

// IDs werden als JSON-Strings gespeichert (auch JavaScript kann sie exakt lesen).
internal sealed record ReactionRoleBinding(
    ulong GuildId, ulong ChannelId, ulong MessageId,
    string EmojiKey, string EmojiDisplay, ulong RoleId);

internal interface IReactionRoleStore
{
    string StorageDescription { get; }
    int Count { get; }
    ReactionRoleBinding? Find(ulong channelId, ulong messageId, string emojiKey);
    IReadOnlyList<ReactionRoleBinding> ForGuild(ulong guildId);
    Task AddAsync(ReactionRoleBinding binding);
    Task RemoveAsync(ReactionRoleBinding binding);
}

internal sealed class ReactionRoleStore : IReactionRoleStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString
    };

    private readonly string _filePath;
    private volatile ReactionRoleBinding[] _bindings;

    public ReactionRoleStore(string directory)
    {
        DirectoryPath = Path.GetFullPath(directory);
        Directory.CreateDirectory(DirectoryPath);
        _filePath = Path.Combine(DirectoryPath, "reaction-roles.json");

        _bindings = File.Exists(_filePath)
            ? JsonSerializer.Deserialize<ReactionRoleBinding[]>(File.ReadAllText(_filePath), JsonOptions)
                ?? throw new InvalidDataException("Leere Konfiguration.")
            : Array.Empty<ReactionRoleBinding>();
    }

    public string DirectoryPath { get; }
    public string StorageDescription => $"JSON: {DirectoryPath}";
    public int Count => _bindings.Length;

    public ReactionRoleBinding? Find(ulong channelId, ulong messageId, string emojiKey) =>
        _bindings.FirstOrDefault(b => b.ChannelId == channelId &&
                                      b.MessageId == messageId && b.EmojiKey == emojiKey);

    public IReadOnlyList<ReactionRoleBinding> ForGuild(ulong guildId) =>
        _bindings.Where(b => b.GuildId == guildId).ToArray();

    // Änderungen werden durch ReactionRoleService serialisiert.
    public Task AddAsync(ReactionRoleBinding binding)
    {
        Save(_bindings.Append(binding).ToArray());
        return Task.CompletedTask;
    }

    public Task RemoveAsync(ReactionRoleBinding binding)
    {
        Save(_bindings.Where(b => b != binding).ToArray());
        return Task.CompletedTask;
    }

    private void Save(ReactionRoleBinding[] updated)
    {
        // Die letzte intakte Datei bleibt erhalten, wenn das Schreiben fehlschlägt.
        string tempPath = _filePath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(updated, JsonOptions));
        File.Move(tempPath, _filePath, overwrite: true);
        _bindings = updated;
    }
}
