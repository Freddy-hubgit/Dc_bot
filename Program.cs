using Discord;
using Discord.WebSocket;
using DcBot;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text.RegularExpressions;

// Read-only preview used by CI. It has no Discord login, database connection or working authorization.
if (args.Contains("--dashboard-preview", StringComparer.Ordinal))
{
    using var previewClient = new DiscordSocketClient();
    var previewStore = new ReactionRoleStore(Path.Combine(Path.GetTempPath(), "dc-dashboard-preview"));
    var previewService = new ReactionRoleService(previewClient, previewStore);
    var previewCounters = new RoleCounterService(previewClient, previewStore);
    await using var preview = Dashboard.Create(previewClient, previewService, previewCounters, preview: true);
    await preview.RunAsync();
    return 0;
}

string? token = Environment.GetEnvironmentVariable("DISCORD_TOKEN");
if (string.IsNullOrWhiteSpace(token))
{
    Console.Error.WriteLine("DISCORD_TOKEN fehlt. Hinterlege ihn in den Hosting-Einstellungen.");
    return 1;
}

try
{
    var dataDirectory = Environment.GetEnvironmentVariable("BOT_DATA_DIR");
    var databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
    IReactionRoleStore store;
    if (string.IsNullOrWhiteSpace(databaseUrl))
    {
        store = new ReactionRoleStore(
            string.IsNullOrWhiteSpace(dataDirectory) ? "data" : dataDirectory);
        Console.WriteLine("DATABASE_URL nicht gesetzt; verwende JSON-Speicher.");
    }
    else
    {
        try
        {
            store = await PostgresReactionRoleStore.ConnectAsync(databaseUrl);
            Console.WriteLine("PostgreSQL-Verbindung erfolgreich.");
        }
        catch (Exception error)
        {
            // Keine Verbindungszeichenfolge oder Passwort in Logs ausgeben.
            string detail = error is Npgsql.PostgresException pg
                ? $"SQLSTATE {pg.SqlState}" : error.GetType().Name;
            Console.Error.WriteLine($"PostgreSQL-Verbindung fehlgeschlagen: {detail}. Prüfe DATABASE_URL und Datenbankschema.");
            return 1; // Nicht unbemerkt auf temporäre JSON-Daten zurückfallen.
        }
    }

    using var client = new DiscordSocketClient(new DiscordSocketConfig
    {
        GatewayIntents = GatewayIntents.Guilds |
                         GatewayIntents.GuildMembers |
                         GatewayIntents.GuildMessageReactions,
        LogLevel = LogSeverity.Info
    });

    client.Log += message =>
    {
        // Keine vollständigen HTTP-Anfragen oder Zugangsdaten protokollieren.
        string safeMessage = message.Message ?? "";
        string details = message.Exception is null ? "" : " | " + DescribeError(message.Exception, token);
        Console.WriteLine($"[{message.Severity}] {message.Source}: {Redact(safeMessage, token)}{details}");
        return Task.CompletedTask;
    };

    var service = new ReactionRoleService(client, store);
    var counters = new RoleCounterService(client, store);
    service.MappingChanged += counters.ScheduleMessage;
    var commands = new DiscordCommands(client, service, counters);
    var buttonInteractions = new ButtonRoleInteractions(client, service);
    client.ButtonExecuted += buttonInteractions.OnButtonAsync;
    client.Ready += () =>
    {
        foreach (var guild in client.Guilds)
            counters.ScheduleGuild(guild.Id, force: true);
        return Task.CompletedTask;
    };
    client.GuildAvailable += guild =>
    {
        counters.ScheduleGuild(guild.Id, force: true);
        return Task.CompletedTask;
    };
    client.GuildMembersDownloaded += guild =>
    {
        counters.ScheduleGuild(guild.Id);
        return Task.CompletedTask;
    };
    client.GuildMemberUpdated += (_, member) =>
    {
        counters.ScheduleGuild(member.Guild.Id);
        return Task.CompletedTask;
    };
    client.UserJoined += member =>
    {
        counters.ScheduleGuild(member.Guild.Id);
        return Task.CompletedTask;
    };
    client.UserLeft += (guild, _) =>
    {
        counters.ScheduleGuild(guild.Id);
        return Task.CompletedTask;
    };
    client.RoleDeleted += role =>
    {
        counters.ScheduleGuild(role.Guild.Id);
        return Task.CompletedTask;
    };
    client.Ready += commands.OnReadyAsync;
    client.JoinedGuild += commands.OnJoinedGuildAsync;
    client.SlashCommandExecuted += commands.OnCommandAsync;
    client.ReactionAdded += (message, channel, reaction) =>
        service.Enqueue(message.Id, channel.Id, reaction, true);
    client.ReactionRemoved += (message, channel, reaction) =>
        service.Enqueue(message.Id, channel.Id, reaction, false);

    using var shutdown = new CancellationTokenSource();
    Console.CancelKeyPress += (_, args) =>
    {
        args.Cancel = true;
        shutdown.Cancel();
    };

    Task worker = service.RunAsync(shutdown.Token);
    Task counterWorker = counters.RunAsync(shutdown.Token);
    Console.WriteLine($"Reaction Roles geladen: {store.Count}");
    Console.WriteLine($"Datenspeicher: {store.StorageDescription}");

    await client.LoginAsync(TokenType.Bot, token);
    await client.StartAsync();

    await using var dashboard = Dashboard.Create(client, service, counters);
    using var lifetimeRegistration = dashboard.Lifetime.ApplicationStopping.Register(shutdown.Cancel);
    await dashboard.StartAsync(shutdown.Token);

    try
    {
        await Task.Delay(Timeout.Infinite, shutdown.Token);
    }
    catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }

    await dashboard.StopAsync();
    await client.StopAsync();
    await Task.WhenAll(worker, counterWorker);
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"Start fehlgeschlagen: {DescribeError(error, token)}. Prüfe Token, Gateway-Intents, Datenordner und Hosting-Log.");
    return 1;
}

static string Redact(string value, string secret)
{
    // URLs und insbesondere Zugangsdaten nicht in die Hosting-Logs schreiben.
    string clean = value.Replace(secret, "[redacted]", StringComparison.Ordinal);
    clean = Regex.Replace(clean, @"(?i)\b(?:https?|wss?)://[^\s]+", "[URL]");
    return clean.Replace('\r', ' ').Replace('\n', ' ');
}

static string DescribeError(Exception error, string secret)
{
    var details = new List<string>();
    for (Exception? current = error; current is not null && details.Count < 8; current = current.InnerException)
    {
        string type = current.GetType().Name;
        // Für Netzwerkfehler sind Status und innere Fehlermeldungen entscheidend.
        // Andere Exceptions nur mit ihrem Typ bzw. Status ausgeben, ohne HTTP-Requestdaten.
        string detail = current switch
        {
            global::Discord.Net.WebSocketClosedException closed => $"Discord CloseCode={closed.CloseCode}",
            global::Discord.Net.HttpException discord => $"Discord HTTP={(int)discord.HttpCode}",
            WebSocketException ws => $"WebSocketError={ws.WebSocketErrorCode}: {ws.Message}",
            HttpRequestException http => $"HTTP={(int?)http.StatusCode}, {http.HttpRequestError}: {http.Message}",
            SocketException socket => $"SocketError={socket.SocketErrorCode}: {socket.Message}",
            AuthenticationException tls => $"TLS: {tls.Message}",
            _ => ""
        };
        details.Add(string.IsNullOrEmpty(detail) ? type : $"{type} ({Redact(detail, secret)})");
    }
    return string.Join(" -> ", details);
}
