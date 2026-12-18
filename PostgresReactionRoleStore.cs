using System.Globalization;
using Npgsql;

namespace DcBot;

// Die Zuordnungen liegen dauerhaft in Neon. Für Gateway-Events nutzen wir
// einen lokalen Snapshot, damit nicht jede Reaktion eine Datenbankabfrage auslöst.
internal sealed class PostgresReactionRoleStore : IReactionRoleStore
{
    private readonly string _connectionString;
    private volatile ReactionRoleBinding[] _bindings = Array.Empty<ReactionRoleBinding>();

    private PostgresReactionRoleStore(string databaseUrl)
    {
        _connectionString = BuildConnectionString(databaseUrl);
    }

    public string StorageDescription => "PostgreSQL / Neon";
    public int Count => _bindings.Length;

    public static async Task<PostgresReactionRoleStore> ConnectAsync(string databaseUrl)
    {
        var store = new PostgresReactionRoleStore(databaseUrl);
        await store.LoadAsync();
        return store;
    }

    public ReactionRoleBinding? Find(ulong channelId, ulong messageId, string emojiKey) =>
        _bindings.FirstOrDefault(b => b.ChannelId == channelId &&
                                      b.MessageId == messageId && b.EmojiKey == emojiKey);

    public IReadOnlyList<ReactionRoleBinding> ForGuild(ulong guildId) =>
        _bindings.Where(b => b.GuildId == guildId).ToArray();

    private async Task LoadAsync()
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT guild_id, channel_id, message_id, emoji_key, emoji_display, role_id
            FROM public.reaction_roles
            ORDER BY created_at, channel_id, message_id, emoji_key
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<ReactionRoleBinding>();
        while (await reader.ReadAsync())
        {
            rows.Add(new ReactionRoleBinding(
                ulong.Parse(reader.GetString(0), CultureInfo.InvariantCulture),
                ulong.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
                ulong.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                reader.GetString(3),
                reader.GetString(4),
                ulong.Parse(reader.GetString(5), CultureInfo.InvariantCulture)));
        }
        _bindings = rows.ToArray();
    }

    // ReactionRoleService serialisiert alle Änderungen innerhalb einer Bot-Instanz.
    public async Task AddAsync(ReactionRoleBinding binding)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO public.reaction_roles
                (guild_id, channel_id, message_id, emoji_key, emoji_display, role_id)
            VALUES (@guild, @channel, @message, @emoji, @display, @role)
            """, connection);
        AddBindingParameters(command, binding);
        command.Parameters.AddWithValue("display", binding.EmojiDisplay);
        try
        {
            await command.ExecuteNonQueryAsync();
        }
        catch (PostgresException error) when (error.SqlState == "23505")
        {
            throw new ArgumentException("Diese Rolle oder Emoji-Zuordnung ist bereits in der Datenbank vorhanden.");
        }

        // Snapshot nur aktualisieren, nachdem PostgreSQL den Schreibvorgang bestätigt.
        _bindings = _bindings.Append(binding).ToArray();
    }

    public async Task RemoveAsync(ReactionRoleBinding binding)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            DELETE FROM public.reaction_roles
            WHERE guild_id=@guild AND channel_id=@channel AND message_id=@message
              AND emoji_key=@emoji AND role_id=@role
            """, connection);
        AddBindingParameters(command, binding);
        int removed = await command.ExecuteNonQueryAsync();
        if (removed == 0)
        {
            // Der Cache kann nach einer externen Änderung veraltet sein.
            await LoadAsync();
            throw new ArgumentException("Die Zuordnung war nicht mehr in der Datenbank. Die Liste wurde neu geladen.");
        }
        _bindings = _bindings.Where(b => b != binding).ToArray();
    }

    private static void AddBindingParameters(NpgsqlCommand command, ReactionRoleBinding binding)
    {
        command.Parameters.AddWithValue("guild", binding.GuildId.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("channel", binding.ChannelId.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("message", binding.MessageId.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("emoji", binding.EmojiKey);
        command.Parameters.AddWithValue("role", binding.RoleId.ToString(CultureInfo.InvariantCulture));
    }

    private static string BuildConnectionString(string value)
    {
        NpgsqlConnectionStringBuilder builder;
        // Akzeptiert Neons PostgreSQL-URL sowie das .NET/Npgsql-Format.
        if (value.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
                throw new ArgumentException("DATABASE_URL ist ungültig.");

            string[] credentials = uri.UserInfo.Split(':', 2);
            if (credentials.Length != 2 || string.IsNullOrEmpty(uri.Host) || uri.AbsolutePath.Length < 2)
                throw new ArgumentException("DATABASE_URL benötigt Host, Benutzer, Passwort und Datenbank.");
            builder = new NpgsqlConnectionStringBuilder
            {
                Host = uri.Host,
                Port = uri.Port > 0 ? uri.Port : 5432,
                Username = Uri.UnescapeDataString(credentials[0]),
                Password = Uri.UnescapeDataString(credentials[1]),
                Database = Uri.UnescapeDataString(uri.AbsolutePath[1..])
            };
        }
        else
        {
            builder = new NpgsqlConnectionStringBuilder(value);
        }

        // Verschlüsselte Verbindung mit Prüfung von Zertifikat und Hostnamen.
        builder.SslMode = SslMode.VerifyFull;
        // Keine dauerhaft offenen lokalen Pool-Verbindungen bei seltenen Änderungen.
        builder.Pooling = false;
        builder.Timeout = 15;
        builder.CommandTimeout = 10;
        builder.PersistSecurityInfo = false;
        builder.IncludeErrorDetail = false;
        return builder.ConnectionString;
    }
}
