using System.Diagnostics;
using System.Threading.RateLimiting;

// API gateway (YARP): the single public entry point. Routes /api/notifications to the Notification service and
// everything else to the HR API, rate-limits sign-in and token requests per client IP, adds a correlation id
// that every service logs, and forwards the client IP (X-Forwarded-For) so the HR API records real devices.
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://0.0.0.0:{Environment.GetEnvironmentVariable("PORT") ?? "5080"}");

builder.Services.AddReverseProxy().LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

var authPerMinute = builder.Configuration.GetValue("RateLimits:AuthPerMinute", 10);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = authPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "60";
        await context.HttpContext.Response.WriteAsJsonAsync(
            new { message = "Too many sign-in attempts from this address. Wait a minute and try again." }, token);
    };
});

var app = builder.Build();

app.Use(async (context, next) =>
{
    // Correlation id: accept the caller's (if sane) or create one; returned to the client and passed downstream.
    var incoming = context.Request.Headers["X-Correlation-ID"].ToString();
    var correlationId = incoming.Length is > 0 and <= 64 && incoming.All(c => char.IsLetterOrDigit(c) || c == '-')
        ? incoming
        : Guid.NewGuid().ToString("N");
    context.Request.Headers["X-Correlation-ID"] = correlationId;
    context.Response.Headers["X-Correlation-ID"] = correlationId;

    var watch = Stopwatch.StartNew();
    await next(context);
    app.Logger.LogInformation("{Method} {Path} -> {Status} in {Elapsed} ms (correlation {CorrelationId})",
        context.Request.Method, context.Request.Path, context.Response.StatusCode, watch.ElapsedMilliseconds, correlationId);
});

app.UseRateLimiter();
app.MapGet("/gateway/health", () => Results.Ok(new { status = "ok", service = "gateway" }));
app.MapReverseProxy();

app.Run();
