using HrManagementSystem.Application;

namespace HrManagementSystem.Infrastructure;

/// <summary>
/// Business-local time. Cloud Run containers run in UTC, so DateTime.Now would put
/// check-in lateness (08:30), overtime (17:30) and "today" 7 hours off.
/// Configure with Business:TimeZone (IANA or Windows id); defaults to Asia/Phnom_Penh (UTC+7).
/// </summary>
public sealed class BusinessClock : IBusinessClock
{
    private readonly TimeZoneInfo _zone;

    public BusinessClock(IConfiguration configuration)
    {
        var id = configuration["Business:TimeZone"];
        _zone = TryFind(string.IsNullOrWhiteSpace(id) ? "Asia/Phnom_Penh" : id.Trim())
                ?? TryFind("SE Asia Standard Time")
                ?? TimeZoneInfo.CreateCustomTimeZone("UTC+07", TimeSpan.FromHours(7), "UTC+07", "UTC+07");
    }

    public DateTime LocalNow => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _zone);
    public DateOnly Today => DateOnly.FromDateTime(LocalNow);

    private static TimeZoneInfo? TryFind(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { return null; }
        catch (InvalidTimeZoneException) { return null; }
    }
}
