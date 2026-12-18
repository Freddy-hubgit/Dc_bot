using Discord;
using Discord.WebSocket;
using System.Threading.Channels;

namespace DcBot;

internal sealed class ReactionRoleService
{
    private readonly DiscordSocketClient _client;
    private readonly IReactionRoleStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Channel<ReactionWork> _queue = Channel.CreateUnbounded<ReactionWork>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });

    public event Action<ulong, ulong, ulong>? MappingChanged;

    private sealed record ReactionWork(ReactionRoleBinding Binding, ulong UserId, bool Add);

    public ReactionRoleService(DiscordSocketClient client, IReactionRoleStore store)
    {
        _client = client;
        _store = store;
    }

    public static string EmojiKey(IEmote emoji) => emoji is Emote custom
        ? $"custom:{custom.Id}"
        : "unicode:" + emoji.Name.Replace("\uFE0F", "").Replace("\uFE0E", "");

    public static IEmote ParseEmoji(string value)
    {
        value = value.Trim();
        if (Emote.TryParse(value, out var custom))
            return custom;
        if (value.Length == 0 || value.Length > 64 || value.Any(char.IsWhiteSpace) ||
            value.Any(c => c is '<' or '>') || !value.Any(c => c > 127))
            throw new ArgumentException("Gib ein echtes Emoji oder ein Discord-Emoji wie <:name:123456789> ein.");
        return new Emoji(value);
    }

    public IReadOnlyList<ReactionRoleBinding> List(ulong guildId) => _store.ForGuild(guildId);

    public async Task<ulong> CreateMessageAsync(SocketTextChannel channel, string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 2000)
            throw new ArgumentException("Der Text muss 1 bis 2000 Zeichen lang sein.");

        var message = await channel.SendMessageAsync(text, allowedMentions: AllowedMentions.None);
        return message.Id;
    }

    public async Task AddAsync(SocketTextChannel channel, ulong messageId, IEmote emoji, ulong roleId, bool button = false)
    {
        await _gate.WaitAsync();
        try
        {
            var guild = channel.Guild;
            var role = guild.GetRole(roleId);
            string? problem = RoleProblem(guild, role);
            if (problem is not null)
                throw new ArgumentException(problem);

            string key = button ? ButtonRoleComponents.Key(emoji) : EmojiKey(emoji);
            var messageBindings = _store.ForGuild(guild.Id)
                .Where(b => b.ChannelId == channel.Id && b.MessageId == messageId).ToArray();
            if (messageBindings.Any(b => ButtonRoleComponents.IsButton(b) != button))
                throw new ArgumentException("Eine Nachricht kann entweder Reaction Roles oder Button Roles enthalten. Erstelle eine neue Nachricht.");
            if (button && messageBindings.Length >= ButtonRoleComponents.MaxRoles)
                throw new ArgumentException("Diese Nachricht hat bereits 20 Rollen. Erstelle weitere Nachrichten.");
            if (_store.Find(channel.Id, messageId, key) is not null)
                throw new ArgumentException("Dieses Emoji ist auf der Nachricht bereits eingerichtet.");
            if (_store.ForGuild(guild.Id).Any(b => b.RoleId == roleId))
                throw new ArgumentException("Diese Rolle ist auf diesem Server bereits einem Emoji zugeordnet.");

            var message = await channel.GetMessageAsync(messageId) as IUserMessage;
            if (message is null || message.Author.Id != _client.CurrentUser.Id)
                throw new ArgumentException("Nutze eine eigene Bot-Nachricht in diesem Kanal (erstellt mit /rr-create).");

            if (button)
            {
                if (message.Components.Count > 0 && !ButtonRoleComponents.HasOnlyPublicButtons(message))
                    throw new ArgumentException("Die Nachricht hat bereits andere Bedienelemente. Nutze eine neue Bot-Nachricht.");
                if (message.Reactions.Count > 0)
                    throw new ArgumentException("Nutze für Button Roles eine neue Nachricht ohne vorhandene Reaktionen.");
            }
            else
            {
                if (ButtonRoleComponents.HasOnlyPublicButtons(message))
                    throw new ArgumentException("Diese Nachricht enthält noch Button Roles. Nutze eine neue Nachricht.");
                // Erst Emoji testen; nur gültige Zuordnungen speichern.
                await message.AddReactionAsync(emoji);
            }
            await _store.AddAsync(new ReactionRoleBinding(guild.Id, channel.Id, messageId,
                key, emoji.ToString() ?? emoji.Name, roleId));

            MappingChanged?.Invoke(guild.Id, channel.Id, messageId);
            Console.WriteLine($"Reaction Role eingerichtet: Server {guild.Id}, Nachricht {messageId}, Rolle {roleId}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task RemoveAsync(SocketTextChannel channel, ulong messageId, IEmote emoji, bool button = false) =>
        RemoveBindingAsync(channel.Guild.Id, channel.Id, messageId,
            button ? ButtonRoleComponents.Key(emoji) : EmojiKey(emoji));

    // Allows cleaning up a persisted mapping even if the original channel was deleted.
    public async Task RemoveBindingAsync(ulong guildId, ulong channelId, ulong messageId, string key)
    {
        await _gate.WaitAsync();
        try
        {
            var binding = _store.Find(channelId, messageId, key);
            if (binding is null || binding.GuildId != guildId)
                throw new ArgumentException("Für dieses Emoji wurde keine Zuordnung gefunden.");

            await _store.RemoveAsync(binding);
            MappingChanged?.Invoke(guildId, channelId, messageId);
            Console.WriteLine($"Rollenzuordnung deaktiviert: Nachricht {messageId}, Rolle {binding.RoleId}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task Enqueue(ulong messageId, ulong channelId, SocketReaction reaction, bool add)
    {
        if (reaction.UserId == _client.CurrentUser?.Id)
            return Task.CompletedTask;

        var binding = _store.Find(channelId, messageId, EmojiKey(reaction.Emote));
        if (binding is not null)
            _queue.Writer.TryWrite(new ReactionWork(binding, reaction.UserId, add));

        // Keine REST-Anfragen im Gateway-Eventhandler blockieren.
        return Task.CompletedTask;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    await ApplyAsync(work);
                }
                catch (Exception error)
                {
                    Console.WriteLine($"Rollenänderung fehlgeschlagen: {error.GetType().Name}, Rolle {work.Binding.RoleId}. Prüfe Rechte und Hierarchie.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task ApplyAsync(ReactionWork work)
    {
        await _gate.WaitAsync();
        try
        {
            var binding = work.Binding;
            // Entfernte Zuordnungen lösen keine nachträglichen Rollenänderungen aus.
            if (_store.Find(binding.ChannelId, binding.MessageId, binding.EmojiKey) != binding)
                return;

            var guild = _client.GetGuild(binding.GuildId);
            if (guild is null)
                return;
            var role = guild.GetRole(binding.RoleId);
            string? problem = RoleProblem(guild, role);
            if (problem is not null)
            {
                Console.WriteLine($"Rollenänderung übersprungen ({binding.RoleId}): {problem}");
                return;
            }

            // Bei nicht gecachten Mitgliedern lädt Discord.Net das Mitglied per REST.
            var member = await ((IGuild)guild).GetUserAsync(work.UserId, CacheMode.AllowDownload);
            if (member is null || member.IsBot)
                return;

            if (work.Add)
                await member.AddRoleAsync(binding.RoleId);
            else
                await member.RemoveRoleAsync(binding.RoleId);

            Console.WriteLine($"Rolle {(work.Add ? "vergeben" : "entfernt")}: Server {guild.Id}, Rolle {binding.RoleId}");
        }
        finally
        {
            _gate.Release();
        }
    }

    // Reads a fresh member through REST and serializes all toggles with reaction work and mapping edits.
    public async Task<(string? Feedback, MessageComponent Panel)> OpenButtonPanelAsync(
        SocketTextChannel channel, ulong sourceMessageId, ulong userId, ulong? toggleRoleId)
    {
        await _gate.WaitAsync();
        try
        {
            var guild = channel.Guild;
            var bindings = _store.ForGuild(guild.Id)
                .Where(b => b.ChannelId == channel.Id && b.MessageId == sourceMessageId &&
                            ButtonRoleComponents.IsButton(b)).ToArray();
            if (bindings.Length == 0)
                throw new ArgumentException("Diese Button-Rollennachricht ist nicht mehr eingerichtet.");
            IGuildUser? member = await _client.Rest.GetGuildUserAsync(guild.Id, userId);
            if (member is null || member.IsBot)
                throw new ArgumentException("Deine Servermitgliedschaft konnte nicht geprüft werden.");

            var selected = member.RoleIds.ToHashSet();
            string? feedback = null;
            if (toggleRoleId is ulong roleId)
            {
                var binding = bindings.FirstOrDefault(b => b.RoleId == roleId);
                if (binding is null)
                    throw new ArgumentException("Diese Zuordnung wurde entfernt. Öffne die Rollenübersicht neu.");
                var role = guild.GetRole(roleId);
                string? problem = RoleProblem(guild, role);
                if (problem is not null)
                    throw new ArgumentException(problem);

                if (selected.Contains(roleId))
                {
                    await member.RemoveRoleAsync(roleId);
                    selected.Remove(roleId);
                    feedback = $"➖ Rolle {role!.Name} entfernt.";
                }
                else
                {
                    await member.AddRoleAsync(roleId);
                    selected.Add(roleId);
                    feedback = $"✅ Rolle {role!.Name} erhalten.";
                }
                MappingChanged?.Invoke(guild.Id, channel.Id, sourceMessageId);
            }
            return (feedback, ButtonRoleComponents.Private(guild, bindings, selected));
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static string? RoleProblem(SocketGuild guild, SocketRole? role)
    {
        if (role is null || role.Id == guild.Id || role.IsManaged)
            return "Diese Rolle ist nicht verfügbar oder wird von Discord verwaltet.";
        var bot = guild.CurrentUser;
        if (!bot.GuildPermissions.ManageRoles)
            return "Dem Bot fehlt die Berechtigung 'Rollen verwalten'.";
        if (role.Position >= bot.Hierarchy)
            return "Die Bot-Rolle muss in den Servereinstellungen über der Zielrolle stehen.";

        var p = role.Permissions;
        if (p.Administrator || p.ManageRoles || p.ManageGuild || p.ManageChannels ||
            p.ManageWebhooks || p.KickMembers || p.BanMembers || p.ManageMessages ||
            p.ModerateMembers || p.ManageNicknames || p.ViewAuditLog ||
            p.MentionEveryone || p.MuteMembers || p.DeafenMembers || p.MoveMembers)
            return "Rollen mit Verwaltungs- oder Moderationsrechten sind hier nicht erlaubt.";

        return null;
    }
}
