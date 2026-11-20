using System.Runtime.Serialization;
using System.ServiceModel;
using HrManagementSystem.Application;
using HrManagementSystem.Domain;

namespace HrManagementSystem.Api.Soap;

/// <summary>
/// SOAP 1.1/1.2 service for legacy/core-banking style integrations (WSDL at /soap/HrService.asmx?wsdl).
/// Auth: HTTP Basic with an API client's id/secret (or a Bearer client token) that has the "hr.soap" scope.
/// </summary>
[ServiceContract(Namespace = HrSoapNamespaces.Service, Name = "HrService")]
public interface IHrSoapService
{
    [OperationContract]
    EmployeeInfo GetEmployee(string employeeCode);

    [OperationContract]
    PayslipInfo GetPayslip(string employeeCode, int year, int month);

    [OperationContract]
    LeaveBalanceItem[] GetLeaveBalance(string employeeCode, int year);

    [OperationContract]
    AttendanceSummaryItem[] GetAttendanceSummary(DateTime from, DateTime to);
}

public static class HrSoapNamespaces
{
    public const string Service = "http://hr-platform.local/soap/hr/v1";
    public const string Data = "http://hr-platform.local/soap/hr/v1/data";
}

public sealed class HrSoapService(IHrRepository repository, IPlatformRepository platform) : IHrSoapService
{
    public EmployeeInfo GetEmployee(string employeeCode)
    {
        var e = FindEmployee(employeeCode);
        return new EmployeeInfo
        {
            EmployeeCode = e.EmployeeCode,
            FullName = e.FullName,
            Email = e.Email,
            Phone = e.Phone,
            Department = repository.Departments.FirstOrDefault(d => d.Id == e.DepartmentId)?.Name ?? string.Empty,
            Position = repository.Positions.FirstOrDefault(p => p.Id == e.PositionId)?.Title ?? string.Empty,
            Branch = repository.Branches.FirstOrDefault(b => b.Id == e.BranchId)?.Name ?? string.Empty,
            ContractType = e.ContractType,
            JoinDate = e.JoinDate.ToDateTime(TimeOnly.MinValue),
            Status = e.Status.ToString(),
        };
    }

    public PayslipInfo GetPayslip(string employeeCode, int year, int month)
    {
        if (month is < 1 or > 12) throw new FaultException("Month must be between 1 and 12.");
        FindEmployee(employeeCode);
        var p = platform.GetPayslip(employeeCode.Trim(), year, month)
                ?? throw new FaultException($"No payslip for {employeeCode} in {year}-{month:00}.");
        return new PayslipInfo
        {
            EmployeeCode = p.EmployeeCode, FullName = p.FullName, Department = p.Department, Position = p.Position,
            PeriodStart = p.PeriodStart.ToDateTime(TimeOnly.MinValue), PeriodEnd = p.PeriodEnd.ToDateTime(TimeOnly.MinValue),
            BasicSalary = p.BasicSalary, Allowance = p.Allowance, Bonus = p.Bonus, OvertimePay = p.OvertimePay,
            Tax = p.Tax, Deduction = p.Deduction, NetSalary = p.NetSalary, Currency = "USD", Status = p.Status,
        };
    }

    public LeaveBalanceItem[] GetLeaveBalance(string employeeCode, int year)
    {
        var e = FindEmployee(employeeCode);
        return platform.GetLeaveBalance(e.Id, year)
            .Select(b => new LeaveBalanceItem
            {
                LeaveType = b.LeaveType, EntitledDays = b.EntitledDays, UsedDays = b.UsedDays,
                PendingDays = b.PendingDays, RemainingDays = b.RemainingDays,
            })
            .ToArray();
    }

    public AttendanceSummaryItem[] GetAttendanceSummary(DateTime from, DateTime to)
    {
        if (to < from) throw new FaultException("'to' must be on or after 'from'.");
        if ((to - from).TotalDays > 366) throw new FaultException("The range can be at most one year.");
        return platform.GetAttendanceSummary(DateOnly.FromDateTime(from), DateOnly.FromDateTime(to), null)
            .Select(r => new AttendanceSummaryItem
            {
                EmployeeCode = r.EmployeeCode, FullName = r.FullName, Department = r.Department, DaysWorked = r.DaysWorked,
                LateDays = r.LateDays, AbsentDays = r.AbsentDays, OvertimeHours = r.OvertimeHours,
                WorkFromHomeDays = r.WorkFromHomeDays, AverageCheckIn = r.AverageCheckIn ?? string.Empty,
            })
            .ToArray();
    }

    private Employee FindEmployee(string employeeCode) =>
        repository.Employees.FirstOrDefault(e => e.EmployeeCode.Equals((employeeCode ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new FaultException($"Employee '{employeeCode}' was not found.");
}

[DataContract(Namespace = HrSoapNamespaces.Data)]
public sealed class EmployeeInfo
{
    [DataMember(Order = 1)] public string EmployeeCode { get; set; } = string.Empty;
    [DataMember(Order = 2)] public string FullName { get; set; } = string.Empty;
    [DataMember(Order = 3)] public string Email { get; set; } = string.Empty;
    [DataMember(Order = 4)] public string Phone { get; set; } = string.Empty;
    [DataMember(Order = 5)] public string Department { get; set; } = string.Empty;
    [DataMember(Order = 6)] public string Position { get; set; } = string.Empty;
    [DataMember(Order = 7)] public string Branch { get; set; } = string.Empty;
    [DataMember(Order = 8)] public string ContractType { get; set; } = string.Empty;
    [DataMember(Order = 9)] public DateTime JoinDate { get; set; }
    [DataMember(Order = 10)] public string Status { get; set; } = string.Empty;
}

[DataContract(Namespace = HrSoapNamespaces.Data)]
public sealed class PayslipInfo
{
    [DataMember(Order = 1)] public string EmployeeCode { get; set; } = string.Empty;
    [DataMember(Order = 2)] public string FullName { get; set; } = string.Empty;
    [DataMember(Order = 3)] public string Department { get; set; } = string.Empty;
    [DataMember(Order = 4)] public string Position { get; set; } = string.Empty;
    [DataMember(Order = 5)] public DateTime PeriodStart { get; set; }
    [DataMember(Order = 6)] public DateTime PeriodEnd { get; set; }
    [DataMember(Order = 7)] public decimal BasicSalary { get; set; }
    [DataMember(Order = 8)] public decimal Allowance { get; set; }
    [DataMember(Order = 9)] public decimal Bonus { get; set; }
    [DataMember(Order = 10)] public decimal OvertimePay { get; set; }
    [DataMember(Order = 11)] public decimal Tax { get; set; }
    [DataMember(Order = 12)] public decimal Deduction { get; set; }
    [DataMember(Order = 13)] public decimal NetSalary { get; set; }
    [DataMember(Order = 14)] public string Currency { get; set; } = "USD";
    [DataMember(Order = 15)] public string Status { get; set; } = string.Empty;
}

[DataContract(Namespace = HrSoapNamespaces.Data)]
public sealed class LeaveBalanceItem
{
    [DataMember(Order = 1)] public string LeaveType { get; set; } = string.Empty;
    [DataMember(Order = 2)] public decimal EntitledDays { get; set; }
    [DataMember(Order = 3)] public decimal UsedDays { get; set; }
    [DataMember(Order = 4)] public decimal PendingDays { get; set; }
    [DataMember(Order = 5)] public decimal RemainingDays { get; set; }
}

[DataContract(Namespace = HrSoapNamespaces.Data)]
public sealed class AttendanceSummaryItem
{
    [DataMember(Order = 1)] public string EmployeeCode { get; set; } = string.Empty;
    [DataMember(Order = 2)] public string FullName { get; set; } = string.Empty;
    [DataMember(Order = 3)] public string Department { get; set; } = string.Empty;
    [DataMember(Order = 4)] public int DaysWorked { get; set; }
    [DataMember(Order = 5)] public int LateDays { get; set; }
    [DataMember(Order = 6)] public int AbsentDays { get; set; }
    [DataMember(Order = 7)] public decimal OvertimeHours { get; set; }
    [DataMember(Order = 8)] public int WorkFromHomeDays { get; set; }
    [DataMember(Order = 9)] public string AverageCheckIn { get; set; } = string.Empty;
}
