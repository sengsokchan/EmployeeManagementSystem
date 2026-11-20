using HrManagementSystem.Domain;

namespace HrManagementSystem.Application.Services;

public sealed class DashboardService(IHrRepository repository, IBusinessClock clock) : IDashboardService
{
    public DashboardView GetDashboard(UserContext user)
    {
        // Payroll totals and the audit trail are HR data; staff without those permissions get zeros/empty.
        var canSeePayroll = AuthorizationRules.Can(user, "payroll.read");
        var canSeeAudit = AuthorizationRules.Can(user, "employees.write");

        var today = clock.Today;
        var attendanceToday = repository.Attendance.Where(a => a.WorkDate == today).ToList();
        var leaveToday = repository.LeaveRequests
            .Where(l =>
                (l.Status is LeaveStatus.Approved or LeaveStatus.ManagerApproved) &&
                l.StartDate <= today &&
                l.EndDate >= today)
            .ToList();

        return new DashboardView(
            repository.Employees.Count(e => e.Status == EmployeeStatus.Active),
            attendanceToday.Count,
            attendanceToday.Count(a => a.Status == AttendanceStatus.Late),
            leaveToday.Select(l => l.EmployeeId).Distinct().Count(),
            repository.LeaveRequests.Count(l =>
                l.Status is LeaveStatus.Pending or LeaveStatus.ManagerApproved),
            canSeePayroll
                ? repository.PayrollRuns
                    .Where(p => p.Status is PayrollStatus.Approved or PayrollStatus.Draft)
                    .Sum(p => p.NetSalary)
                : 0m,
            canSeeAudit
                ? repository.AuditLogs.OrderByDescending(a => a.CreatedAt).Take(20).ToList()
                : []);
    }
}
