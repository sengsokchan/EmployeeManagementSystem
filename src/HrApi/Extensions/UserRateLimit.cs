using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.RateLimiting;
using HrManagementSystem.Application;

namespace HrManagementSystem.Api;

/// <summary>
/// Limits how many requests one signed-in user may send per minute, from all devices together. It counts by user id,
/// so changing the IP address does not help. Anonymous calls and partner systems are not limited here (the gateway
/// limits sign-in per IP address). Setting: RateLimits:UserPerMinute, 0 = off.
/// </summary>
public static class UserRateLimit
{
    public const int DefaultPerMinute = 300;
    private const int SegmentSeconds = 10;
    private static readonly TimeSpan ReportEvery = TimeSpan.FromMinutes(10);

    public static IServiceCollection AddUserRateLimit(this IServiceCollection services, IConfiguration configuration)
    {
        var perMinute = configuration.GetValue("RateLimits:UserPerMinute", DefaultPerMinute);
        var lastReports = new ConcurrentDictionary<int, DateTime>();
        return services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = CreateLimiter(perMinute);
            options.OnRejected = async (context, token) =>
            {
                Report(context.HttpContext, perMinute, lastReports);
                context.HttpContext.Response.Headers.RetryAfter = SegmentSeconds.ToString(CultureInfo.InvariantCulture);
                await context.HttpContext.Response.WriteAsJsonAsync(
                    new { message = "Too many requests. Please wait a moment and try again." }, token);
            };
        });
    }

    internal static PartitionedRateLimiter<HttpContext> CreateLimiter(int perMinute) =>
        PartitionedRateLimiter.Create<HttpContext, int>(context =>
        {
            // Signing out must always work.
            if (perMinute <= 0 || context.Request.Path.StartsWithSegments("/api/auth/logout") || context.CurrentUser() is not { } user)
            {
                return RateLimitPartition.GetNoLimiter(0);
            }

            return RateLimitPartition.GetSlidingWindowLimiter(user.UserId, _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = perMinute,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 60 / SegmentSeconds,
                QueueLimit = 0,
            });
        });

    // Says who it is, in the log and in the audit list that HR sees. At most once per user every 10 minutes,
    // so that a flood of requests does not become a flood of log lines and database writes.
    private static void Report(HttpContext context, int perMinute, ConcurrentDictionary<int, DateTime> lastReports)
    {
        if (context.CurrentUser() is not { } user) return;
        var now = DateTime.UtcNow;
        if (lastReports.TryGetValue(user.UserId, out var last))
        {
            if (now - last < ReportEvery || !lastReports.TryUpdate(user.UserId, now, last)) return;
        }
        else if (!lastReports.TryAdd(user.UserId, now))
        {
            return;
        }

        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("HrManagementSystem.Api.UserRateLimit");
        logger.LogWarning("User {UserId} sent more than {Limit} requests in a minute from {Ip}; last path {Path}",
            user.UserId, perMinute, ip, context.Request.Path);
        try
        {
            context.RequestServices.GetRequiredService<IHrRepository>()
                .AddAudit(user.UserId, "Too many requests", "User", user.UserId.ToString(CultureInfo.InvariantCulture), $"More than {perMinute} in a minute, from {ip}");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Could not store the audit entry");
        }
    }
}
