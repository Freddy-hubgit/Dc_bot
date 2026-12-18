using Discord;
using Discord.WebSocket;

namespace DcBot;

internal sealed class ButtonRoleInteractions
{
    private readonly DiscordSocketClient _client;
    private readonly ReactionRoleService _service;

    public ButtonRoleInteractions(DiscordSocketClient client, ReactionRoleService service)
    {
        _client = client;
        _service = service;
    }

    public Task OnButtonAsync(SocketMessageComponent component)
    {
        if (ButtonRoleComponents.TryParseId(component.Data.CustomId, out string action, out ulong source, out ulong role))
            _ = Task.Run(() => HandleAsync(component, action, source, role));
        return Task.CompletedTask;
    }

    private async Task HandleAsync(SocketMessageComponent component, string action, ulong source, ulong role)
    {
        bool personal = action == "private";
        try
        {
            if (component.Channel is not SocketTextChannel channel ||
                component.User is not IGuildUser user ||
                component.Message.Author.Id != _client.CurrentUser.Id ||
                (!personal && component.Message.Id != source) ||
                (personal && (component.Message.Flags & MessageFlags.Ephemeral) != MessageFlags.Ephemeral))
            {
                await component.RespondAsync("Diese Rollenaktion ist hier nicht verfügbar.", ephemeral: true);
                return;
            }

            // Public clicks must NEVER update the public message with user-specific state.
            if (personal)
                await component.DeferAsync();
            else
                await component.DeferLoadingAsync(ephemeral: true);

            string text;
            MessageComponent? panel = null;
            try
            {
                var result = await _service.OpenButtonPanelAsync(channel, source, user.Id,
                    action == "open" ? null : role);
                panel = result.Panel;
                text = (result.Feedback is null ? "" : result.Feedback + "\n\n") +
                    "**Meine Rollen**\nGrün mit ✓ = ausgewählt. Klicke, um eine Rolle an- oder abzuwählen.";
            }
            catch (ArgumentException error)
            {
                text = error.Message;
            }
            catch (global::Discord.Net.HttpException error)
            {
                text = $"Discord hat die Rollenaktion abgelehnt (HTTP {(int)error.HttpCode}). Öffne die Übersicht erneut.";
            }
            catch (Exception error)
            {
                Console.WriteLine($"Button-Rollenaktion fehlgeschlagen: {error.GetType().Name}.");
                text = "Die Aktion konnte nicht vollständig bestätigt werden. Öffne die Übersicht erneut.";
            }

            await component.ModifyOriginalResponseAsync(message =>
            {
                message.Content = text;
                message.AllowedMentions = AllowedMentions.None;
                if (panel is not null)
                    message.Components = panel;
            });
        }
        catch (Exception error)
        {
            Console.WriteLine($"Button-Interaktion konnte nicht beantwortet werden: {error.GetType().Name}.");
        }
    }
}
