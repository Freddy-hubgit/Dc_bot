using Discord;
using Discord.WebSocket;
using DcBot;

string? token = Environment.GetEnvironmentVariable("DISCORD_TOKEN");
if (string.IsNullOrWhiteSpace(token))
{
    Console.Error.WriteLine("DISCORD_TOKEN fehlt. Hinterlege ihn in den Hosting-Einstellungen.");
    return 1;
}

try
{
    var dataDirectory = Environment.GetEnvironmentVariable("BOT_DATA_DIR");
    var store = new ReactionRoleStore(
        string.IsNullOrWhiteSpace(dataDirectory) ? "data" : dataDirectory);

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
        string safeMessage = message.Message ?? message.Exception?.GetType().Name ?? "";
        Console.WriteLine($"[{message.Severity}] {message.Source}: {safeMessage.Replace(token, "[redacted]")}");
        return Task.CompletedTask;
    };

    var service = new ReactionRoleService(client, store);
    var commands = new DiscordCommands(client, service);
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
    Console.WriteLine($"Reaction Roles geladen: {store.Count}");
    Console.WriteLine($"Datenverzeichnis: {store.DirectoryPath}");

    await client.LoginAsync(TokenType.Bot, token);
    await client.StartAsync();

    try
    {
        await Task.Delay(Timeout.Infinite, shutdown.Token);
    }
    catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }

    await client.StopAsync();
    await worker;
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"Start fehlgeschlagen: {error.GetType().Name}. Prüfe Token, Gateway-Intents, Datenordner und Hosting-Log.");
    return 1;
}
