using System.Net;

namespace HrPlatform.Gateway.Security;

public static class SecurityEndpoints
{
    public sealed record BlockRequest(string? Ip, int Minutes, string? Reason);
    public sealed record AutoBlockRequest(bool Enabled);
    private const string AdminItem = "security-admin";

    public static void AddSecurityMonitor(this WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(config.GetSection("Security:Alerts").Get<AlertLimits>() ?? new AlertLimits());
        builder.Services.AddSingleton(s => GeoIp.Load(config["Security:GeoFile"], s.GetRequiredService<ILogger<GeoIp>>()));
        builder.Services.AddSingleton(s => new BlockList(config["Security:BlockFile"], TimeProvider.System, s.GetRequiredService<ILogger<BlockList>>()));
        builder.Services.AddSingleton<TrafficMonitor>();
        builder.Services.AddSingleton<AdminAccess>();
        builder.Services.AddSingleton<AttackWatcher>();
        builder.Services.AddHostedService(s => s.GetRequiredService<AttackWatcher>());
        builder.Services.AddSingleton<PhoneMessages>();
        builder.Services.AddHostedService(s => s.GetRequiredService<PhoneMessages>());
        builder.Services.AddHostedService<ServiceWatcher>();
        builder.Services.AddHttpClient(PhoneMessages.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10)).RemoveAllLoggers();
        builder.Services.AddHttpClient(AdminAccess.HttpClientName, client =>
        {
            client.BaseAddress = new Uri(config["ReverseProxy:Clusters:hr-api:Destinations:d1:Address"]!);
            client.Timeout = TimeSpan.FromSeconds(5);
        });
    }

    /// <summary>The page itself and its successful data calls are not counted; refused calls are.</summary>
    public static bool IsCounted(HttpContext http) =>
        !http.Request.Path.StartsWithSegments("/security") && !http.Request.Path.StartsWithSegments("/gateway") &&
        !(http.Request.Path.StartsWithSegments("/api/security") && http.Response.StatusCode < 400);

    public static void MapSecurityMonitor(this WebApplication app)
    {
        foreach (var (route, file, type) in new[]
        {
            ("/security", "index.html", "text/html; charset=utf-8"),
            ("/security/page.js", "page.js", "text/javascript; charset=utf-8"),
            ("/security/page.css", "page.css", "text/css; charset=utf-8"),
        })
        {
            app.MapGet(route, (HttpContext http, IWebHostEnvironment environment) =>
            {
                http.Response.Headers.ContentSecurityPolicy =
                    "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
                http.Response.Headers.CacheControl = "no-cache";
                return Results.File(Path.Combine(environment.WebRootPath, "security", file), type);
            });
        }

        var api = app.MapGroup("/api/security").AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            var (email, status) = await context.HttpContext.RequestServices.GetRequiredService<AdminAccess>().Check(context.HttpContext);
            if (email is null)
            {
                return Results.Json(new
                {
                    message = status switch
                    {
                        401 => "Please sign in.",
                        403 => "Only HR Admin can use this page.",
                        _ => "The HR API does not answer, so the sign-in cannot be checked.",
                    },
                }, statusCode: status);
            }
            context.HttpContext.Items[AdminItem] = email;
            return await next(context);
        });

        api.MapGet("/overview", (HttpContext http, TrafficMonitor traffic, AttackWatcher watcher, BlockList blocks, PhoneMessages phone, GeoIp geo, int? minutes, string? country, string? ip) =>
        {
            watcher.Check();
            var now = DateTime.UtcNow;
            return Results.Ok(new
            {
                yourIp = GeoIp.Normalize(http.Connection.RemoteIpAddress),
                countriesAvailable = geo.Loaded,
                autoBlock = blocks.AutoBlock,
                phoneMessages = phone.Enabled,
                autoBlockMinutes = AttackWatcher.AutoBlockMinutes,
                alerts = watcher.History().Select(a => new
                {
                    a.Kind, a.Severity, a.Ip, a.Country, a.Message, a.FirstSeen, a.LastSeen,
                    active = now - a.LastSeen < TimeSpan.FromSeconds(30), blocked = a.Ip is not null && blocks.IsBlocked(a.Ip),
                }),
                blocks = blocks.Active().Select(b => new { b.Ip, country = geo.Country(b.Ip), b.Reason, b.By, b.CreatedAt, b.Until }),
                traffic = traffic.Overview(minutes ?? 60, Text(country), Text(ip)),
            });
        });

        api.MapPost("/blocks", (HttpContext http, BlockRequest request, BlockList blocks) =>
        {
            if (!IPAddress.TryParse(request.Ip?.Trim(), out var address)) return Problem("This is not a valid IP address.");
            var ip = GeoIp.Normalize(address);
            if (ip == GeoIp.Normalize(http.Connection.RemoteIpAddress)) return Problem("This is your own address. Blocking it would lock you out.");
            if (GeoIp.IsPrivate(address)) return Problem("This is an internal address of the server network. It cannot be blocked.");
            if (request.Minutes is < 0 or > 525600) return Problem("The time must be between 0 (no end) and 525600 minutes.");
            var reason = string.Concat((Text(request.Reason) ?? "Blocked by an admin").Where(c => !char.IsControl(c)).Take(200));
            return Results.Ok(blocks.Add(ip, request.Minutes, reason, (string)http.Items[AdminItem]!));
        });

        api.MapDelete("/blocks/{ip}", (HttpContext http, string ip, BlockList blocks) =>
            IPAddress.TryParse(ip, out var address) && blocks.Remove(GeoIp.Normalize(address), (string)http.Items[AdminItem]!)
                ? Results.NoContent() : Results.NotFound(new { message = "This address is not blocked." }));

        api.MapPost("/test-message", async (HttpContext http, PhoneMessages phone) =>
            !phone.Enabled ? Problem("Phone messages are not set up yet. See docs/API-SECURITY.md.")
            : await phone.Send("👋 Test message from your HR Platform monitor. Phone messages work.", http.RequestAborted) ? Results.NoContent()
            : Results.Json(new { message = "Telegram did not accept the message. Check the bot token and chat id." }, statusCode: 502));

        api.MapPut("/auto-block", (HttpContext http, AutoBlockRequest request, BlockList blocks) =>
        {
            blocks.SetAutoBlock(request.Enabled, (string)http.Items[AdminItem]!);
            return Results.NoContent();
        });
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static IResult Problem(string message) => Results.BadRequest(new { message });
}
