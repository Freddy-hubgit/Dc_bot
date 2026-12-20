using Discord;
using Discord.WebSocket;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using System.Text;

namespace DcBot;

internal sealed record DashboardOptions(string? ClientId, string? ClientSecret, string? Origin)
{
    public bool Enabled => ClientId is not null && ClientSecret is not null && Origin is not null;
    public string Callback => Origin + "/auth/callback";

    public static DashboardOptions Read(bool preview)
    {
        if (preview) return new(null, null, null);
        string? id = Environment.GetEnvironmentVariable("DISCORD_CLIENT_ID")?.Trim();
        string? secret = Environment.GetEnvironmentVariable("DISCORD_CLIENT_SECRET")?.Trim();
        string? url = Environment.GetEnvironmentVariable("DASHBOARD_URL")?.Trim();
        // Never derive an OAuth callback from an untrusted request Host or proxy header.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0)
            url = null;
        else
            url = uri.GetLeftPart(UriPartial.Authority);
        return new(ulong.TryParse(id, out _) ? id : null,
            string.IsNullOrWhiteSpace(secret) ? null : secret, url);
    }
}

internal static class Dashboard
{
    public static WebApplication Create(DiscordSocketClient client, ReactionRoleService service,
        RoleCounterService counters, bool preview = false)
    {
        var config = DashboardOptions.Read(preview);
        int port = int.TryParse(Environment.GetEnvironmentVariable("PORT"), out int p) &&
            p is > 0 and <= 65535 ? p : 8080;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(), ContentRootPath = Directory.GetCurrentDirectory()
        });
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 64 * 1024);
        // No OAuth callback query strings, tokens, cookies, or request bodies in logs.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Routing.EndpointMiddleware", LogLevel.Warning);
        // A restart signs users out; no session or OAuth token needs to be stored in Neon.
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.Cookie.Name = "__Host-dc-session";
                o.Cookie.Path = "/";
                o.Cookie.HttpOnly = true;
                o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.ExpireTimeSpan = TimeSpan.FromHours(8);
                o.SlidingExpiration = false;
                o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
                o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
            });
        builder.Services.AddAuthorization();
        builder.Services.AddAntiforgery(o =>
        {
            o.HeaderName = "X-CSRF-TOKEN";
            o.Cookie.Name = "__Host-dc-csrf";
            o.Cookie.Path = "/";
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Strict;
        });

        var app = builder.Build();
        // Content fingerprints isolate browser caches between deployments, even when
        // CSS/JS filenames and the server's modification timestamps stay the same.
        string root = app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot");
        string index = File.ReadAllText(Path.Combine(root, "index.html"))
            .Replace("href=\"/styles.css\"", $"href=\"{VersionedAsset(root, "styles.css")}\"")
            .Replace("src=\"/app.js\"", $"src=\"{VersionedAsset(root, "app.js")}\"");
        byte[] indexBytes = Encoding.UTF8.GetBytes(index);
        app.Use(async (http, next) =>
        {
            // Railway terminates TLS before forwarding HTTP to Kestrel. ASP.NET antiforgery
            // requires Request.IsHttps when its cookies are Secure. Accept only the configured
            // canonical public authority and Railway's HTTPS indication; never use forwarded
            // headers to construct redirects or choose the authorization origin.
            if (config.Enabled && !http.Request.IsHttps)
            {
                string authority = new Uri(config.Origin!).Authority;
                bool knownHost = string.Equals(http.Request.Host.Value, authority, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(http.Request.Headers["X-Forwarded-Host"].ToString(), authority, StringComparison.OrdinalIgnoreCase);
                if (knownHost && string.Equals(http.Request.Headers["X-Forwarded-Proto"].ToString(), "https", StringComparison.OrdinalIgnoreCase))
                    http.Request.Scheme = "https";
                else if (http.Request.Path.StartsWithSegments("/api") || http.Request.Path.StartsWithSegments("/auth"))
                {
                    http.Response.StatusCode = 400;
                    await http.Response.WriteAsJsonAsync(new { error = "Nutze die konfigurierte HTTPS-Dashboard-Adresse." });
                    return;
                }
            }

            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers["X-Frame-Options"] = "DENY";
            http.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data: https://cdn.discordapp.com; " +
                "connect-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            // Dashboard responses are small; do not allow stale HTML or assets across releases.
            http.Response.Headers["Cache-Control"] = "no-store";
            await next();
        });
        app.UseExceptionHandler(errorApp => errorApp.Run(async http =>
        {
            http.Response.StatusCode = 500;
            await http.Response.WriteAsJsonAsync(new { error = "Die Anfrage ist fehlgeschlagen. Prüfe den Bot-Log." });
        }));
        // Serve the same versioned entry point for both public HTML URLs.
        app.Use(async (http, next) =>
        {
            if ((HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method)) &&
                (http.Request.Path == "/" || http.Request.Path == "/index.html"))
            {
                http.Response.ContentType = "text/html; charset=utf-8";
                http.Response.ContentLength = indexBytes.Length;
                if (HttpMethods.IsGet(http.Request.Method))
                    await http.Response.Body.WriteAsync(indexBytes);
                return;
            }
            await next();
        });
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = context => context.Context.Response.Headers["Cache-Control"] = "no-store"
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
        DashboardAuth.Map(app, config, client);
        DashboardApi.Map(app, config, client, service, counters);
        Console.WriteLine(config.Enabled
            ? $"Dashboard aktiv auf Port {port}."
            : $"Dashboard auf Port {port}; Anmeldung noch nicht konfiguriert.");
        return app;
    }

    private static string VersionedAsset(string root, string file)
    {
        string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, file)))).ToLowerInvariant();
        return $"/{file}?v={hash[..16]}";
    }

    public static async Task<bool> IsValidMutationAsync(HttpContext http, DashboardOptions config)
    {
        if (!config.Enabled || !string.Equals(http.Request.Headers.Origin.ToString(), config.Origin, StringComparison.Ordinal))
            return false;
        try
        {
            await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http);
            return true;
        }
        catch (AntiforgeryValidationException) { return false; }
    }
}
