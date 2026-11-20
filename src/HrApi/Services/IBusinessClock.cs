namespace HrManagementSystem.Application;

public interface IBusinessClock
{
    DateTime LocalNow { get; }
    DateOnly Today { get; }

    /// <summary>Converts a UTC timestamp from the database (SYSUTCDATETIME) to business-local time for display.</summary>
    DateTime ToLocal(DateTime utc);
}
