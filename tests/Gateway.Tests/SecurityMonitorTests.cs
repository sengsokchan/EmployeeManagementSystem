using System.Net;
using HrPlatform.Gateway.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace HrPlatform.Gateway.Tests;

public sealed class SecurityMonitorTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Documentation address ranges (RFC 5737 / 3849), so no real network is named.
    private static readonly GeoIp Geo = new(new StringReader(
        "198.51.100.0,198.51.100.255,KH\n203.0.113.0,203.0.113.127,SG\n2001:db8::,2001:db8::ffff,JP\nbad line\n192.0.2.0,192.0.2.255,ZZ\n"));
    private readonly Clock _clock = new();
    private TrafficMonitor Monitor() => new(Geo, _clock, new AlertLimits());

    private static void Send(TrafficMonitor traffic, int times, string ip, string path, int status, bool blocked = false)
    {
        for (var i = 0; i < times; i++) traffic.Record(ip, "POST", path, status, 5, "test", "id", blocked);
    }

    [Theory]
    [InlineData("198.51.100.0", "KH")]
    [InlineData("198.51.100.255", "KH")]
    [InlineData("203.0.113.127", "SG")]
    [InlineData("203.0.113.128", "Unknown")]
    [InlineData("192.0.2.1", "Unknown")]
    [InlineData("2001:db8::5", "JP")]
    [InlineData("10.1.2.3", "Private")]
    [InlineData("172.18.0.1", "Private")]
    [InlineData("not an address", "Unknown")]
    public void Country_is_found_by_range(string ip, string country) => Assert.Equal(country, Geo.Country(ip));

    [Fact]
    public void The_same_visitor_has_one_address() =>
        Assert.Equal("198.51.100.7", GeoIp.Normalize(IPAddress.Parse("::ffff:198.51.100.7")));

    [Theory]
    [InlineData("/api/auth/login")]
    [InlineData("/API/Auth/Login/")]
    [InlineData("/connect/token")]
    public void Ten_failed_sign_ins_are_password_guessing(string path)
    {
        var traffic = Monitor();
        Send(traffic, 9, "198.51.100.7", path, 401);
        Assert.Empty(traffic.FindAlerts());
        Send(traffic, 1, "198.51.100.7", path, 429);
        var alert = Assert.Single(traffic.FindAlerts());
        Assert.Equal(("password-guessing", "critical", "198.51.100.7", "KH"), (alert.Kind, alert.Severity, alert.Ip, alert.Country));
    }

    [Fact]
    public void Old_failures_and_normal_traffic_raise_no_alert()
    {
        var traffic = Monitor();
        Send(traffic, 9, "198.51.100.7", "/api/auth/login", 401);
        _clock.Now += TimeSpan.FromMinutes(6);
        Send(traffic, 9, "198.51.100.7", "/api/auth/login", 401);
        Send(traffic, 200, "203.0.113.5", "/api/employees", 200);
        Assert.Empty(traffic.FindAlerts());
    }

    [Fact]
    public void Flood_scanning_and_spread_out_guessing_are_found()
    {
        var traffic = Monitor();
        Send(traffic, 300, "203.0.113.5", "/api/employees", 200);
        Send(traffic, 20, "203.0.113.6", "/api/none", 404);
        for (var i = 1; i <= 50; i++) Send(traffic, 1, $"198.51.100.{i}", "/api/auth/login", 401);
        Assert.Equal(["flood", "password-guessing-many", "scanning"], traffic.FindAlerts().Select(a => a.Kind).Order());
    }

    [Fact]
    public void Many_addresses_do_not_fill_the_memory_and_nothing_is_lost_from_the_total()
    {
        var traffic = Monitor();
        for (var i = 0; i < 2000; i++) Send(traffic, 1, $"203.0.{i / 250}.{i % 250}", $"/api/x{i}", 404);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(traffic.Overview(60, null, null));
        Assert.Equal(2000, json.GetProperty("totals").GetProperty("Total").GetInt32());
        Assert.Equal(500, json.GetProperty("addressCount").GetInt32());
    }

    [Theory]
    [InlineData("2026-12-23T00:59:00Z", "2026-12-23T01:00:00Z")]     // 07:59 in Phnom Penh
    [InlineData("2026-12-23T01:00:00Z", "2026-12-24T01:00:00Z")]     // exactly 08:00: tomorrow
    [InlineData("2026-12-23T18:00:00Z", "2026-12-24T01:00:00Z")]     // 01:00 the next day in Phnom Penh
    public void Daily_summary_is_at_eight_in_Phnom_Penh(string now, string next) =>
        Assert.Equal(DateTimeOffset.Parse(next), ServiceWatcher.NextSummary(DateTimeOffset.Parse(now), 8));

    [Fact]
    public void A_large_attack_becomes_one_short_message()
    {
        var text = PhoneMessages.Compose(Enumerable.Range(1, 40).Select(i => $"line {i}").ToList());
        Assert.Equal(13, text.Split('\n').Length);
        Assert.Contains("and 28 more", text);
    }

    [Fact]
    public void Blocks_end_on_time_and_survive_a_restart()
    {
        var file = Path.Combine(Path.GetTempPath(), $"blocks-{Guid.NewGuid():N}.json");
        try
        {
            var blocks = new BlockList(file, _clock, NullLogger.Instance);
            blocks.Add("198.51.100.7", 15, "test", "admin");
            blocks.Add("203.0.113.5", 0, "test", "admin");
            blocks.SetAutoBlock(true, "admin");

            var restarted = new BlockList(file, _clock, NullLogger.Instance);
            Assert.True(restarted.AutoBlock);
            Assert.True(restarted.IsBlocked("198.51.100.7"));
            _clock.Now += TimeSpan.FromMinutes(16);
            Assert.False(restarted.IsBlocked("198.51.100.7"));
            Assert.True(restarted.IsBlocked("203.0.113.5"));
            Assert.True(restarted.Remove("203.0.113.5", "admin"));
            Assert.False(restarted.IsBlocked("203.0.113.5"));
        }
        finally { File.Delete(file); }
    }
}
