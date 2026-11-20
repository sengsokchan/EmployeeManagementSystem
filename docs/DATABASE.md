# Database (SQL Server, T-SQL)

Migrations: `src/HrApi/Database/Migrations/*.sql`, embedded in the HR API and applied in name order by
`DatabaseMigrator` when `Database:ApplyMigrations=true` (each script in a transaction, batches split on `GO`,
recorded with a SHA-256 checksum in `dbo.SchemaVersions`). Scripts named `*procedures*` are repeatable
(`CREATE OR ALTER`) and re-run when changed; other scripts must never be edited after release.

## Tables added

| Table | Purpose |
|---|---|
| `ApiClients` | OAuth2 clients: id, PBKDF2 secret hash, scopes |
| `RefreshTokens` | one row per refresh token: SHA-256 hash, family (sign-in), expiry, revocation reason, device, IP |
| `OutboxMessages` | integration events waiting to be published to RabbitMQ (filtered index on unsent rows) |
| `SchemaVersions` | applied migration scripts |

## Stored procedures

| Procedure | Used by | What it guarantees |
|---|---|---|
| `usp_GetPayrollInputs(@PeriodStart, @PeriodEnd)` | payroll generation | one set-based query: salary, overtime minutes, absent days, unpaid leave days clipped to the period, "already generated" flag |
| `usp_DecideLeave(@LeaveId, @ExpectedStatus, @NewStatus, @Comment, @CommentBy)` | leave approval | `UPDLOCK, ROWLOCK` + optimistic check: if someone changed the request since it was read -> error **50002**; illegal transition -> **50003**; not found -> **50001**. Two approvers clicking at once cannot both succeed |
| `usp_RotateRefreshToken(...)` | `/api/auth/refresh` | atomic one-time use; reuse of a rotated token revokes the whole family; returns `ok / invalid / expired / revoked / reuse-detected` |
| `usp_GetAttendanceSummary(@From, @To, @DepartmentId)` | `/api/reports/attendance-summary`, SOAP | days worked, late days/minutes, absences, overtime hours, WFH days, average check-in time |
| `usp_GetPayslip(@EmployeeCode, @Year, @Month)` | partner API, SOAP | payslip with department and position |
| `usp_GetLeaveBalance(@EmployeeId, @Year)` | SOAP | entitlement (HR override or default), used, pending, remaining per leave type |

Error handling pattern (all writing procedures):

```sql
SET NOCOUNT ON; SET XACT_ABORT ON;
BEGIN TRY
    BEGIN TRANSACTION;
    ...  THROW 5000x, @Message, 1;  ...
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;   -- never leave the caller with a doomed transaction
    THROW;                                      -- re-raise the original error number/message
END CATCH
```

The API maps 50001 -> 404 and 50002/50003 -> 400 with the procedure's message.

## Notification service database (`HrNotifications`)

`Notifications` (recipient, title, body, read time, email status) and `ProcessedMessages` (RabbitMQ message id,
primary key = idempotency). Created by the service on first start.
