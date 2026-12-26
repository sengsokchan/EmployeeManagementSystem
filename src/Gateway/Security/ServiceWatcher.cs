namespace HrPlatform.Gateway.Security;

/// <summary>Checks the services behind the gateway, reports when one stops or works again, and sends a daily summary.</summary>
public sealed class ServiceWatcher(IConfiguration config, IHttpClientFactory clients, TrafficMonitor traffic, AttackWatcher attacks, BlockList blocks,
    PhoneMessages phone, TimeProvider time, ILogger<ServiceWatcher> logger) : BackgroundService
{
    private const int FailuresBeforeAlarm = 2;                                    // one slow answer is not an outage
    private static readonly TimeSpan PhnomPenh = TimeSpan.FromHours(7);           // no daylight saving time
    private readonly Dictionary<string, int> _failures = [];
    private readonly (string Name, string Url)[] _services =
    [
        ("HR API (with database and messaging)", Address(config, "hr-api") + "health/ready"),
        ("Payroll service", Address(config, "payroll-service") + "health"),
        ("Notification service", Address(config, "notification-service") + "health"),
    ];

    private static string Address(IConfiguration config, string service) =>
        config[$"ReverseProxy:Clusters:{service}:Destinations:d1:Address"]!.TrimEnd('/') + "/";

    public static DateTimeOffset NextSummary(DateTimeOffset now, int hour)
    {
        var local = now.ToOffset(PhnomPenh);
        var today = new DateTimeOffset(local.Year, local.Month, local.Day, hour, 0, 0, PhnomPenh);
        return local < today ? today : today.AddDays(1);
    }

    /// <summary>Returns a message only when the state changes.</summary>
    public string? Report(string service, bool works)
    {
        var before = _failures.GetValueOrDefault(service);
        _failures[service] = works ? 0 : before + 1;
        if (works) return before >= FailuresBeforeAlarm ? $"✅ Working again: {service}" : null;
        return before + 1 == FailuresBeforeAlarm ? $"🔴 Not working: {service}" : null;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var hour = Math.Clamp(config.GetValue("Security:DailySummaryHour", 8), 0, 23);
        var summary = NextSummary(time.GetUtcNow(), hour);
        // Give all containers time to start after a deployment.
        await Task.Delay(TimeSpan.FromSeconds(config.GetValue("Security:ServiceCheckDelaySeconds", 90)), stop);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(config.GetValue("Security:ServiceCheckSeconds", 30)));
        do
        {
            foreach (var (name, url) in _services)
            {
                if (Report(name, await Works(url, stop)) is not { } message) continue;
                logger.LogWarning("Service state: {Message}", message);
                phone.Queue(message);
            }
            if (time.GetUtcNow() < summary) continue;
            summary = NextSummary(time.GetUtcNow(), hour);
            phone.Queue(Summary());
        }
        while (await timer.WaitForNextTickAsync(stop));
    }

    public string Summary()
    {
        var (totals, addresses) = traffic.LastDay();
        var recent = attacks.History().Count(a => time.GetUtcNow().UtcDateTime - a.LastSeen < TimeSpan.FromDays(1));
        return $"📊 Last 24 hours: {totals.Total} API requests from {addresses} addresses, {totals.FailedSignIns} failed sign-ins, " +
               $"{totals.Errors} server errors, {recent} alerts, {blocks.Active().Count} addresses blocked now.";
    }

    private async Task<bool> Works(string url, CancellationToken stop)
    {
        try
        {
            using var response = await clients.CreateClient(AdminAccess.HttpClientName).GetAsync(url, stop);
            return response.IsSuccessStatusCode;
        }
        catch (Exception) when (!stop.IsCancellationRequested) { return false; }
    }
}
