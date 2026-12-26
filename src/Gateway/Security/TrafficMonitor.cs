using System.Text.RegularExpressions;

namespace HrPlatform.Gateway.Security;

public sealed record RequestEntry(DateTime Time, string Ip, string Country, string Method, string Path, int Status, long Ms,
    string Agent, string CorrelationId, bool Blocked);

public sealed record Alert(string Kind, string Severity, string? Ip, string? Country, string Message, DateTime FirstSeen, DateTime LastSeen);

public sealed class Counts
{
    public int Total { get; set; }
    public int Refused { get; set; }        // 4xx, including blocked
    public int Errors { get; set; }         // 5xx
    public int FailedSignIns { get; set; }
    public int NotFound { get; set; }
    public int Forbidden { get; set; }
    public int Blocked { get; set; }
    public DateTime LastSeen { get; set; }

    public void Add(Counts other)
    {
        Total += other.Total; Refused += other.Refused; Errors += other.Errors; FailedSignIns += other.FailedSignIns;
        NotFound += other.NotFound; Forbidden += other.Forbidden; Blocked += other.Blocked;
        if (other.LastSeen > LastSeen) LastSeen = other.LastSeen;
    }
}

public sealed class AlertLimits
{
    public int RequestsPerMinute { get; set; } = 300;
    public int FailedSignIns { get; set; } = 10;
    public int FailedSignInsAllAddresses { get; set; } = 50;
    public int NotFound { get; set; } = 20;
    public int Forbidden { get; set; } = 15;
    public int ServerErrors { get; set; } = 10;
}

/// <summary>
/// Counts every API request of the last 24 hours per minute, address and path, and finds signs of an attack in the last
/// five minutes. Kept in memory only, with fixed limits so that an attack cannot fill the memory. Query strings, bodies
/// and tokens are never stored.
/// </summary>
public sealed partial class TrafficMonitor(GeoIp geo, TimeProvider time, AlertLimits limits)
{
    public const string OtherAddresses = "(other addresses)";
    public static readonly TimeSpan AlertWindow = TimeSpan.FromMinutes(5);
    private const int KeepMinutes = 1440, KeepRecent = 3000, AddressesPerMinute = 500, PathsPerMinute = 100;

    private sealed class Minute
    {
        public readonly Counts All = new();
        public readonly Dictionary<string, Counts> Addresses = [];
        public readonly Dictionary<string, int> Paths = [];
    }

    private readonly object _lock = new();
    private readonly SortedDictionary<long, Minute> _minutes = [];
    private readonly Queue<RequestEntry> _recent = new();

    public void Record(string ip, string method, string path, int status, long ms, string agent, string correlationId, bool blocked)
    {
        var now = time.GetUtcNow().UtcDateTime;
        path = Clean(path, 200);
        var one = new Counts
        {
            Total = 1, LastSeen = now,
            Refused = status is >= 400 and < 500 ? 1 : 0,
            Errors = status >= 500 ? 1 : 0,
            Blocked = blocked ? 1 : 0,
            FailedSignIns = !blocked && IsSignIn(path) && status is (401 or 423 or 429) ? 1 : 0,
            NotFound = status == 404 ? 1 : 0,
            Forbidden = status == 403 && !blocked ? 1 : 0,
        };
        var entry = new RequestEntry(now, ip, geo.Country(ip), Clean(method, 10), path, status, ms, Clean(agent, 160), correlationId, blocked);

        lock (_lock)
        {
            var key = Key(now);
            if (!_minutes.TryGetValue(key, out var minute))
            {
                _minutes[key] = minute = new Minute();
                while (_minutes.Count > 0 && _minutes.Keys.First() <= key - KeepMinutes) _minutes.Remove(_minutes.Keys.First());
            }
            minute.All.Add(one);
            var address = minute.Addresses.ContainsKey(ip) || minute.Addresses.Count < AddressesPerMinute ? ip : OtherAddresses;
            if (!minute.Addresses.TryGetValue(address, out var counts)) minute.Addresses[address] = counts = new Counts();
            counts.Add(one);
            var route = $"{entry.Method} {Ids().Replace(path, "/{id}")}";
            if (!minute.Paths.ContainsKey(route) && minute.Paths.Count >= PathsPerMinute) route = "(other paths)";
            minute.Paths[route] = minute.Paths.GetValueOrDefault(route) + 1;
            _recent.Enqueue(entry);
            if (_recent.Count > KeepRecent) _recent.Dequeue();
        }
    }

    public object Overview(int minutes, string? country, string? ip)
    {
        minutes = Math.Clamp(minutes, 5, KeepMinutes);
        var now = time.GetUtcNow().UtcDateTime;
        var first = Key(now) - minutes + 1;
        var step = Math.Max(1, minutes / 48);
        var totals = new Counts();
        var addresses = new Dictionary<string, Counts>();
        var paths = new Dictionary<string, int>();
        var timeline = Enumerable.Range(0, (minutes + step - 1) / step).Select(_ => new Counts()).ToArray();
        List<RequestEntry> recent;

        lock (_lock)
        {
            foreach (var (key, minute) in _minutes.Where(m => m.Key >= first))
            {
                totals.Add(minute.All);
                timeline[(key - first) / step].Add(minute.All);
                foreach (var (address, counts) in minute.Addresses)
                {
                    if (!addresses.TryGetValue(address, out var sum)) addresses[address] = sum = new Counts();
                    sum.Add(counts);
                }
                foreach (var (path, count) in minute.Paths) paths[path] = paths.GetValueOrDefault(path) + count;
            }
            recent = _recent.Reverse()
                .Where(r => (country is null || r.Country == country) && (ip is null || r.Ip == ip)).Take(100).ToList();
        }

        var byAddress = addresses.Select(a => new { Ip = a.Key, Country = geo.Country(a.Key), Counts = a.Value }).ToList();
        return new
        {
            now, minutes, stepMinutes = step, totals,
            addressCount = byAddress.Count(a => a.Ip != OtherAddresses),
            timeline = timeline.Select((counts, i) => new
            {
                time = DateTime.UnixEpoch.AddMinutes(first + i * step),
                ok = counts.Total - counts.Refused - counts.Errors, refused = counts.Refused, errors = counts.Errors,
            }),
            countries = byAddress.GroupBy(a => a.Country)
                .Select(g => new
                {
                    country = g.Key, addresses = g.Count(), requests = g.Sum(a => a.Counts.Total),
                    refused = g.Sum(a => a.Counts.Refused), failedSignIns = g.Sum(a => a.Counts.FailedSignIns),
                })
                .OrderByDescending(c => c.requests).Take(50),
            addresses = byAddress.Where(a => (country is null || a.Country == country) && (ip is null || a.Ip == ip))
                .OrderByDescending(a => a.Counts.Total).Take(100)
                .Select(a => new
                {
                    a.Ip, a.Country, a.Counts.Total, a.Counts.Refused, a.Counts.Errors, a.Counts.FailedSignIns, a.Counts.Blocked, a.Counts.LastSeen,
                }),
            paths = paths.OrderByDescending(p => p.Value).Take(10).Select(p => new { path = p.Key, requests = p.Value }),
            recent,
        };
    }

    public (Counts Totals, int Addresses) LastDay()
    {
        var totals = new Counts();
        var addresses = new HashSet<string>();
        var first = Key(time.GetUtcNow().UtcDateTime) - KeepMinutes + 1;
        lock (_lock)
        {
            foreach (var (_, minute) in _minutes.Where(m => m.Key >= first))
            {
                totals.Add(minute.All);
                addresses.UnionWith(minute.Addresses.Keys);
            }
        }
        addresses.Remove(OtherAddresses);
        return (totals, addresses.Count);
    }

    public IReadOnlyList<Alert> FindAlerts()
    {
        var now = time.GetUtcNow().UtcDateTime;
        var from = Key(now) - (long)AlertWindow.TotalMinutes + 1;
        var totals = new Counts();
        var addresses = new Dictionary<string, (Counts Sum, int Peak)>();
        lock (_lock)
        {
            foreach (var (_, minute) in _minutes.Where(m => m.Key >= from))
            {
                totals.Add(minute.All);
                foreach (var (address, counts) in minute.Addresses)
                {
                    var (sum, peak) = addresses.TryGetValue(address, out var found) ? found : (new Counts(), 0);
                    sum.Add(counts);
                    addresses[address] = (sum, Math.Max(peak, counts.Total));
                }
            }
        }

        var alerts = new List<Alert>();
        void Add(string kind, string severity, string? ip, string message) =>
            alerts.Add(new Alert(kind, severity, ip, ip is null ? null : geo.Country(ip), message, now, now));

        foreach (var (address, (sum, peak)) in addresses)
        {
            var ip = address == OtherAddresses ? null : address;
            if (ip is not null && sum.FailedSignIns >= limits.FailedSignIns)
                Add("password-guessing", "critical", ip, $"{sum.FailedSignIns} failed sign-ins in 5 minutes");
            if (peak >= limits.RequestsPerMinute)
                Add("flood", "critical", ip, $"{peak} requests in one minute");
            if (ip is not null && sum.NotFound >= limits.NotFound)
                Add("scanning", "warning", ip, $"{sum.NotFound} requests for addresses that do not exist in 5 minutes");
            if (ip is not null && sum.Forbidden >= limits.Forbidden)
                Add("no-permission", "warning", ip, $"{sum.Forbidden} requests without permission in 5 minutes");
        }
        if (totals.FailedSignIns >= limits.FailedSignInsAllAddresses)
            Add("password-guessing-many", "critical", null, $"{totals.FailedSignIns} failed sign-ins in 5 minutes from all addresses together");
        if (totals.Errors >= limits.ServerErrors)
            Add("server-errors", "warning", null, $"{totals.Errors} server errors (5xx) in 5 minutes");
        return alerts;
    }

    private static long Key(DateTime utc) => (long)(utc - DateTime.UnixEpoch).TotalMinutes;

    private static bool IsSignIn(string path)
    {
        path = path.TrimEnd('/');
        return path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase) || path.Equals("/connect/token", StringComparison.OrdinalIgnoreCase);
    }

    private static string Clean(string text, int length) =>
        string.Concat(text.Take(length).Select(c => char.IsControl(c) ? '?' : c));

    [GeneratedRegex(@"/\d+(?=/|$)")]
    private static partial Regex Ids();
}
