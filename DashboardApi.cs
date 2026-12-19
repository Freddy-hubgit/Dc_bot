using Discord;
using Discord.WebSocket;
using System.Security.Claims;

namespace DcBot;

internal static class DashboardApi
{
    private const string GuildItem = "verified-guild";
    internal sealed record CreateRoleRequest(string? RoleId, string? Emoji);
    internal sealed record CreateMessageRequest(string? ChannelId, string? Text, string? Mode,
        string? RoleId = null, string? Emoji = null, CreateRoleRequest?[]? Roles = null);
    internal sealed record AddRoleRequest(string? RoleId, string? Emoji, string? Mode);
    internal sealed record RemoveRoleRequest(string? RoleId);
    internal sealed record EditMessageRequest(string? Text);

    public static void Map(WebApplication app, DashboardOptions config, DiscordSocketClient client,
        ReactionRoleService service, RoleCounterService counters)
    {
        app.MapGet("/api/guilds", async (HttpContext http) =>
        {
            if (!config.Enabled || !TryUserId(http, out ulong userId))
                return Results.StatusCode(403);
            if (client.ConnectionState != ConnectionState.Connected)
                return Results.Json(new { error = "Der Bot verbindet sich gerade mit Discord." }, statusCode: 503);

            var guilds = new List<object>();
            foreach (var guild in client.Guilds)
            {
                if (await IsAdministratorAsync(client, guild.Id, userId))
                    guilds.Add(new { id = guild.Id.ToString(), name = guild.Name });
            }
            return Results.Ok(guilds);
        }).RequireAuthorization();

        var group = app.MapGroup("/api/guilds/{guildId}").RequireAuthorization();
        // One guard protects every read and write, including by direct API calls.
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var http = invocation.HttpContext;
            if (!config.Enabled || !TryUserId(http, out ulong userId))
                return Results.StatusCode(403);
            if (!ulong.TryParse(http.Request.RouteValues["guildId"]?.ToString(), out ulong guildId))
                return Results.BadRequest(new { error = "Ungültiger Server." });
            if (client.ConnectionState != ConnectionState.Connected)
                return Results.Json(new { error = "Der Bot ist noch nicht mit Discord verbunden." }, statusCode: 503);
            var guild = client.GetGuild(guildId);
            if (guild is null || !await IsAdministratorAsync(client, guildId, userId))
                return Results.StatusCode(403);
            if (!HttpMethods.IsGet(http.Request.Method) && !await Dashboard.IsValidMutationAsync(http, config))
                return Results.StatusCode(403);

            http.Items[GuildItem] = guild;
            try { return await next(invocation); }
            catch (ArgumentException error) { return Results.BadRequest(new { error = error.Message }); }
            catch (global::Discord.Net.HttpException error)
            {
                return Results.Json(new { error = $"Discord hat die Aktion abgelehnt (HTTP {(int)error.HttpCode}). Prüfe Kanalrechte und Rollen-Hierarchie." }, statusCode: 400);
            }
            catch (Exception error)
            {
                Console.WriteLine($"Dashboard-Aktion fehlgeschlagen: {error.GetType().Name}.");
                return Results.Json(new { error = "Die Aktion ist fehlgeschlagen. Prüfe die Bot-Konsole." }, statusCode: 500);
            }
        });

        group.MapGet("", (HttpContext http) =>
        {
            var guild = GetGuild(http);
            var bindings = service.List(guild.Id);
            var counts = bindings.Select(b => b.RoleId).Distinct().ToDictionary(id => id, _ => 0);
            // A complete member snapshot is required for an accurate user/bot split.
            // Request it even on servers without a configured role message.
            int memberTotal = guild.MemberCount;
            var members = guild.Users;
            bool complete = guild.HasAllMembers && members.Count == memberTotal;
            int botCount = 0;
            if (!complete)
                counters.RequestMemberList(guild.Id);
            else
            {
                foreach (var member in members)
                {
                    if (member.IsBot)
                        botCount++;
                    foreach (var role in member.Roles)
                        if (counts.TryGetValue(role.Id, out int n))
                            counts[role.Id] = n + 1;
                }
            }

            var messages = bindings.GroupBy(b => new { b.ChannelId, b.MessageId })
                .Select(g => new
                {
                    id = g.Key.MessageId.ToString(),
                    channelId = g.Key.ChannelId.ToString(),
                    channel = (guild.GetChannel(g.Key.ChannelId) as SocketTextChannel)?.Name ?? "Gelöschter Kanal",
                    mode = ButtonRoleComponents.IsButton(g.First()) ? "buttons" : "reactions",
                    roles = g.Select(b => new
                    {
                        id = b.RoleId.ToString(),
                        name = guild.GetRole(b.RoleId)?.Name ?? "Gelöschte Rolle",
                        emoji = b.EmojiDisplay,
                        count = complete ? (int?)counts[b.RoleId] : null
                    })
                }).ToArray();
            var roles = guild.Roles.Where(r => ReactionRoleService.RoleProblem(guild, r) is null)
                .OrderByDescending(r => r.Position).Select(r => new
                {
                    id = r.Id.ToString(), name = r.Name,
                    assigned = bindings.Any(b => b.RoleId == r.Id)
                }).ToArray();
            // Discord.Net's SocketVoiceChannel inherits SocketTextChannel, including stage channels.
            var channels = guild.TextChannels.Where(c => c is not SocketVoiceChannel && CanWrite(guild, c))
                .OrderBy(c => c.Position).Select(c => new
                {
                    id = c.Id.ToString(), name = c.Name,
                    reactions = guild.CurrentUser.GetPermissions(c).AddReactions,
                    embeds = guild.CurrentUser.GetPermissions(c).EmbedLinks
                }).ToArray();
            return Results.Ok(new
            {
                id = guild.Id.ToString(), name = guild.Name, members = memberTotal,
                userMembers = complete ? (int?)(memberTotal - botCount) : null,
                botMembers = complete ? (int?)botCount : null,
                complete, channels, roles, messages
            });
        });

        group.MapGet("/messages/{channelId}/{messageId}", async (HttpContext http, string channelId, string messageId) =>
        {
            var guild = GetGuild(http);
            var channel = GetChannel(guild, channelId);
            var message = await OwnMessageAsync(client, channel, Id(messageId));
            return Results.Ok(new { text = message.Content });
        });

        group.MapPost("/messages", async (HttpContext http, CreateMessageRequest request) =>
        {
            var guild = GetGuild(http);
            var channel = GetChannel(guild, request.ChannelId);
            if (channel is SocketVoiceChannel)
                throw new ArgumentException("Wähle einen Textkanal, keinen Sprachkanal.");
            bool button = IsButtonMode(request.Mode);
            string text = ValidText(request.Text);
            if (!button && !guild.CurrentUser.GetPermissions(channel).AddReactions)
                throw new ArgumentException("Im ausgewählten Kanal fehlt die Berechtigung Reaktionen hinzufügen.");

            // Keep compatibility with pages opened before this update; new pages send a role array.
            var requested = request.Roles ?? new CreateRoleRequest?[] { new(request.RoleId, request.Emoji) };
            if (requested.Length < 1 || requested.Length > ButtonRoleComponents.MaxRoles)
                throw new ArgumentException("Füge zwischen 1 und 20 Rollen hinzu.");

            // Validate every row before sending anything to Discord.
            var roles = new List<(ulong RoleId, IEmote Emoji)>();
            var roleIds = new HashSet<ulong>();
            var emojiKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in requested)
            {
                if (row is null) throw new ArgumentException("Eine Rollenzuordnung ist unvollständig.");
                ulong roleId = Id(row.RoleId);
                ValidateNewRole(guild, service, roleId);
                var emoji = ReactionRoleService.ParseEmoji(row.Emoji ?? "");
                if (!roleIds.Add(roleId))
                    throw new ArgumentException("Wähle jede Rolle nur einmal aus.");
                if (!emojiKeys.Add(ReactionRoleService.EmojiKey(emoji)))
                    throw new ArgumentException("Verwende ein unterschiedliches Emoji für jede Rolle.");
                roles.Add((roleId, emoji));
            }

            ulong messageId = await service.CreateMessageAsync(channel, text);
            var failures = new List<string>();
            int added = 0;
            foreach (var (roleId, emoji) in roles)
            {
                try
                {
                    await service.AddAsync(channel, messageId, emoji, roleId, button);
                    added++;
                }
                catch (Exception error)
                {
                    // A Discord message already exists. Keep successful mappings and tell the
                    // administrator exactly which ones need to be retried in the message editor.
                    Console.WriteLine($"Dashboard: Nachricht erstellt, Zuordnung fehlgeschlagen ({error.GetType().Name}).");
                    string reason = error is ArgumentException ? error.Message :
                        "Discord oder der Datenspeicher hat die Zuordnung nicht angenommen.";
                    failures.Add($"{guild.GetRole(roleId)?.Name ?? roleId.ToString()}: {reason}");
                }
            }

            string? warning = failures.Count == 0 ? null :
                $"Nachricht erstellt, {added}/{roles.Count} Zuordnungen gespeichert. " +
                "Nicht hinzugefügt: " + string.Join(" · ", failures) +
                " Ergänze die fehlenden Zuordnungen in der Nachrichtenansicht.";
            return Results.Json(new
            {
                id = messageId.ToString(), channelId = channel.Id.ToString(), mode = request.Mode,
                added, warning
            }, statusCode: 201);
        });

        group.MapPost("/messages/{channelId}/{messageId}/roles", async (HttpContext http, string channelId, string messageId, AddRoleRequest request) =>
        {
            var guild = GetGuild(http);
            var channel = GetChannel(guild, channelId);
            bool button = IsButtonMode(request.Mode);
            ulong roleId = Id(request.RoleId);
            ValidateNewRole(guild, service, roleId);
            await service.AddAsync(channel, Id(messageId), ReactionRoleService.ParseEmoji(request.Emoji ?? ""), roleId, button);
            return Results.Ok(new { success = true });
        });

        group.MapPost("/messages/{channelId}/{messageId}/remove", async (HttpContext http, string channelId, string messageId, RemoveRoleRequest request) =>
        {
            var guild = GetGuild(http);
            // Removal is allowed even if a channel was deleted or the bot lost write permission.
            ulong cid = Id(channelId), mid = Id(messageId), rid = Id(request.RoleId);
            var binding = service.List(guild.Id).FirstOrDefault(b =>
                b.ChannelId == cid && b.MessageId == mid && b.RoleId == rid);
            if (binding is null)
                throw new ArgumentException("Diese Zuordnung existiert nicht mehr.");
            await service.RemoveBindingAsync(guild.Id, cid, mid, binding.EmojiKey);
            return Results.Ok(new { success = true });
        });

        group.MapPut("/messages/{channelId}/{messageId}", async (HttpContext http, string channelId, string messageId, EditMessageRequest request) =>
        {
            var channel = GetChannel(GetGuild(http), channelId);
            var message = await OwnMessageAsync(client, channel, Id(messageId));
            await message.ModifyAsync(p =>
            {
                p.Content = ValidText(request.Text);
                p.AllowedMentions = AllowedMentions.None;
            });
            return Results.Ok(new { success = true });
        });

        group.MapPost("/refresh", (HttpContext http) =>
        {
            counters.ScheduleGuild(GetGuild(http).Id, force: true);
            return Results.Ok(new { success = true });
        });
    }

    private static bool TryUserId(HttpContext http, out ulong id) =>
        ulong.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out id) && id != 0;

    // Always check fresh Discord membership and permissions, not data supplied by the UI or an old cookie.
    private static async Task<bool> IsAdministratorAsync(DiscordSocketClient client, ulong guildId, ulong userId)
    {
        try
        {
            IGuildUser? member = await client.Rest.GetGuildUserAsync(guildId, userId);
            if (member is null || member.IsBot) return false;
            IGuild? guild = await client.Rest.GetGuildAsync(guildId);
            return guild is not null && (guild.OwnerId == userId ||
                guild.Roles.Any(r => (member.RoleIds.Contains(r.Id) || r.Id == guildId) && r.Permissions.Administrator));
        }
        catch (global::Discord.Net.HttpException error) when ((int)error.HttpCode is 403 or 404)
        {
            return false;
        }
    }

    private static SocketGuild GetGuild(HttpContext http) => (SocketGuild)http.Items[GuildItem]!;

    private static ulong Id(string? value) =>
        ulong.TryParse(value, out ulong id) && id != 0 ? id : throw new ArgumentException("Ungültige Discord-ID.");

    private static bool IsButtonMode(string? mode) => mode switch
    {
        "buttons" => true,
        "reactions" => false,
        _ => throw new ArgumentException("Wähle einen gültigen Rollenmodus.")
    };

    private static string ValidText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 2000
            ? value : throw new ArgumentException("Der Nachrichtentext muss 1 bis 2000 Zeichen lang sein.");

    private static bool CanWrite(SocketGuild guild, SocketTextChannel channel)
    {
        var p = guild.CurrentUser.GetPermissions(channel);
        return p.ViewChannel && p.ReadMessageHistory && p.SendMessages;
    }

    private static SocketTextChannel GetChannel(SocketGuild guild, string? channelId)
    {
        if (guild.GetChannel(Id(channelId)) is not SocketTextChannel channel || !CanWrite(guild, channel))
            throw new ArgumentException("Der Bot kann in diesem Textkanal nicht lesen oder schreiben.");
        return channel;
    }

    private static void ValidateNewRole(SocketGuild guild, ReactionRoleService service, ulong roleId)
    {
        string? problem = ReactionRoleService.RoleProblem(guild, guild.GetRole(roleId));
        if (problem is not null) throw new ArgumentException(problem);
        if (service.List(guild.Id).Any(b => b.RoleId == roleId))
            throw new ArgumentException("Diese Rolle ist auf diesem Server bereits zugeordnet.");
    }

    private static async Task<IUserMessage> OwnMessageAsync(DiscordSocketClient client, SocketTextChannel channel, ulong messageId)
    {
        if (await channel.GetMessageAsync(messageId) is not IUserMessage msg || msg.Author.Id != client.CurrentUser.Id)
            throw new ArgumentException("Die Nachricht stammt nicht von diesem Bot oder wurde gelöscht.");
        return msg;
    }
}
