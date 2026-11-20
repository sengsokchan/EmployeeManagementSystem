using HrManagementSystem.Domain;

namespace HrManagementSystem.Application.Services;

public sealed class LeaveService(IHrRepository repository, IBusinessClock clock, IEventPublisher events) : ILeaveService
{
    public PagedResult<LeaveView> GetLeaveRequests(UserContext user, ListQuery query)
    {
        var requests = AuthorizationRules.Can(user, "leave.read") || AuthorizationRules.Can(user, "employees.read")
            ? repository.LeaveRequests
            : repository.LeaveRequests.Where(l => l.EmployeeId == user.EmployeeId).ToList();

        var views = requests.Select(request => request.ToLeaveView(repository));
        var search = query.Search?.Trim() ?? string.Empty;
        var status = query.Status?.Trim() ?? string.Empty;

        return Paging.Apply(views, query, item =>
        {
            if (query.From is not null && item.StartDate < query.From.Value) return false;
            if (query.To is not null && item.EndDate > query.To.Value) return false;
            if (!string.IsNullOrWhiteSpace(status) &&
                !string.Equals(item.Status.ToString(), status, StringComparison.OrdinalIgnoreCase) &&
                !(status.Equals("Pending", StringComparison.OrdinalIgnoreCase) &&
                  (item.Status == LeaveStatus.Pending || item.Status == LeaveStatus.ManagerApproved)))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(search)) return true;
            var haystack = $"{item.EmployeeName} {item.LeaveType} {item.Reason}";
            return haystack.Contains(search, StringComparison.OrdinalIgnoreCase);
        });
    }

    public LeaveView CreateLeaveRequest(LeaveCreateRequest request, UserContext user)
    {
        var employeeId = request.EmployeeId ?? user.EmployeeId;
        if (employeeId is null) throw new InvalidOperationException("No employee is linked to this leave request.");
        if (request.EmployeeId is not null && request.EmployeeId != user.EmployeeId && !AuthorizationRules.Can(user, "leave.write"))
        {
            throw new UnauthorizedAccessException();
        }

        var days = LeaveCalculator.CalculateDays(request.StartDate, request.EndDate, request.IsHalfDay);
        EnsureBalanceAvailable(employeeId.Value, request.LeaveType, request.StartDate.Year, days, excludeRequestId: null);

        var leave = repository.CreateLeaveRequest(employeeId.Value, request);
        repository.AddAudit(user.UserId, "Created", "LeaveRequest", leave.Id.ToString(), $"{leave.LeaveType} ({days} day(s))");

        var requester = repository.Employees.FirstOrDefault(e => e.Id == leave.EmployeeId);
        events.Publish(Infrastructure.Messaging.HrEvents.LeaveRequested, new
        {
            leaveId = leave.Id,
            employeeId = leave.EmployeeId,
            employeeName = requester?.FullName,
            leaveType = leave.LeaveType,
            startDate = leave.StartDate,
            endDate = leave.EndDate,
            days,
            reason = leave.Reason,
            approverEmployeeIds = requester?.ManagerId is { } managerId ? new[] { managerId } : HrAdminEmployeeIds(),
        });
        return leave.ToLeaveView(repository);
    }

    public LeaveView? DecideLeave(int id, LeaveDecisionRequest request, UserContext user)
    {
        var leave = repository.LeaveRequests.FirstOrDefault(l => l.Id == id);
        if (leave is null) return null;

        var decisionText = (request.Decision ?? string.Empty).Trim();
        var approve = decisionText.Equals("approve", StringComparison.OrdinalIgnoreCase);
        if (!approve && !decisionText.Equals("reject", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Decision must be 'approve' or 'reject'.");
        }

        if (leave.Status is not (LeaveStatus.Pending or LeaveStatus.ManagerApproved))
        {
            throw new InvalidOperationException($"This leave request is already {leave.Status} and cannot be decided again.");
        }

        // Nobody approves or rejects their own leave.
        if (user.EmployeeId is not null && leave.EmployeeId == user.EmployeeId)
        {
            throw new UnauthorizedAccessException();
        }

        var decision = approve ? LeaveStatus.Approved : LeaveStatus.Rejected;

        if (user.Role == "Manager" && leave.Status == LeaveStatus.Pending)
        {
            if (!AuthorizationRules.Can(user, "leave.approve.manager")) throw new UnauthorizedAccessException();

            // A manager may only decide for staff that report to them (or staff with no manager set).
            var employee = repository.Employees.FirstOrDefault(e => e.Id == leave.EmployeeId);
            if (employee?.ManagerId is not null && employee.ManagerId != user.EmployeeId)
            {
                throw new UnauthorizedAccessException();
            }

            decision = approve ? LeaveStatus.ManagerApproved : LeaveStatus.Rejected;
        }
        else if (!AuthorizationRules.Can(user, "leave.approve.hr"))
        {
            throw new UnauthorizedAccessException();
        }

        if (decision == LeaveStatus.Approved)
        {
            var days = LeaveCalculator.CalculateDays(leave.StartDate, leave.EndDate, leave.IsHalfDay);
            EnsureBalanceAvailable(leave.EmployeeId, leave.LeaveType, leave.StartDate.Year, days, excludeRequestId: leave.Id);
        }

        var updated = (repository as ILeaveDecisionRepository)?.UpdateLeaveDecision(id, leave.Status, decision, request.Comment, user.Role);
        if (updated is null) throw new InvalidOperationException("Leave decision storage is not available.");
        repository.AddAudit(user.UserId, decision.ToString(), "LeaveRequest", id.ToString(), request.Comment ?? string.Empty);

        events.Publish(Infrastructure.Messaging.HrEvents.LeaveDecided, new
        {
            leaveId = updated.Id,
            employeeId = updated.EmployeeId,
            employeeName = repository.Employees.FirstOrDefault(e => e.Id == updated.EmployeeId)?.FullName,
            leaveType = updated.LeaveType,
            startDate = updated.StartDate,
            endDate = updated.EndDate,
            status = updated.Status.ToString(),
            comment = request.Comment,
            decidedByRole = user.Role,
            approverEmployeeIds = updated.Status == LeaveStatus.ManagerApproved ? HrAdminEmployeeIds() : Array.Empty<int>(),
        });
        return updated.ToLeaveView(repository);
    }

    private int[] HrAdminEmployeeIds()
    {
        var hrRoleIds = repository.Roles.Where(r => r.Name.Equals("HR Admin", StringComparison.OrdinalIgnoreCase)).Select(r => r.Id).ToHashSet();
        return repository.Users
            .Where(u => u.IsActive && u.EmployeeId is not null && hrRoleIds.Contains(u.RoleId))
            .Select(u => u.EmployeeId!.Value)
            .Distinct()
            .ToArray();
    }

    public IReadOnlyList<LeaveBalanceView> GetLeaveBalances(UserContext user, int? employeeId, int? year)
    {
        var targetEmployeeId = employeeId ?? user.EmployeeId
            ?? throw new InvalidOperationException("Employee is required to view leave balances.");

        if (targetEmployeeId != user.EmployeeId &&
            !AuthorizationRules.Can(user, "leave.read") &&
            !AuthorizationRules.Can(user, "leave.write") &&
            !AuthorizationRules.Can(user, "employees.read"))
        {
            throw new UnauthorizedAccessException();
        }

        var targetYear = year ?? clock.Today.Year;
        repository.EnsureDefaultLeaveBalances(targetEmployeeId, targetYear);
        return BuildBalanceViews(targetEmployeeId, targetYear);
    }

    public LeaveBalanceView UpsertLeaveBalance(LeaveBalanceUpsertRequest request, UserContext user)
    {
        if (!AuthorizationRules.Can(user, "leave.write") && !AuthorizationRules.Can(user, "employees.write"))
        {
            throw new UnauthorizedAccessException();
        }

        var leaveType = request.LeaveType.Trim();
        if (!LeaveCalculator.TracksBalance(leaveType))
        {
            throw new ArgumentException("This leave type does not use a balance entitlement.");
        }

        if (request.Year < 2000 || request.Year > 2100)
        {
            throw new ArgumentException("Year is invalid.");
        }

        if (request.EntitledDays < 0 || request.EntitledDays > 366)
        {
            throw new ArgumentException("Entitled days must be between 0 and 366.");
        }

        if (repository.Employees.All(e => e.Id != request.EmployeeId))
        {
            throw new KeyNotFoundException("Employee not found.");
        }

        repository.UpsertLeaveBalance(request.EmployeeId, leaveType, request.Year, request.EntitledDays);
        repository.AddAudit(
            user.UserId,
            "Updated leave balance",
            "LeaveBalance",
            $"{request.EmployeeId}:{leaveType}:{request.Year}",
            $"{request.EntitledDays} entitled day(s)");

        return BuildBalanceViews(request.EmployeeId, request.Year)
            .First(b => b.LeaveType.Equals(leaveType, StringComparison.OrdinalIgnoreCase));
    }

    private IReadOnlyList<LeaveBalanceView> BuildBalanceViews(int employeeId, int year)
    {
        var employee = repository.Employees.FirstOrDefault(e => e.Id == employeeId)
            ?? throw new KeyNotFoundException("Employee not found.");

        var rows = repository.GetLeaveBalanceRows(employeeId, year);
        var usage = repository.LeaveRequests
            .Where(l => l.EmployeeId == employeeId && l.StartDate.Year == year)
            .Where(l => LeaveCalculator.TracksBalance(l.LeaveType))
            .GroupBy(l => l.LeaveType, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (
                    Used: g.Where(l => l.Status == LeaveStatus.Approved)
                        .Sum(l => LeaveCalculator.DisplayDays(l.StartDate, l.EndDate, l.IsHalfDay)),
                    Pending: g.Where(l => l.Status is LeaveStatus.Pending or LeaveStatus.ManagerApproved)
                        .Sum(l => LeaveCalculator.DisplayDays(l.StartDate, l.EndDate, l.IsHalfDay))),
                StringComparer.OrdinalIgnoreCase);

        return rows
            .OrderBy(r => r.LeaveType)
            .Select(row =>
            {
                usage.TryGetValue(row.LeaveType, out var counts);
                var used = counts.Used;
                var pending = counts.Pending;
                var remaining = row.EntitledDays - used - pending;
                return new LeaveBalanceView(
                    employeeId,
                    employee.FullName,
                    row.LeaveType,
                    year,
                    row.EntitledDays,
                    used,
                    pending,
                    remaining);
            })
            .ToList();
    }

    private void EnsureBalanceAvailable(int employeeId, string leaveType, int year, decimal requestedDays, int? excludeRequestId)
    {
        if (!LeaveCalculator.TracksBalance(leaveType)) return;

        repository.EnsureDefaultLeaveBalances(employeeId, year);
        var balance = BuildBalanceViews(employeeId, year)
            .FirstOrDefault(b => b.LeaveType.Equals(leaveType, StringComparison.OrdinalIgnoreCase));

        if (balance is null)
        {
            throw new InvalidOperationException($"No leave balance is configured for {leaveType}.");
        }

        var available = balance.RemainingDays;
        if (excludeRequestId is not null)
        {
            var existing = repository.LeaveRequests.FirstOrDefault(l => l.Id == excludeRequestId);
            if (existing is not null &&
                (existing.Status == LeaveStatus.Pending || existing.Status == LeaveStatus.ManagerApproved) &&
                existing.LeaveType.Equals(leaveType, StringComparison.OrdinalIgnoreCase) &&
                existing.StartDate.Year == year)
            {
                available += LeaveCalculator.DisplayDays(existing.StartDate, existing.EndDate, existing.IsHalfDay);
            }
        }

        if (requestedDays > available)
        {
            throw new InvalidOperationException(
                $"Not enough {leaveType} balance. Requested {requestedDays} day(s), remaining {available} day(s).");
        }
    }
}

public interface ILeaveDecisionRepository
{
    /// <summary>Applies a decision only if the request is still in <paramref name="expected"/> (dbo.usp_DecideLeave).</summary>
    LeaveRequest? UpdateLeaveDecision(int id, LeaveStatus expected, LeaveStatus status, string? comment, string actorRole);
}
