namespace HrManagementSystem.Application;

/// <summary>Who is calling: browser/app details recorded on sign-in sessions and audit entries.</summary>
public sealed record ClientInfo(string? UserAgent, string? IpAddress, string DeviceName)
{
    public static readonly ClientInfo Unknown = new(null, null, "Unknown device");
}

public sealed record ApiClient(int Id, string ClientId, string Name, string SecretHash, IReadOnlyList<string> Scopes, bool IsActive);

public sealed record RefreshRotation(string Result, int? UserId);

public sealed record SessionView(long Id, string DeviceName, string? IpAddress, DateTime CreatedAt, DateTime? LastUsedAt, DateTime ExpiresAt, bool IsCurrent);

public sealed record OutboxMessage(long Id, Guid MessageId, string EventType, string Payload, string? CorrelationId, int Attempts);

public sealed record PayrollInput(
    int EmployeeId,
    string EmployeeCode,
    string FullName,
    decimal BasicSalary,
    int OvertimeMinutes,
    int AbsentDays,
    decimal UnpaidLeaveDays,
    bool AlreadyGenerated);

public sealed record AttendanceSummaryRow(
    int EmployeeId,
    string EmployeeCode,
    string FullName,
    string Department,
    int DaysWorked,
    int LateDays,
    int TotalLateMinutes,
    int AbsentDays,
    decimal OvertimeHours,
    int WorkFromHomeDays,
    string? AverageCheckIn);

public sealed record PayslipRow(
    string EmployeeCode,
    string FullName,
    string Department,
    string Position,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    decimal BasicSalary,
    decimal Allowance,
    decimal Bonus,
    decimal OvertimePay,
    decimal Tax,
    decimal Deduction,
    decimal NetSalary,
    string Status);

public sealed record LeaveBalanceRow(string LeaveType, decimal EntitledDays, decimal UsedDays, decimal PendingDays)
{
    public decimal RemainingDays => EntitledDays - UsedDays - PendingDays;
}

/// <summary>
/// Data access for the platform features added on top of the original HR schema:
/// OAuth2 clients, refresh-token sessions, the event outbox and the T-SQL stored procedures.
/// </summary>
public interface IPlatformRepository
{
    bool StoredProceduresAvailable { get; }

    void InsertRefreshToken(int userId, Guid familyId, string tokenHash, DateTime expiresAtUtc, ClientInfo client);
    RefreshRotation RotateRefreshToken(string tokenHash, string newTokenHash, DateTime newExpiresAtUtc, ClientInfo client);
    int? RevokeRefreshToken(string tokenHash, string reason);
    IReadOnlyList<SessionView> GetActiveSessions(int userId, string? currentTokenHash);
    bool RevokeSession(long sessionId, int userId);
    void RevokeAllSessions(int userId, string reason);

    ApiClient? FindClient(string clientId);
    void UpsertClient(string clientId, string name, string secretHash, string scopes);
    void TouchClient(int id);

    void EnqueueOutbox(string eventType, string payload, string? correlationId);
    IReadOnlyList<OutboxMessage> GetUnsentOutbox(int max);
    void MarkOutboxSent(long id);
    void MarkOutboxFailed(long id, string error);

    IReadOnlyList<PayrollInput> GetPayrollInputs(DateOnly periodStart, DateOnly periodEnd);
    IReadOnlyList<AttendanceSummaryRow> GetAttendanceSummary(DateOnly from, DateOnly to, int? departmentId);
    PayslipRow? GetPayslip(string employeeCode, int year, int month);
    IReadOnlyList<LeaveBalanceRow> GetLeaveBalance(int employeeId, int year);
}

/// <summary>Raises integration events (stored in the outbox, published to RabbitMQ by a background worker).</summary>
public interface IEventPublisher
{
    void Publish(string eventType, object payload);
}
