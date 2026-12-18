using Discord;
using Discord.WebSocket;

namespace DcBot;

// Existing emoji_key column supports a distinct namespace; no database migration is needed.
// Classic reactions never resolve a button binding.
internal static class ButtonRoleComponents
{
    internal const int MaxRoles = 20;
    private const string Prefix = "button:";
    private const string CustomIdPrefix = "br:";
    public static string Key(IEmote emoji) => Prefix + ReactionRoleService.EmojiKey(emoji);
    public static bool IsButton(ReactionRoleBinding binding) =>
        binding.EmojiKey.StartsWith(Prefix, StringComparison.Ordinal);

    public static bool TryParseId(string id, out string action, out ulong messageId, out ulong roleId)
    {
        action = "";
        messageId = roleId = 0;
        var parts = id.Split(':');
        if (parts.Length != 4 || parts[0] != "br" ||
            (parts[1] != "toggle" && parts[1] != "open" && parts[1] != "private") ||
            !ulong.TryParse(parts[2], out messageId) || messageId == 0 ||
            !ulong.TryParse(parts[3], out roleId))
            return false;
        action = parts[1];
        return action == "open" ? roleId == 0 : roleId != 0;
    }

    public static bool HasOnlyPublicButtons(IUserMessage message)
    {
        if (message.Components.Count == 0)
            return false;
        return message.Components.All(row => row is ActionRowComponent actionRow &&
            actionRow.Components.Count > 0 &&
            actionRow.Components.All(component => component is ButtonComponent button &&
                button.CustomId is string id && TryParseId(id, out string action, out ulong source, out _) &&
                action != "private" && source == message.Id));
    }

    // Only use server-local custom emojis that still exist. Unicode can be plain label text.
    private static IEmote? EmoteFor(SocketGuild guild, ReactionRoleBinding binding)
    {
        if (Emote.TryParse(binding.EmojiDisplay, out var custom))
            return guild.Emotes.FirstOrDefault(e => e.Id == custom.Id);
        return null;
    }

    private static string Name(SocketGuild guild, ReactionRoleBinding binding)
    {
        var name = guild.GetRole(binding.RoleId)?.Name ?? "Gelöschte Rolle";
        string emoji = Emote.TryParse(binding.EmojiDisplay, out _) ? "" : binding.EmojiDisplay + " ";
        string label = emoji + name;
        // Leave room for both the selection state and the count suffix.
        if (label.Length <= 60)
            return label;
        int length = char.IsHighSurrogate(label[59]) ? 59 : 60;
        return label[..length] + "…";
    }

    // A signature avoids Discord requests if nothing changed, including the displayed role name.
    public static string Signature(SocketGuild guild, ReactionRoleBinding[] bindings,
        IReadOnlyDictionary<ulong, int> counts, bool complete) =>
        "button:" + string.Join("\n", bindings.Select(b =>
            $"{b.RoleId}:{Name(guild, b)}:{EmoteFor(guild, b)?.ToString()}:{(guild.GetRole(b.RoleId) is null)}:{(complete ? counts[b.RoleId].ToString() : "…")}"));

    public static MessageComponent Public(SocketGuild guild, ReactionRoleBinding[] bindings,
        IReadOnlyDictionary<ulong, int> counts, bool complete)
    {
        var builder = new ComponentBuilder();
        for (int i = 0; i < bindings.Length; i++)
        {
            var b = bindings[i];
            string count = complete ? counts[b.RoleId].ToString() : "…";
            builder.WithButton($"{Name(guild, b)} · {count}", $"br:toggle:{b.MessageId}:{b.RoleId}",
                ButtonStyle.Secondary, emote: EmoteFor(guild, b),
                disabled: guild.GetRole(b.RoleId) is null, row: i / 5);
        }
        builder.WithButton("Meine Rollen verwalten", $"br:open:{bindings[0].MessageId}:0",
            ButtonStyle.Primary, row: (bindings.Length + 4) / 5);
        return builder.Build();
    }

    // Each private button is a toggle, not a bulk overwrite of a possibly stale selection.
    public static MessageComponent Private(SocketGuild guild, ReactionRoleBinding[] bindings, HashSet<ulong> selected)
    {
        var builder = new ComponentBuilder();
        for (int i = 0; i < bindings.Length; i++)
        {
            var b = bindings[i];
            bool hasRole = selected.Contains(b.RoleId);
            builder.WithButton($"{(hasRole ? "✓" : "○")} {Name(guild, b)}",
                $"br:private:{b.MessageId}:{b.RoleId}",
                hasRole ? ButtonStyle.Success : ButtonStyle.Secondary, emote: EmoteFor(guild, b),
                disabled: guild.GetRole(b.RoleId) is null, row: i / 5);
        }
        return builder.Build();
    }
}
