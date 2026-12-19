using Discord;
using Discord.WebSocket;
using System.Collections.Concurrent;

namespace DcBot;

// Counts actual guild memberships, not the reactions attached to a message.
// The worker coalesces events so the Gateway thread never waits for REST calls.
internal sealed class RoleCounterService
{
    private const string CounterTitle = "Tatsächliche Rolleninhaber";
    private const string CounterFooter = "Automatisch aktualisiert · zählt Rollen, nicht Reaktionen";
    private readonly DiscordSocketClient _client;
    private readonly IReactionRoleStore _store;
    private readonly ConcurrentDictionary<ulong, byte> _dirtyGuilds = new();
    private readonly ConcurrentDictionary<ulong, byte> _forcedGuilds = new();
    private readonly ConcurrentDictionary<ulong, byte> _memberListRequests = new();
    private readonly ConcurrentDictionary<MessageKey, byte> _changedMessages = new();
    // Only the single background worker accesses _lastRendered.
    private readonly Dictionary<MessageKey, string> _lastRendered = new();
    private readonly record struct MessageKey(ulong GuildId, ulong ChannelId, ulong MessageId);

    public RoleCounterService(DiscordSocketClient client, IReactionRoleStore store)
    {
        _client = client;
        _store = store;
    }

    public void ScheduleGuild(ulong guildId, bool force = false)
    {
        if (_store.ForGuild(guildId).Count == 0 &&
            !_changedMessages.Keys.Any(key => key.GuildId == guildId))
            return;

        if (force)
            _forcedGuilds[guildId] = 0;
        _dirtyGuilds[guildId] = 0;
    }

    // The dashboard may need accurate user/bot statistics before any roles are configured.
    // The same worker coalesces these requests with normal counter refreshes.
    public void RequestMemberList(ulong guildId)
    {
        _memberListRequests[guildId] = 0;
        _dirtyGuilds[guildId] = 0;
    }

    public void ScheduleMessage(ulong guildId, ulong channelId, ulong messageId)
    {
        // Also remember a message after its last mapping has been removed.
        _changedMessages[new MessageKey(guildId, channelId, messageId)] = 0;
        ScheduleGuild(guildId);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        int ticks = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (++ticks % 20 == 0)
                {
                    // Reconcile from the cached roles and retry failed edits once a minute.
                    // Identical counts are not sent to Discord again.
                    foreach (var guild in _client.Guilds)
                        ScheduleGuild(guild.Id);
                }

                foreach (var guildId in _dirtyGuilds.Keys)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!_dirtyGuilds.TryRemove(guildId, out _))
                        continue;
                    bool force = _forcedGuilds.TryRemove(guildId, out _);
                    try
                    {
                        await RefreshGuildAsync(guildId, force, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        Console.WriteLine($"Rollenzähler: Server {guildId}, {error.GetType().Name}.");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task RefreshGuildAsync(ulong guildId, bool force, CancellationToken cancellationToken)
    {
        if (_client.ConnectionState != ConnectionState.Connected)
            return;
        var guild = _client.GetGuild(guildId);
        if (guild is null)
            return;

        // Drain only the markers present now; updates arriving during refresh stay queued.
        var touched = _changedMessages.Keys.Where(key => key.GuildId == guildId)
            .Where(key => _changedMessages.TryRemove(key, out _)).ToArray();
        var bindings = _store.ForGuild(guildId);
        var groups = bindings.GroupBy(b => new MessageKey(b.GuildId, b.ChannelId, b.MessageId))
            .ToDictionary(g => g.Key, g => g.ToArray());
        foreach (var key in touched)
            groups.TryAdd(key, Array.Empty<ReactionRoleBinding>());

        // Obtain the full cache for configured role messages or dashboard statistics.
        // Do not display a partial number as an exact count.
        bool requested = _memberListRequests.TryRemove(guildId, out _);
        if ((bindings.Count > 0 || requested) && !guild.HasAllMembers)
        {
            try
            {
                await guild.DownloadUsersAsync().WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                Console.WriteLine($"Rollenzähler: Mitgliederliste für Server {guildId} noch nicht vollständig ({error.GetType().Name}).");
            }
        }

        bool complete = guild.HasAllMembers;
        var counts = bindings.Select(b => b.RoleId).Distinct().ToDictionary(id => id, _ => 0);
        if (complete)
        {
            // Each member is counted once for each configured role they currently hold,
            // regardless of how the role was assigned (including Onboarding).
            foreach (var member in guild.Users)
            {
                foreach (var role in member.Roles)
                {
                    if (counts.TryGetValue(role.Id, out int current))
                        counts[role.Id] = current + 1;
                }
            }
        }

        foreach (var (key, messageBindings) in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool buttonMode = messageBindings.Length > 0 && messageBindings.All(ButtonRoleComponents.IsButton);
            string? description = messageBindings.Length == 0 || buttonMode ? null
                : complete ? Render(guild, messageBindings, counts)
                : "Mitgliederliste wird geladen. Die Zahlen erscheinen, sobald die Liste vollständig ist.";

            try
            {
                if (buttonMode)
                {
                    string signature = ButtonRoleComponents.Signature(guild, messageBindings, counts, complete);
                    if (!force && _lastRendered.TryGetValue(key, out string? old) && old == signature)
                        continue;
                    var buttons = ButtonRoleComponents.Public(guild, messageBindings, counts, complete);
                    await UpdateMessageAsync(key, null, force, buttons, signature);
                }
                else
                {
                    await UpdateMessageAsync(key, description, force);
                }
            }
            catch (global::Discord.Net.HttpException error)
            {
                Console.WriteLine($"Rollenzähler: Nachricht {key.MessageId}, HTTP {(int)error.HttpCode}. Prüfe Embed- und Kanalrechte.");
                // A missing message/channel cannot be repaired automatically.
                if (messageBindings.Length == 0 && (int)error.HttpCode != 404)
                    _changedMessages.TryAdd(key, 0);
            }
            catch (Exception error)
            {
                Console.WriteLine($"Rollenzähler: Nachricht {key.MessageId}, {error.GetType().Name}.");
                if (messageBindings.Length == 0)
                    _changedMessages.TryAdd(key, 0);
            }
        }
    }

    private static string Render(
        SocketGuild guild, ReactionRoleBinding[] bindings, IReadOnlyDictionary<ulong, int> counts)
    {
        var lines = new List<string>();
        int length = 0;
        foreach (var b in bindings)
        {
            string row = guild.GetRole(b.RoleId) is null
                ? $"{b.EmojiDisplay} · Gelöschte Rolle (`{b.RoleId}`)"
                : $"{b.EmojiDisplay} <@&{b.RoleId}> — **{counts[b.RoleId]}**";
            // Discord allows at most 4096 characters in an embed description.
            if (length + row.Length + 1 > 4000)
            {
                lines.Add("Weitere Zuordnungen: /rr-list");
                break;
            }
            lines.Add(row);
            length += row.Length + 1;
        }
        return string.Join("\n", lines);
    }

    private async Task UpdateMessageAsync(MessageKey key, string? description, bool force,
        MessageComponent? buttons = null, string? buttonSignature = null)
    {
        if (!force && description is not null &&
            _lastRendered.TryGetValue(key, out string? previous) && previous == description)
            return;

        if (_client.GetChannel(key.ChannelId) is not SocketTextChannel channel ||
            channel.Guild.Id != key.GuildId)
        {
            _lastRendered.Remove(key);
            return;
        }

        if (await channel.GetMessageAsync(key.MessageId) is not IUserMessage message ||
            message.Author.Id != _client.CurrentUser.Id)
        {
            _lastRendered.Remove(key);
            return;
        }

        var current = message.Embeds.FirstOrDefault(e => e.Footer?.Text == CounterFooter);
        bool hasRoleButtons = ButtonRoleComponents.HasOnlyPublicButtons(message);
        if (buttons is not null && message.Components.Count > 0 && !hasRoleButtons)
        {
            Console.WriteLine($"Button Roles: Nachricht {key.MessageId} hat fremde Bedienelemente.");
            return;
        }
        bool clearButtons = buttons is null && hasRoleButtons;
        if (description is null && current is null && buttons is null && !clearButtons)
        {
            _lastRendered.Remove(key);
            return;
        }
        if (description is not null && current is not null && current.Description == description && current.Title == CounterTitle && !clearButtons)
        {
            _lastRendered[key] = description;
            return;
        }

        // Preserve the original message content and any other manually created rich embeds.
        // URL previews are Discord-generated and are not submitted as editable rich embeds.
        var embeds = message.Embeds
            .Where(e => e.Type == EmbedType.Rich && e.Footer?.Text != CounterFooter)
            .Select(e => e.ToEmbedBuilder().Build()).ToList();

        if (description is not null)
        {
            if (embeds.Count >= 10)
            {
                Console.WriteLine($"Rollenzähler: Nachricht {key.MessageId} hat bereits zehn Embeds.");
                return;
            }

            embeds.Add(new EmbedBuilder()
                .WithTitle(CounterTitle)
                .WithDescription(description)
                .WithColor(new Color(88, 101, 242))
                .WithFooter(CounterFooter)
                .Build());
        }

        await message.ModifyAsync(properties =>
        {
            // Button messages use the labels instead of a duplicate count embed.
            // Non-role components are never cleared.
            if (description is not null || current is not null)
                properties.Embeds = embeds.ToArray();
            if (buttons is not null)
                properties.Components = buttons;
            else if (clearButtons)
                properties.Components = new ComponentBuilder().Build();
            properties.AllowedMentions = AllowedMentions.None;
        });

        if (buttonSignature is not null)
            _lastRendered[key] = buttonSignature;
        else if (description is null)
            _lastRendered.Remove(key);
        else
            _lastRendered[key] = description;
        Console.WriteLine($"Rollenzähler aktualisiert: Nachricht {key.MessageId}.");
    }
}
