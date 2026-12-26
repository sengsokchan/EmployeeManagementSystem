namespace HrPlatform.Gateway.Security;

/// <summary>Looks for attacks every few seconds, writes new ones to the log, and blocks the address when auto-block is on.</summary>
public sealed class AttackWatcher(TrafficMonitor traffic, BlockList blocks, AdminAccess admins, PhoneMessages phone, TimeProvider time, ILogger<AttackWatcher> logger)
    : BackgroundService
{
    public const int AutoBlockMinutes = 30;
    private const int KeepAlerts = 100;
    private readonly object _lock = new();
    private readonly List<Alert> _history = [];

    public IReadOnlyList<Alert> History() { lock (_lock) return _history.OrderByDescending(a => a.LastSeen).ToList(); }

    public void Check()
    {
        foreach (var alert in traffic.FindAlerts())
        {
            var isNew = false;
            lock (_lock)
            {
                // The same attack stays one alert until it has been quiet for the length of the alert window.
                var index = _history.FindIndex(a => a.Kind == alert.Kind && a.Ip == alert.Ip && alert.LastSeen - a.LastSeen < TrafficMonitor.AlertWindow);
                if (index >= 0) _history[index] = alert with { FirstSeen = _history[index].FirstSeen };
                else
                {
                    isNew = true;
                    _history.Add(alert);
                    if (_history.Count > KeepAlerts) _history.RemoveAt(0);
                    logger.LogWarning("Security alert {Kind} from {Ip} ({Country}): {Message}", alert.Kind, alert.Ip ?? "many", alert.Country ?? "-", alert.Message);
                }
            }
            var from = alert.Ip is null ? "" : $" - {alert.Ip} ({alert.Country})";
            if (isNew) phone.Queue($"{(alert.Severity == "critical" ? "🚨 Attack" : "⚠️ Warning")}: {alert.Message}{from}");
            if (blocks.AutoBlock && alert is { Severity: "critical", Ip: { } ip } && !blocks.IsBlocked(ip) && admins.CanBlock(ip))
            {
                blocks.Add(ip, AutoBlockMinutes, alert.Message, "automatic");
                phone.Queue($"⛔ Blocked automatically for {AutoBlockMinutes} minutes{from}");
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), time);
        while (await timer.WaitForNextTickAsync(stop))
        {
            try { Check(); }
            catch (Exception exception) { logger.LogError(exception, "The attack check failed"); }
        }
    }
}
