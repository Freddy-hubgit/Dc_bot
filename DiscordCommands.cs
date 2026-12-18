using Discord;
using Discord.WebSocket;

namespace DcBot;

internal sealed class DiscordCommands
{
    private readonly DiscordSocketClient _client;
    private readonly ReactionRoleService _service;
    private readonly RoleCounterService _counters;

    public DiscordCommands(DiscordSocketClient client, ReactionRoleService service, RoleCounterService counters)
    {
        _client = client;
        _service = service;
        _counters = counters;
    }

    public Task OnReadyAsync()
    {
        Console.WriteLine($"Online als {_client.CurrentUser.Username} auf {_client.Guilds.Count} Server(n).");
        foreach (var guild in _client.Guilds)
            _ = Task.Run(() => RegisterAsync(guild));
        return Task.CompletedTask;
    }

    public Task OnJoinedGuildAsync(SocketGuild guild)
    {
        _ = Task.Run(() => RegisterAsync(guild));
        return Task.CompletedTask;
    }

    private static SlashCommandBuilder AdminCommand(string name, string description) =>
        new SlashCommandBuilder().WithName(name).WithDescription(description)
            .WithDefaultMemberPermissions(GuildPermission.Administrator);

    private static async Task RegisterAsync(SocketGuild guild)
    {
        try
        {
            var commands = new[]
            {
                new SlashCommandBuilder().WithName("ping").WithDescription("Prüft, ob der Bot erreichbar ist."),
                AdminCommand("rr-create", "Erstellt eine neue Nachricht für Reaction Roles.")
                    .AddOption("text", ApplicationCommandOptionType.String, "Text der Nachricht", isRequired: true),
                AdminCommand("rr-add", "Verknüpft ein Emoji mit einer Rolle.")
                    .AddOption("nachrichten-id", ApplicationCommandOptionType.String, "ID der eigenen Bot-Nachricht in diesem Kanal", isRequired: true)
                    .AddOption("emoji", ApplicationCommandOptionType.String, "Unicode-Emoji oder Discord-Emoji", isRequired: true)
                    .AddOption("rolle", ApplicationCommandOptionType.Role, "Rolle, die vergeben werden soll", isRequired: true),
                AdminCommand("rr-remove", "Deaktiviert eine Emoji-Rollen-Zuordnung.")
                    .AddOption("nachrichten-id", ApplicationCommandOptionType.String, "ID der Nachricht in diesem Kanal", isRequired: true)
                    .AddOption("emoji", ApplicationCommandOptionType.String, "Emoji der Zuordnung", isRequired: true),
                AdminCommand("br-create", "Erstellt eine neue Nachricht für Button Roles.")
                    .AddOption("text", ApplicationCommandOptionType.String, "Text der Nachricht", isRequired: true),
                AdminCommand("br-add", "Verknüpft einen Button mit einer Rolle und echtem Zähler.")
                    .AddOption("nachrichten-id", ApplicationCommandOptionType.String, "ID der eigenen Bot-Nachricht in diesem Kanal", isRequired: true)
                    .AddOption("emoji", ApplicationCommandOptionType.String, "Unicode-Emoji oder Discord-Emoji", isRequired: true)
                    .AddOption("rolle", ApplicationCommandOptionType.Role, "Rolle, die vergeben werden soll", isRequired: true),
                AdminCommand("br-remove", "Deaktiviert eine Button-Rollen-Zuordnung.")
                    .AddOption("nachrichten-id", ApplicationCommandOptionType.String, "ID der Nachricht in diesem Kanal", isRequired: true)
                    .AddOption("emoji", ApplicationCommandOptionType.String, "Emoji der Zuordnung", isRequired: true),
                AdminCommand("rr-refresh", "Aktualisiert die automatischen Rollenzähler dieses Servers."),
                AdminCommand("rr-list", "Zeigt die konfigurierten Reaction Roles dieses Servers.")
                    .AddOption("seite", ApplicationCommandOptionType.Integer, "Seite der Liste", minValue: 1)
            };

            // Guild-Befehle erscheinen gewöhnlich schneller als globale Befehle.
            // Vorhandene Befehle gleichen Namens werden aktualisiert.
            foreach (var command in commands)
                await guild.CreateApplicationCommandAsync(command.Build());

            Console.WriteLine($"Slash-Befehle registriert für Server {guild.Id}.");
        }
        catch (Exception error)
        {
            Console.WriteLine($"Befehlsregistrierung fehlgeschlagen: Server {guild.Id}, {error.GetType().Name}.");
        }
    }

    public Task OnCommandAsync(SocketSlashCommand command)
    {
        _ = Task.Run(() => HandleAsync(command));
        return Task.CompletedTask;
    }

    private async Task HandleAsync(SocketSlashCommand command)
    {
        try
        {
            if (command.Data.Name == "ping")
            {
                await command.RespondAsync($"Pong! Gateway-Latenz: {_client.Latency} ms.", ephemeral: true);
                return;
            }

            if (command.Channel is not SocketTextChannel channel ||
                command.User is not IGuildUser user ||
                !user.GuildPermissions.Administrator)
            {
                await command.RespondAsync("Nur Serveradministratoren können Reaction Roles in einem Textkanal verwalten.", ephemeral: true);
                return;
            }

            await command.DeferAsync(ephemeral: true);
            string result;
            try
            {
                result = await ExecuteAsync(command, channel);
            }
            catch (ArgumentException error)
            {
                result = error.Message;
            }
            catch (Discord.Net.HttpException error)
            {
                result = $"Discord hat die Aktion abgelehnt (HTTP {(int)error.HttpCode}). Prüfe Kanalrechte, Rollen-Hierarchie und Emoji.";
            }
            catch (Exception error)
            {
                Console.WriteLine($"Befehl fehlgeschlagen: {command.Data.Name}, {error.GetType().Name}");
                result = "Die Aktion ist fehlgeschlagen. Prüfe die Hosting-Konsole und das Datenverzeichnis.";
            }

            await command.ModifyOriginalResponseAsync(message =>
            {
                message.Content = result;
                message.AllowedMentions = AllowedMentions.None;
            });
        }
        catch (Exception error)
        {
            Console.WriteLine($"Slash-Befehl konnte nicht beantwortet werden: {error.GetType().Name}.");
        }
    }

    private async Task<string> ExecuteAsync(SocketSlashCommand command, SocketTextChannel channel)
    {
        object Option(string name) => command.Data.Options.First(o => o.Name == name).Value;
        ulong MessageId()
        {
            if (!ulong.TryParse(Option("nachrichten-id").ToString(), out ulong id) || id == 0)
                throw new ArgumentException("Gib die numerische Nachrichten-ID ein.");
            return id;
        }

        switch (command.Data.Name)
        {
            case "rr-create":
            case "br-create":
                ulong id = await _service.CreateMessageAsync(channel, (string)Option("text"));
                string addCommand = command.Data.Name == "br-create" ? "/br-add" : "/rr-add";
                return $"Nachricht erstellt: [Öffnen](https://discord.com/channels/{channel.Guild.Id}/{channel.Id}/{id})\n" +
                    $"Nachrichten-ID: `{id}`\nFüge jetzt mit {addCommand} die Emojis und Rollen hinzu.";

            case "rr-add":
            case "br-add":
                bool button = command.Data.Name == "br-add";
                var emoji = ReactionRoleService.ParseEmoji((string)Option("emoji"));
                var role = (IRole)Option("rolle");
                await _service.AddAsync(channel, MessageId(), emoji, role.Id, button);
                return button
                    ? $"{emoji} → <@&{role.Id}> wurde eingerichtet. Der Button und sein Zähler erscheinen in wenigen Sekunden."
                    : $"{emoji} → <@&{role.Id}> wurde eingerichtet. Neue Reaktionen vergeben bzw. entfernen die Rolle.";

            case "rr-remove":
            case "br-remove":
                await _service.RemoveAsync(channel, MessageId(),
                    ReactionRoleService.ParseEmoji((string)Option("emoji")), command.Data.Name == "br-remove");
                return "Zuordnung deaktiviert. Bestehende Rollen und Reaktionen wurden nicht geändert.";

            case "rr-refresh":
                _counters.ScheduleGuild(channel.Guild.Id, force: true);
                return "Rollenzähler-Aktualisierung eingeplant.";

            case "rr-list":
                var roles = _service.List(channel.Guild.Id);
                if (roles.Count == 0)
                    return "Noch keine Reaction oder Button Roles eingerichtet.";

                const int pageSize = 10;
                int pages = (roles.Count + pageSize - 1) / pageSize;
                long requested = (long?)command.Data.Options.FirstOrDefault(o => o.Name == "seite")?.Value ?? 1L;
                if (requested < 1 || requested > pages)
                    return $"Bitte wähle eine Seite von 1 bis {pages}.";

                var rows = roles.Skip(((int)requested - 1) * pageSize).Take(pageSize)
                    .Select(b => $"{(ButtonRoleComponents.IsButton(b) ? "Button" : "Reaktion")} · {b.EmojiDisplay} → <@&{b.RoleId}> · [Nachricht](https://discord.com/channels/{b.GuildId}/{b.ChannelId}/{b.MessageId})");
                return $"**Rollenzuordnungen ({roles.Count}) – Seite {requested}/{pages}**\n" + string.Join("\n", rows);

            default:
                return "Unbekannter Befehl.";
        }
    }
}
