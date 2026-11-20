-- 002: T-SQL stored procedures used by the API, the SOAP service and payroll generation.
-- Business rules that must be atomic (leave decisions, refresh-token rotation) live here so two
-- requests arriving at the same time cannot both succeed.

-- Payroll inputs for one period: salary, overtime, absences and unpaid leave per active employee.
CREATE OR ALTER PROCEDURE dbo.usp_GetPayrollInputs
    @PeriodStart DATE,
    @PeriodEnd DATE
AS
BEGIN
    SET NOCOUNT ON;
    IF @PeriodEnd < @PeriodStart
        THROW 50010, N'Period end must be on or after period start.', 1;

    SELECT
        e.Id AS EmployeeId,
        e.EmployeeCode,
        e.FullName,
        e.BasicSalary,
        ISNULL(att.OvertimeMinutes, 0) AS OvertimeMinutes,
        ISNULL(att.AbsentDays, 0) AS AbsentDays,
        CAST(ISNULL(unpaid.Days, 0) AS DECIMAL(6, 1)) AS UnpaidLeaveDays,
        CAST(CASE WHEN EXISTS (
            SELECT 1 FROM dbo.Payroll p
            WHERE p.EmployeeId = e.Id AND p.PeriodStart = @PeriodStart AND p.PeriodEnd = @PeriodEnd)
            THEN 1 ELSE 0 END AS BIT) AS AlreadyGenerated
    FROM dbo.Employees e
    OUTER APPLY (
        SELECT SUM(a.OvertimeMinutes) AS OvertimeMinutes,
               SUM(CASE WHEN a.Status = N'Absent' THEN 1 ELSE 0 END) AS AbsentDays
        FROM dbo.Attendance a
        WHERE a.EmployeeId = e.Id AND a.WorkDate BETWEEN @PeriodStart AND @PeriodEnd
    ) att
    OUTER APPLY (
        SELECT SUM(CASE WHEN l.IsHalfDay = 1 THEN 0.5
                        ELSE DATEDIFF(DAY,
                                 CASE WHEN l.StartDate > @PeriodStart THEN l.StartDate ELSE @PeriodStart END,
                                 CASE WHEN l.EndDate < @PeriodEnd THEN l.EndDate ELSE @PeriodEnd END) + 1 END) AS Days
        FROM dbo.LeaveRequests l
        WHERE l.EmployeeId = e.Id AND l.LeaveType = N'Unpaid leave' AND l.Status = N'Approved'
          AND l.StartDate <= @PeriodEnd AND l.EndDate >= @PeriodStart
    ) unpaid
    WHERE e.Status = N'Active' AND e.JoinDate <= @PeriodEnd
    ORDER BY e.Id;
END
GO

-- Approve/reject a leave request. Locks the row, checks it is still in the state the caller saw
-- (optimistic concurrency) and that the transition is allowed, then updates it.
CREATE OR ALTER PROCEDURE dbo.usp_DecideLeave
    @LeaveId INT,
    @ExpectedStatus NVARCHAR(40),
    @NewStatus NVARCHAR(40),
    @Comment NVARCHAR(600) = NULL,
    @CommentBy NVARCHAR(10)            -- 'Manager' or 'Hr'
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @Current NVARCHAR(40), @Message NVARCHAR(400);

    BEGIN TRY
    BEGIN TRANSACTION;

    SELECT @Current = Status FROM dbo.LeaveRequests WITH (UPDLOCK, ROWLOCK) WHERE Id = @LeaveId;

    IF @Current IS NULL
        THROW 50001, N'Leave request not found.', 1;

    IF @Current <> @ExpectedStatus
    BEGIN
        SET @Message = CONCAT(N'This leave request was already changed by someone else (it is now ', @Current, N'). Refresh and try again.');
        THROW 50002, @Message, 1;
    END

    IF NOT ((@Current = N'Pending' AND @NewStatus IN (N'ManagerApproved', N'Approved', N'Rejected'))
         OR (@Current = N'ManagerApproved' AND @NewStatus IN (N'Approved', N'Rejected')))
    BEGIN
        SET @Message = CONCAT(N'Cannot change leave from ', @Current, N' to ', @NewStatus, N'.');
        THROW 50003, @Message, 1;
    END

    UPDATE dbo.LeaveRequests
    SET Status = @NewStatus,
        ManagerComment = CASE WHEN @CommentBy = N'Manager' THEN @Comment ELSE ManagerComment END,
        HrComment = CASE WHEN @CommentBy = N'Hr' THEN @Comment ELSE HrComment END,
        UpdatedAt = SYSUTCDATETIME()
    WHERE Id = @LeaveId;

    COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        -- Always leave the caller without an open (doomed) transaction, then re-raise the original error.
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO

-- Attendance summary per employee for a date range (reports, SOAP).
CREATE OR ALTER PROCEDURE dbo.usp_GetAttendanceSummary
    @From DATE,
    @To DATE,
    @DepartmentId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF @To < @From
        THROW 50011, N'"To" must be on or after "From".', 1;

    SELECT
        e.Id AS EmployeeId,
        e.EmployeeCode,
        e.FullName,
        d.Name AS Department,
        COUNT(CASE WHEN a.Status <> N'Absent' THEN 1 END) AS DaysWorked,
        COUNT(CASE WHEN a.Status = N'Late' THEN 1 END) AS LateDays,
        ISNULL(SUM(a.LateMinutes), 0) AS TotalLateMinutes,
        COUNT(CASE WHEN a.Status = N'Absent' THEN 1 END) AS AbsentDays,
        CAST(ISNULL(SUM(a.OvertimeMinutes), 0) / 60.0 AS DECIMAL(9, 2)) AS OvertimeHours,
        COUNT(CASE WHEN a.WorkMode = N'Work From Home' THEN 1 END) AS WorkFromHomeDays,
        CONVERT(CHAR(5), DATEADD(SECOND,
            AVG(CASE WHEN a.CheckIn IS NOT NULL AND a.Status <> N'HalfDay'
                     THEN DATEDIFF(SECOND, CAST(a.WorkDate AS DATETIME2), a.CheckIn) END), CAST('00:00' AS TIME)), 108) AS AverageCheckIn
    FROM dbo.Employees e
    JOIN dbo.Departments d ON d.Id = e.DepartmentId
    LEFT JOIN dbo.Attendance a ON a.EmployeeId = e.Id AND a.WorkDate BETWEEN @From AND @To
    WHERE (@DepartmentId IS NULL OR e.DepartmentId = @DepartmentId)
      AND e.Status = N'Active'
    GROUP BY e.Id, e.EmployeeCode, e.FullName, d.Name
    ORDER BY d.Name, e.FullName;
END
GO

-- One payslip (SOAP + partner API).
CREATE OR ALTER PROCEDURE dbo.usp_GetPayslip
    @EmployeeCode NVARCHAR(20),
    @Year INT,
    @Month INT
AS
BEGIN
    SET NOCOUNT ON;
    IF @Month NOT BETWEEN 1 AND 12
        THROW 50012, N'Month must be between 1 and 12.', 1;

    SELECT TOP 1
        e.EmployeeCode, e.FullName, d.Name AS Department, pos.Title AS Position,
        p.PeriodStart, p.PeriodEnd, p.BasicSalary, p.Allowance, p.Bonus, p.OvertimePay,
        p.Tax, p.Deduction, p.NetSalary, p.Status
    FROM dbo.Payroll p
    JOIN dbo.Employees e ON e.Id = p.EmployeeId
    JOIN dbo.Departments d ON d.Id = e.DepartmentId
    JOIN dbo.Positions pos ON pos.Id = e.PositionId
    WHERE e.EmployeeCode = @EmployeeCode
      AND YEAR(p.PeriodStart) = @Year AND MONTH(p.PeriodStart) = @Month
    ORDER BY p.Id DESC;
END
GO

-- Leave balance per type for one employee and year (defaults unless HR set an entitlement).
CREATE OR ALTER PROCEDURE dbo.usp_GetLeaveBalance
    @EmployeeId INT,
    @Year INT
AS
BEGIN
    SET NOCOUNT ON;
    ;WITH Defaults AS (
        SELECT * FROM (VALUES (N'Annual leave', 18.0), (N'Sick leave', 10.0), (N'Maternity leave', 90.0), (N'Emergency leave', 3.0))
            v(LeaveType, EntitledDays)
    ), Requests AS (
        SELECT l.LeaveType, l.Status,
               CASE WHEN l.IsHalfDay = 1 THEN 0.5 ELSE DATEDIFF(DAY, l.StartDate, l.EndDate) + 1 END AS Days
        FROM dbo.LeaveRequests l
        WHERE l.EmployeeId = @EmployeeId AND YEAR(l.StartDate) = @Year
    )
    SELECT d.LeaveType,
           CAST(COALESCE(b.EntitledDays, d.EntitledDays) AS DECIMAL(6, 1)) AS EntitledDays,
           CAST(ISNULL(SUM(CASE WHEN r.Status = N'Approved' THEN r.Days END), 0) AS DECIMAL(6, 1)) AS UsedDays,
           CAST(ISNULL(SUM(CASE WHEN r.Status IN (N'Pending', N'ManagerApproved') THEN r.Days END), 0) AS DECIMAL(6, 1)) AS PendingDays
    FROM Defaults d
    LEFT JOIN dbo.LeaveBalances b ON b.EmployeeId = @EmployeeId AND b.[Year] = @Year AND b.LeaveType = d.LeaveType
    LEFT JOIN Requests r ON r.LeaveType = d.LeaveType
    GROUP BY d.LeaveType, b.EntitledDays, d.EntitledDays
    ORDER BY d.LeaveType;
END
GO

-- Refresh-token rotation (OAuth2 best practice). One use per token; using an already-rotated token
-- again means it was stolen, so the whole sign-in family is revoked.
-- Result: ok | invalid | expired | revoked | reuse-detected
CREATE OR ALTER PROCEDURE dbo.usp_RotateRefreshToken
    @TokenHash CHAR(64),
    @NewTokenHash CHAR(64),
    @NewExpiresAt DATETIME2,
    @UserAgent NVARCHAR(400) = NULL,
    @IpAddress NVARCHAR(64) = NULL,
    @DeviceName NVARCHAR(160) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @Now DATETIME2 = SYSUTCDATETIME();
    DECLARE @Id BIGINT, @UserId INT, @FamilyId UNIQUEIDENTIFIER, @ExpiresAt DATETIME2,
            @RevokedAt DATETIME2, @RevokedReason NVARCHAR(40), @NewId BIGINT;

    BEGIN TRY
    BEGIN TRANSACTION;

    SELECT @Id = Id, @UserId = UserId, @FamilyId = FamilyId, @ExpiresAt = ExpiresAt,
           @RevokedAt = RevokedAt, @RevokedReason = RevokedReason
    FROM dbo.RefreshTokens WITH (UPDLOCK, ROWLOCK)
    WHERE TokenHash = @TokenHash;

    IF @Id IS NULL
    BEGIN
        COMMIT TRANSACTION;
        SELECT N'invalid' AS Result, CAST(NULL AS INT) AS UserId, CAST(NULL AS UNIQUEIDENTIFIER) AS FamilyId;
        RETURN;
    END

    IF @RevokedAt IS NOT NULL
    BEGIN
        IF @RevokedReason = N'rotated'
        BEGIN
            UPDATE dbo.RefreshTokens
            SET RevokedAt = @Now, RevokedReason = N'reuse-detected'
            WHERE FamilyId = @FamilyId AND RevokedAt IS NULL;
            COMMIT TRANSACTION;
            SELECT N'reuse-detected' AS Result, @UserId AS UserId, @FamilyId AS FamilyId;
            RETURN;
        END
        COMMIT TRANSACTION;
        SELECT N'revoked' AS Result, @UserId AS UserId, @FamilyId AS FamilyId;
        RETURN;
    END

    IF @ExpiresAt <= @Now OR NOT EXISTS (SELECT 1 FROM dbo.Users WHERE Id = @UserId AND IsActive = 1)
    BEGIN
        UPDATE dbo.RefreshTokens SET RevokedAt = @Now, RevokedReason = N'expired' WHERE Id = @Id;
        COMMIT TRANSACTION;
        SELECT N'expired' AS Result, @UserId AS UserId, @FamilyId AS FamilyId;
        RETURN;
    END

    INSERT INTO dbo.RefreshTokens (UserId, FamilyId, TokenHash, ExpiresAt, LastUsedAt, UserAgent, IpAddress, DeviceName)
    VALUES (@UserId, @FamilyId, @NewTokenHash, @NewExpiresAt, @Now, @UserAgent, @IpAddress, @DeviceName);
    SET @NewId = SCOPE_IDENTITY();

    UPDATE dbo.RefreshTokens
    SET RevokedAt = @Now, RevokedReason = N'rotated', ReplacedById = @NewId, LastUsedAt = @Now
    WHERE Id = @Id;

    COMMIT TRANSACTION;
    SELECT N'ok' AS Result, @UserId AS UserId, @FamilyId AS FamilyId;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO
