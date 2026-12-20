using Discord;
using Discord.WebSocket;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.WebUtilities;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DcBot;

internal static class DashboardAuth
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private const string AvatarClaim = "discord:avatar_url";
    private const string StateCookie = "__Host-dc-state";
    private static CookieOptions StateOptions() => new()
    {
        HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/",
        MaxAge = TimeSpan.FromMinutes(5), IsEssential = true
    };

    // URLs are constructed locally; only Discord's public image CDN is trusted.
    // The avatar hash is not an OAuth token and no additional scope is needed.
    internal static string AvatarUrl(JsonElement user, ulong id)
    {
        const string cdn = "https://cdn.discordapp.com";
        string? avatar = user.TryGetProperty("avatar", out var hash) && hash.ValueKind == JsonValueKind.String
            ? hash.GetString() : null;
        if (avatar is not null && Regex.IsMatch(avatar, @"\A(?:a_)?[0-9a-f]{32}\z"))
            return $"{cdn}/avatars/{id}/{avatar}.webp?size=128";

        string? discriminator = user.TryGetProperty("discriminator", out var disc) && disc.ValueKind == JsonValueKind.String
            ? disc.GetString() : null;
        ulong index = uint.TryParse(discriminator, out uint legacy) && legacy != 0
            ? legacy % 5u : (id >> 22) % 6;
        return $"{cdn}/embed/avatars/{index}.png";
    }

    public static void Map(WebApplication app, DashboardOptions config, DiscordSocketClient client)
    {
        app.MapGet("/api/session", (HttpContext http, IAntiforgery antiforgery) =>
        {
            bool authenticated = config.Enabled && http.User.Identity?.IsAuthenticated == true;
            return Results.Ok(new
            {
                configured = config.Enabled,
                authenticated,
                online = client.ConnectionState == ConnectionState.Connected,
                user = authenticated ? new
                {
                    name = http.User.Identity?.Name,
                    avatarUrl = http.User.FindFirstValue(AvatarClaim)
                } : null,
                csrf = authenticated ? antiforgery.GetAndStoreTokens(http).RequestToken : null
            });
        });

        app.MapGet("/auth/login", (HttpContext http) =>
        {
            if (!config.Enabled)
                return Results.Json(new { error = "Discord-Anmeldung noch nicht eingerichtet." }, statusCode: 503);
            string state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            http.Response.Cookies.Append(StateCookie, state, StateOptions());
            return Results.Redirect(QueryHelpers.AddQueryString("https://discord.com/oauth2/authorize",
                new Dictionary<string, string?>
                {
                    ["client_id"] = config.ClientId, ["response_type"] = "code",
                    ["redirect_uri"] = config.Callback, ["scope"] = "identify", ["state"] = state
                }));
        });

        app.MapGet("/auth/callback", async (HttpContext http) =>
        {
            string code = http.Request.Query["code"].ToString();
            string state = http.Request.Query["state"].ToString();
            http.Request.Cookies.TryGetValue(StateCookie, out var expected);
            http.Response.Cookies.Delete(StateCookie, StateOptions());
            if (!config.Enabled || code.Length == 0 || code.Length > 2048 ||
                expected is null || state.Length != 64 || expected.Length != 64 ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(expected)))
                return Results.Redirect("/?auth=failed");

            try
            {
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = config.ClientId!, ["client_secret"] = config.ClientSecret!,
                    ["grant_type"] = "authorization_code", ["code"] = code,
                    ["redirect_uri"] = config.Callback
                });
                using var tokenResponse = await Http.PostAsync("https://discord.com/api/v10/oauth2/token", form);
                if (!tokenResponse.IsSuccessStatusCode)
                    return Results.Redirect("/?auth=failed");

                using var tokenJson = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync());
                string? accessToken = tokenJson.RootElement.GetProperty("access_token").GetString();
                if (string.IsNullOrWhiteSpace(accessToken))
                    return Results.Redirect("/?auth=failed");

                using var request = new HttpRequestMessage(HttpMethod.Get, "https://discord.com/api/v10/users/@me");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var userResponse = await Http.SendAsync(request);
                if (!userResponse.IsSuccessStatusCode)
                    return Results.Redirect("/?auth=failed");

                using var user = JsonDocument.Parse(await userResponse.Content.ReadAsStringAsync());
                string? id = user.RootElement.GetProperty("id").GetString();
                if (!ulong.TryParse(id, out ulong userId) || userId == 0)
                    return Results.Redirect("/?auth=failed");
                string? name = user.RootElement.TryGetProperty("global_name", out var global)
                    ? global.GetString() : null;
                name ??= user.RootElement.GetProperty("username").GetString() ?? "Discord-Nutzer";
                // OAuth access tokens are discarded, never stored in cookies or the database.
                var identity = new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, id!),
                    new Claim(ClaimTypes.Name, name),
                    new Claim(AvatarClaim, AvatarUrl(user.RootElement, userId))
                }, CookieAuthenticationDefaults.AuthenticationScheme);
                await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                    new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = false });
                return Results.Redirect("/");
            }
            catch (Exception error)
            {
                Console.WriteLine($"Dashboard-Anmeldung fehlgeschlagen: {error.GetType().Name}.");
                return Results.Redirect("/?auth=failed");
            }
        });

        app.MapPost("/api/logout", async (HttpContext http) =>
        {
            if (!await Dashboard.IsValidMutationAsync(http, config))
                return Results.StatusCode(403);
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Ok(new { success = true });
        }).RequireAuthorization();
    }
}
