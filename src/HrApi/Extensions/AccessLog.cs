using System.Diagnostics;
using HrManagementSystem.Infrastructure.Security;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Logging.Console;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;

namespace HrManagementSystem.Api;

/// <summary>
/// One record per request: who, from which IP address and device, what they called, and the answer. It is sent to Loki
/// (OpenTelemetry) and shown in Grafana on "Who uses the API". Sending happens in the background, so a stopped Loki
/// never slows down or fails a request. Bodies, query strings and tokens are never recorded.
/// Setting: AccessLog:Endpoint, empty = off.
/// </summary>
public static class AccessLog
{
    public const string Category = "HrManagementSystem.Access";
    public const string NotSignedIn = "not signed in";
    private const string WhoKey = "access-log-who";

    public static void AddAccessLog(this WebApplicationBuilder builder)
    {
        if (!Uri.TryCreate(builder.Configuration["AccessLog:Endpoint"], UriKind.Absolute, out var endpoint)) return;

        builder.Logging.AddOpenTelemetry(options =>
        {
            options.SetResourceBuilder(ResourceBuilder.CreateEmpty().AddService("hr-api", autoGenerateServiceInstanceId: false));
            options.AddOtlpExporter(exporter =>
            {
                exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
                exporter.Endpoint = endpoint;
                exporter.TimeoutMilliseconds = 5000;
            });
        });

        // Loki gets the request records only; the console keeps everything else.
        builder.Logging.AddFilter<OpenTelemetryLoggerProvider>(null, LogLevel.None);
        builder.Logging.AddFilter<OpenTelemetryLoggerProvider>(Category, LogLevel.Information);
        builder.Logging.AddFilter<ConsoleLoggerProvider>(Category, LogLevel.None);
    }

    /// <summary>Must come before the exception handler, so that a 500 is recorded with its final status.</summary>
    public static void UseAccessLog(this IApplicationBuilder app)
    {
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger(Category);
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value ?? "/";
            if (path == "/metrics" || path.Contains("/health", StringComparison.OrdinalIgnoreCase))
            {
                await next(context);
                return;
            }

            var started = Stopwatch.GetTimestamp();
            await next(context);
            logger.LogInformation("{who} | {ip} | {method} {address} -> {status} in {ms} ms | {device}",
                Who(context),
                context.Connection.RemoteIpAddress?.MapToIPv4IfPossible() ?? "unknown",
                Clean(context.Request.Method, 10),
                Address(context, path),
                context.Response.StatusCode,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                Clean(UserAgentDescriber.Describe(Clean(context.Request.Headers.UserAgent.ToString(), 400)), 80));
        });
    }

    /// <summary>Names the person when the request itself carries no valid token (sign-in, or a token that no longer works).</summary>
    public static void SetWho(HttpContext context, string? email, string? note = null)
    {
        // People sometimes type a password in the email field, so only something that looks like an address is kept.
        if (email is null || !email.Contains('@')) return;
        context.Items[WhoKey] = Clean(email.Trim().ToLowerInvariant(), 80) + (note is null ? "" : $" ({note})");
    }

    internal static string Who(HttpContext context)
    {
        if (context.CurrentUser() is { } user) return user.Email;
        if (context.User.Identity?.IsAuthenticated == true && ClaimsUser.IsClient(context.User))
        {
            return "partner: " + context.User.FindFirst(JwtTokenService.ClientIdClaim)?.Value;
        }

        return context.Items[WhoKey] as string ?? NotSignedIn;
    }

    // The route ("/api/employees/{id:int}") groups the same call for different records. An address that does not exist
    // is shown as it was sent, because that is what a scanner looks like.
    private static string Address(HttpContext context, string path)
    {
        var endpoint = context.Features.Get<IExceptionHandlerPathFeature>()?.Endpoint ?? context.GetEndpoint();
        return endpoint is RouteEndpoint { RoutePattern.RawText: { Length: > 0 } route } ? "/" + route.TrimStart('/') : Clean(path, 120);
    }

    internal static string Clean(string value, int max)
    {
        var text = new string(value.Where(c => !char.IsControl(c)).Take(max).ToArray());
        return text.Length > 0 && char.IsHighSurrogate(text[^1]) ? text[..^1] : text;
    }

    private static string MapToIPv4IfPossible(this System.Net.IPAddress address) =>
        (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
}
