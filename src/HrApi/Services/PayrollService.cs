using HrManagementSystem.Domain;

namespace HrManagementSystem.Application.Services;

public sealed class PayrollService(
    IHrRepository repository,
    IPlatformRepository platform,
    IPayrollCalculator calculator,
    IEventPublisher events) : IPayrollService
{

    public PagedResult<PayrollView> GetPayroll(UserContext user, ListQuery query)
    {
        IEnumerable<PayrollRun> source = repository.PayrollRuns;
        if (!AuthorizationRules.Can(user, "payroll.read"))
        {
            if (user.EmployeeId is null) throw new UnauthorizedAccessException();
            source = source.Where(p => p.EmployeeId == user.EmployeeId);
        }

        var views = source.Select(payroll => payroll.ToPayrollView(repository));
        var search = query.Search?.Trim() ?? string.Empty;
        var status = query.Status?.Trim() ?? string.Empty;

        return Paging.Apply(views, query, item =>
        {
            if (!string.IsNullOrWhiteSpace(status) &&
                !string.Equals(item.Status.ToString(), status, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(search)) return true;
            return item.EmployeeName.Contains(search, StringComparison.OrdinalIgnoreCase);
        });
    }

    public async Task<PayrollGenerateResult> GeneratePayrollAsync(
        PayrollGenerateRequest request, UserContext user, CancellationToken cancellationToken = default)
    {
        if (!AuthorizationRules.Can(user, "payroll.write") && !AuthorizationRules.Can(user, "employees.write"))
        {
            throw new UnauthorizedAccessException();
        }

        if (request.PeriodEnd < request.PeriodStart)
        {
            throw new ArgumentException("Period end must be on or after period start.");
        }

        // Inputs come from the dbo.usp_GetPayrollInputs stored procedure (overtime, absences, unpaid leave);
        // older databases without it fall back to overtime only, as before.
        var inputs = platform.StoredProceduresAvailable
            ? platform.GetPayrollInputs(request.PeriodStart, request.PeriodEnd)
            : LegacyInputs(request);

        var pending = inputs.Where(i => !i.AlreadyGenerated).ToList();
        var skipped = inputs.Count - pending.Count;
        var created = new List<PayrollView>();
        var policy = "-";

        if (pending.Count > 0)
        {
            var calculation = await calculator.CalculateAsync(
                new PayrollCalculationRequest(
                    request.PeriodStart,
                    request.PeriodEnd,
                    pending.Select(i => new PayrollCalculationLine(i.EmployeeId, i.BasicSalary, i.OvertimeMinutes, i.AbsentDays, i.UnpaidLeaveDays)).ToList()),
                cancellationToken);
            policy = calculation.PolicyVersion;

            foreach (var line in calculation.Results)
            {
                if (pending.All(i => i.EmployeeId != line.EmployeeId)) continue;   // never trust a downstream to add people
                var run = repository.CreatePayrollRun(new PayrollRun(
                    0, line.EmployeeId, request.PeriodStart, request.PeriodEnd,
                    line.BasicSalary, line.Allowance, line.Bonus, line.Tax, line.Deduction, line.OvertimePay,
                    PayrollStatus.Draft));
                created.Add(run.ToPayrollView(repository));
            }
        }

        repository.AddAudit(
            user.UserId,
            "Generated payroll",
            "Payroll",
            $"{request.PeriodStart:yyyy-MM-dd}_{request.PeriodEnd:yyyy-MM-dd}",
            $"Created {created.Count}, skipped {skipped} (calculator: {calculator.Mode}, policy {policy})");

        return new PayrollGenerateResult(created.Count, skipped, created);
    }

    private List<PayrollInput> LegacyInputs(PayrollGenerateRequest request) => repository.Employees
        .Where(e => e.Status == EmployeeStatus.Active)
        .OrderBy(e => e.Id)
        .Select(e => new PayrollInput(
            e.Id, e.EmployeeCode, e.FullName, e.BasicSalary,
            repository.Attendance
                .Where(a => a.EmployeeId == e.Id && a.WorkDate >= request.PeriodStart && a.WorkDate <= request.PeriodEnd)
                .Sum(a => a.OvertimeMinutes),
            0, 0m,
            repository.PayrollRuns.Any(p => p.EmployeeId == e.Id && p.PeriodStart == request.PeriodStart && p.PeriodEnd == request.PeriodEnd)))
        .ToList();

    public PayrollView? UpdatePayrollStatus(int id, PayrollStatusUpdateRequest request, UserContext user)
    {
        if (!AuthorizationRules.Can(user, "payroll.write") && !AuthorizationRules.Can(user, "employees.write"))
        {
            throw new UnauthorizedAccessException();
        }

        var payroll = repository.PayrollRuns.FirstOrDefault(p => p.Id == id);
        if (payroll is null) return null;

        if (!Enum.TryParse<PayrollStatus>(request.Status.Trim(), true, out var next))
        {
            throw new ArgumentException("Status must be Draft, Approved, or Paid.");
        }

        var allowed = (payroll.Status, next) switch
        {
            (PayrollStatus.Draft, PayrollStatus.Approved) => true,
            (PayrollStatus.Approved, PayrollStatus.Paid) => true,
            (PayrollStatus.Draft, PayrollStatus.Paid) => true, // allow direct pay for small teams
            _ => false
        };

        if (!allowed)
        {
            throw new InvalidOperationException($"Cannot change payroll from {payroll.Status} to {next}.");
        }

        var updated = repository.UpdatePayrollStatus(id, next);
        if (updated is null) return null;

        repository.AddAudit(user.UserId, next.ToString(), "Payroll", id.ToString(), $"{updated.EmployeeId} {updated.PeriodStart:yyyy-MM}");
        if (next == PayrollStatus.Paid)
        {
            events.Publish(Infrastructure.Messaging.HrEvents.PayrollPaid, new
            {
                payrollId = updated.Id,
                employeeId = updated.EmployeeId,
                periodStart = updated.PeriodStart,
                periodEnd = updated.PeriodEnd,
                netSalary = updated.NetSalary,
                currency = "USD",
            });
        }
        return updated.ToPayrollView(repository);
    }
}
