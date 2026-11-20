namespace HrPlatform.Payroll;

public sealed record PayrollCalculationLine(int EmployeeId, decimal BasicSalary, int OvertimeMinutes, int AbsentDays, decimal UnpaidLeaveDays);
public sealed record PayrollCalculationRequest(DateOnly PeriodStart, DateOnly PeriodEnd, IReadOnlyList<PayrollCalculationLine> Lines);
public sealed record PayrollCalculationResult(
    int EmployeeId, decimal BasicSalary, decimal Allowance, decimal Bonus, decimal OvertimePay, decimal Tax, decimal Deduction, decimal NetSalary);
public sealed record PayrollCalculationResponse(string PolicyVersion, IReadOnlyList<PayrollCalculationResult> Results);

/// <summary>Salary rules, configurable per release in appsettings "PayrollPolicy" (versioned so every payslip is traceable).</summary>
public sealed class PayrollPolicy
{
    public string Version { get; set; } = "kh-2026.1";
    public decimal AllowanceRate { get; set; } = 0.10m;
    public decimal OvertimeMultiplier { get; set; } = 1.5m;
    public decimal StandardMonthlyHours { get; set; } = 176m;   // 22 days x 8 h
    public decimal WorkingDaysPerMonth { get; set; } = 22m;
    public decimal TaxRate { get; set; } = 0.05m;
    public decimal DefaultBasicSalary { get; set; } = 500m;
}

public static class PayrollCalculator
{
    public const int MaxLines = 5000;

    public static IReadOnlyList<string> Validate(PayrollCalculationRequest request)
    {
        var errors = new List<string>();
        if (request.PeriodEnd < request.PeriodStart) errors.Add("periodEnd must be on or after periodStart.");
        if (request.Lines is null || request.Lines.Count == 0) errors.Add("lines must contain at least one employee.");
        else
        {
            if (request.Lines.Count > MaxLines) errors.Add($"At most {MaxLines} lines per request.");
            if (request.Lines.Select(l => l.EmployeeId).Distinct().Count() != request.Lines.Count) errors.Add("Each employeeId may appear only once.");
            if (request.Lines.Any(l => l.BasicSalary < 0 || l.OvertimeMinutes < 0 || l.AbsentDays < 0 || l.UnpaidLeaveDays < 0))
                errors.Add("Salary, overtime, absent and unpaid values cannot be negative.");
            if (request.Lines.Any(l => l.OvertimeMinutes > 31 * 24 * 60)) errors.Add("overtimeMinutes is larger than a month.");
        }

        return errors;
    }

    public static PayrollCalculationResult Calculate(PayrollCalculationLine line, PayrollPolicy policy)
    {
        var basic = line.BasicSalary > 0 ? line.BasicSalary : policy.DefaultBasicSalary;
        var allowance = Round(basic * policy.AllowanceRate);
        var overtimePay = Round(basic / policy.StandardMonthlyHours * policy.OvertimeMultiplier * line.OvertimeMinutes / 60m);
        var deductionDays = Math.Min(line.AbsentDays + line.UnpaidLeaveDays, policy.WorkingDaysPerMonth);
        var deduction = Round(basic / policy.WorkingDaysPerMonth * deductionDays);
        var tax = Round(Math.Max(0m, basic + allowance + overtimePay - deduction) * policy.TaxRate);
        var net = basic + allowance + overtimePay - tax - deduction;
        return new PayrollCalculationResult(line.EmployeeId, basic, allowance, 0m, overtimePay, tax, deduction, net);
    }

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
