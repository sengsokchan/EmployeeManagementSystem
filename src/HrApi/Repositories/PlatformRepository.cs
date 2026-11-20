using System.Data;
using HrManagementSystem.Application;
using Microsoft.Data.SqlClient;

namespace HrManagementSystem.Infrastructure.Persistence;

/// <summary>ADO.NET access to the platform tables and stored procedures (all parameterised).</summary>
public sealed class PlatformRepository(IConfiguration configuration, IBusinessClock clock) : IPlatformRepository
{
    private readonly string _connectionString = configuration.GetConnectionString("DefaultConnection")
        ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
    private bool? _proceduresAvailable;

    public bool StoredProceduresAvailable => _proceduresAvailable ??= Scalar<int>(
        "SELECT CASE WHEN OBJECT_ID(N'dbo.usp_GetPayrollInputs', N'P') IS NOT NULL AND OBJECT_ID(N'dbo.RefreshTokens', N'U') IS NOT NULL THEN 1 ELSE 0 END") == 1;

    // ---------------------------------------------------------------- refresh tokens
    public void InsertRefreshToken(int userId, Guid familyId, string tokenHash, DateTime expiresAtUtc, ClientInfo client) => Execute(
        """
        INSERT INTO dbo.RefreshTokens (UserId, FamilyId, TokenHash, ExpiresAt, UserAgent, IpAddress, DeviceName)
        VALUES (@UserId, @FamilyId, @TokenHash, @ExpiresAt, @UserAgent, @IpAddress, @DeviceName)
        """,
        P("@UserId", userId), P("@FamilyId", familyId), P("@TokenHash", tokenHash), P("@ExpiresAt", expiresAtUtc),
        P("@UserAgent", Truncate(client.UserAgent, 400)), P("@IpAddress", Truncate(client.IpAddress, 64)), P("@DeviceName", Truncate(client.DeviceName, 160)));

    public RefreshRotation RotateRefreshToken(string tokenHash, string newTokenHash, DateTime newExpiresAtUtc, ClientInfo client)
    {
        using var connection = Open();
        using var command = Procedure(connection, "dbo.usp_RotateRefreshToken",
            P("@TokenHash", tokenHash), P("@NewTokenHash", newTokenHash), P("@NewExpiresAt", newExpiresAtUtc),
            P("@UserAgent", Truncate(client.UserAgent, 400)), P("@IpAddress", Truncate(client.IpAddress, 64)), P("@DeviceName", Truncate(client.DeviceName, 160)));
        using var reader = command.ExecuteReader();
        reader.Read();
        return new RefreshRotation(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt32(1));
    }

    public int? RevokeRefreshToken(string tokenHash, string reason) => Query(
        """
        UPDATE dbo.RefreshTokens
        SET RevokedAt = SYSUTCDATETIME(), RevokedReason = @Reason
        OUTPUT inserted.UserId
        WHERE FamilyId = (SELECT FamilyId FROM dbo.RefreshTokens WHERE TokenHash = @TokenHash) AND RevokedAt IS NULL
        """,
        r => (int?)r.GetInt32(0), P("@TokenHash", tokenHash), P("@Reason", reason)).FirstOrDefault();

    public IReadOnlyList<SessionView> GetActiveSessions(int userId, string? currentTokenHash) => Query(
        """
        SELECT Id, DeviceName, IpAddress, CreatedAt, LastUsedAt, ExpiresAt, CASE WHEN TokenHash = @Current THEN 1 ELSE 0 END
        FROM dbo.RefreshTokens
        WHERE UserId = @UserId AND RevokedAt IS NULL AND ExpiresAt > SYSUTCDATETIME()
        ORDER BY COALESCE(LastUsedAt, CreatedAt) DESC
        """,
        r => new SessionView(
            r.GetInt64(0),
            r.IsDBNull(1) ? "Unknown device" : r.GetString(1),
            r.IsDBNull(2) ? null : r.GetString(2),
            clock.ToLocal(r.GetDateTime(3)),
            r.IsDBNull(4) ? null : clock.ToLocal(r.GetDateTime(4)),
            clock.ToLocal(r.GetDateTime(5)),
            r.GetInt32(6) == 1),
        P("@UserId", userId), P("@Current", (object?)currentTokenHash ?? DBNull.Value));

    public bool RevokeSession(long sessionId, int userId) => Execute(
        """
        UPDATE dbo.RefreshTokens SET RevokedAt = SYSUTCDATETIME(), RevokedReason = N'revoked-by-user'
        WHERE Id = @Id AND UserId = @UserId AND RevokedAt IS NULL
        """,
        P("@Id", sessionId), P("@UserId", userId)) > 0;

    public void RevokeAllSessions(int userId, string reason) => Execute(
        "UPDATE dbo.RefreshTokens SET RevokedAt = SYSUTCDATETIME(), RevokedReason = @Reason WHERE UserId = @UserId AND RevokedAt IS NULL",
        P("@UserId", userId), P("@Reason", reason));

    // ---------------------------------------------------------------- OAuth2 clients
    public ApiClient? FindClient(string clientId) => Query(
        "SELECT Id, ClientId, Name, SecretHash, Scopes, IsActive FROM dbo.ApiClients WHERE ClientId = @ClientId",
        r => new ApiClient(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3),
            r.GetString(4).Split(' ', StringSplitOptions.RemoveEmptyEntries), r.GetBoolean(5)),
        P("@ClientId", clientId)).FirstOrDefault();

    public void UpsertClient(string clientId, string name, string secretHash, string scopes) => Execute(
        """
        MERGE dbo.ApiClients AS target
        USING (SELECT @ClientId AS ClientId) AS source ON target.ClientId = source.ClientId
        WHEN MATCHED THEN UPDATE SET Name = @Name, SecretHash = @SecretHash, Scopes = @Scopes, IsActive = 1
        WHEN NOT MATCHED THEN INSERT (ClientId, Name, SecretHash, Scopes) VALUES (@ClientId, @Name, @SecretHash, @Scopes);
        """,
        P("@ClientId", clientId), P("@Name", name), P("@SecretHash", secretHash), P("@Scopes", scopes));

    public void TouchClient(int id) => Execute("UPDATE dbo.ApiClients SET LastUsedAt = SYSUTCDATETIME() WHERE Id = @Id", P("@Id", id));

    // ---------------------------------------------------------------- outbox
    public void EnqueueOutbox(string eventType, string payload, string? correlationId) => Execute(
        "INSERT INTO dbo.OutboxMessages (EventType, Payload, CorrelationId) VALUES (@Type, @Payload, @CorrelationId)",
        P("@Type", eventType), P("@Payload", payload), P("@CorrelationId", Truncate(correlationId, 64)));

    public IReadOnlyList<OutboxMessage> GetUnsentOutbox(int max) => Query(
        """
        SELECT TOP (@Max) Id, MessageId, EventType, Payload, CorrelationId, Attempts
        FROM dbo.OutboxMessages WITH (READPAST)
        WHERE SentAt IS NULL AND Attempts < 20
        ORDER BY Id
        """,
        r => new OutboxMessage(r.GetInt64(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetInt32(5)),
        P("@Max", max));

    public void MarkOutboxSent(long id) => Execute("UPDATE dbo.OutboxMessages SET SentAt = SYSUTCDATETIME(), Attempts = Attempts + 1, LastError = NULL WHERE Id = @Id", P("@Id", id));

    public void MarkOutboxFailed(long id, string error) => Execute(
        "UPDATE dbo.OutboxMessages SET Attempts = Attempts + 1, LastError = @Error WHERE Id = @Id", P("@Id", id), P("@Error", Truncate(error, 1000)));

    // ---------------------------------------------------------------- stored procedures
    public IReadOnlyList<PayrollInput> GetPayrollInputs(DateOnly periodStart, DateOnly periodEnd) => ProcedureQuery(
        "dbo.usp_GetPayrollInputs",
        r => new PayrollInput(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetDecimal(3), r.GetInt32(4), r.GetInt32(5), r.GetDecimal(6), r.GetBoolean(7)),
        P("@PeriodStart", periodStart.ToDateTime(TimeOnly.MinValue)), P("@PeriodEnd", periodEnd.ToDateTime(TimeOnly.MinValue)));

    public IReadOnlyList<AttendanceSummaryRow> GetAttendanceSummary(DateOnly from, DateOnly to, int? departmentId) => ProcedureQuery(
        "dbo.usp_GetAttendanceSummary",
        r => new AttendanceSummaryRow(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetInt32(5),
            r.GetInt32(6), r.GetInt32(7), r.GetDecimal(8), r.GetInt32(9), r.IsDBNull(10) ? null : r.GetString(10)),
        P("@From", from.ToDateTime(TimeOnly.MinValue)), P("@To", to.ToDateTime(TimeOnly.MinValue)), P("@DepartmentId", (object?)departmentId ?? DBNull.Value));

    public PayslipRow? GetPayslip(string employeeCode, int year, int month) => ProcedureQuery(
        "dbo.usp_GetPayslip",
        r => new PayslipRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
            DateOnly.FromDateTime(r.GetDateTime(4)), DateOnly.FromDateTime(r.GetDateTime(5)),
            r.GetDecimal(6), r.GetDecimal(7), r.GetDecimal(8), r.GetDecimal(9), r.GetDecimal(10), r.GetDecimal(11), r.GetDecimal(12), r.GetString(13)),
        P("@EmployeeCode", employeeCode), P("@Year", year), P("@Month", month)).FirstOrDefault();

    public IReadOnlyList<LeaveBalanceRow> GetLeaveBalance(int employeeId, int year) => ProcedureQuery(
        "dbo.usp_GetLeaveBalance",
        r => new LeaveBalanceRow(r.GetString(0), r.GetDecimal(1), r.GetDecimal(2), r.GetDecimal(3)),
        P("@EmployeeId", employeeId), P("@Year", year));

    // ---------------------------------------------------------------- helpers
    private SqlConnection Open()
    {
        var connection = new SqlConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static SqlCommand Procedure(SqlConnection connection, string name, params SqlParameter[] parameters)
    {
        var command = new SqlCommand(name, connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddRange(parameters);
        return command;
    }

    private List<T> ProcedureQuery<T>(string name, Func<SqlDataReader, T> map, params SqlParameter[] parameters)
    {
        using var connection = Open();
        using var command = Procedure(connection, name, parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(map(reader));
        return rows;
    }

    private List<T> Query<T>(string sql, Func<SqlDataReader, T> map, params SqlParameter[] parameters)
    {
        using var connection = Open();
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(map(reader));
        return rows;
    }

    private T Scalar<T>(string sql)
    {
        using var connection = Open();
        using var command = new SqlCommand(sql, connection);
        return (T)Convert.ChangeType(command.ExecuteScalar()!, typeof(T));
    }

    private int Execute(string sql, params SqlParameter[] parameters)
    {
        using var connection = Open();
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        return command.ExecuteNonQuery();
    }

    private static SqlParameter P(string name, object? value) => new(name, value ?? DBNull.Value);
    private static string? Truncate(string? value, int max) => value is null || value.Length <= max ? value : value[..max];
}
