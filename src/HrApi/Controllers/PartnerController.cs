using HrManagementSystem.Application;
using HrManagementSystem.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HrManagementSystem.Api.Controllers;

/// <summary>
/// Versioned REST API for other systems (other bank applications, the Notification service).
/// Callers authenticate as an OAuth2 client (Bearer token from /connect/token) or with HTTP Basic client credentials,
/// need the matching scope, and must send a User-Agent identifying their system.
/// </summary>
[ApiController]
[Route("api/partner/v1")]
[Produces("application/json")]
public sealed class PartnerController(IHrRepository repository, IPlatformRepository platform) : ControllerBase
{
    public sealed record PartnerEmployee(
        int Id, string EmployeeCode, string FullName, string Email, string Department, string Position,
        string Branch, int? ManagerId, string? ManagerEmail, string Status);

    /// <summary>Employee directory (active staff by default).</summary>
    [HttpGet("employees")]
    [Authorize(Policy = AuthPolicies.EmployeesRead)]
    public IActionResult Employees([FromQuery] string? department, [FromQuery] bool includeInactive = false)
    {
        var rows = repository.Employees
            .Where(e => includeInactive || e.Status == EmployeeStatus.Active)
            .Select(ToPartner)
            .Where(e => string.IsNullOrWhiteSpace(department) || e.Department.Equals(department.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.EmployeeCode);
        return Ok(rows);
    }

    /// <summary>One employee by id.</summary>
    [HttpGet("employees/{id:int}")]
    [Authorize(Policy = AuthPolicies.EmployeesRead)]
    public IActionResult Employee(int id)
    {
        var employee = repository.Employees.FirstOrDefault(e => e.Id == id);
        return employee is null ? NotFound(new { message = "Employee not found." }) : Ok(ToPartner(employee));
    }

    /// <summary>A payslip (from dbo.usp_GetPayslip).</summary>
    [HttpGet("payslips/{employeeCode}/{year:int}/{month:int}")]
    [Authorize(Policy = AuthPolicies.PayrollRead)]
    public IActionResult Payslip(string employeeCode, int year, int month)
    {
        if (month is < 1 or > 12) return BadRequest(new { message = "Month must be between 1 and 12." });
        var payslip = platform.GetPayslip(employeeCode, year, month);
        return payslip is null ? NotFound(new { message = "No payslip for that employee and month." }) : Ok(payslip);
    }

    private PartnerEmployee ToPartner(Employee e)
    {
        var manager = e.ManagerId is null ? null : repository.Employees.FirstOrDefault(m => m.Id == e.ManagerId);
        return new PartnerEmployee(
            e.Id, e.EmployeeCode, e.FullName, e.Email,
            repository.Departments.FirstOrDefault(d => d.Id == e.DepartmentId)?.Name ?? string.Empty,
            repository.Positions.FirstOrDefault(p => p.Id == e.PositionId)?.Title ?? string.Empty,
            repository.Branches.FirstOrDefault(b => b.Id == e.BranchId)?.Name ?? string.Empty,
            e.ManagerId, manager?.Email, e.Status.ToString());
    }
}

/// <summary>Reports computed by T-SQL stored procedures.</summary>
[ApiController]
[Route("api/reports")]
[Produces("application/json")]
public sealed class ReportsController(IPlatformRepository platform, IBusinessClock clock) : ControllerBase
{
    /// <summary>Attendance summary per employee (dbo.usp_GetAttendanceSummary): days worked, late, absent, overtime, WFH, average check-in.</summary>
    [HttpGet("attendance-summary")]
    public IActionResult AttendanceSummary([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] int? departmentId)
    {
        var user = ControllerResult.RequireUser(this);
        if (user is null) return ControllerResult.UnauthorizedResult(this);
        if (!AuthorizationRules.Can(user, "attendance.read")) return ControllerResult.Forbidden(this);

        var end = to ?? clock.Today;
        var start = from ?? new DateOnly(end.Year, end.Month, 1);
        if (end < start) return BadRequest(new { message = "\"to\" must be on or after \"from\"." });
        if (end.DayNumber - start.DayNumber > 366) return BadRequest(new { message = "The range can be at most one year." });
        return Ok(new { from = start, to = end, rows = platform.GetAttendanceSummary(start, end, departmentId) });
    }
}

public static class AuthPolicies
{
    public const string EmployeesRead = "scope:hr.employees.read";
    public const string PayrollRead = "scope:hr.payroll.read";
    public const string Soap = "scope:hr.soap";
}
