using HrPlatform.Payroll;

namespace PayrollService.Tests;

public class PayrollCalculatorTests
{
    private static readonly PayrollPolicy Policy = new();

    [Fact]
    public void Calculates_allowance_overtime_deduction_tax_and_net()
    {
        var r = PayrollCalculator.Calculate(new PayrollCalculationLine(5, 1100m, 90, 0, 0m), Policy);
        Assert.Equal(110.00m, r.Allowance);
        Assert.Equal(14.06m, r.OvertimePay);   // 1100/176 = 6.25/h x 1.5 x 1.5 h = 14.0625
        Assert.Equal(0m, r.Deduction);
        Assert.Equal(61.20m, r.Tax);           // 5% of 1224.06 = 61.203
        Assert.Equal(1162.86m, r.NetSalary);
    }

    [Fact]
    public void Deducts_absent_and_unpaid_days_but_never_more_than_a_month()
    {
        var some = PayrollCalculator.Calculate(new PayrollCalculationLine(1, 440m, 0, 2, 1m), Policy);
        Assert.Equal(60m, some.Deduction);     // 440/22 = 20/day x 3

        var all = PayrollCalculator.Calculate(new PayrollCalculationLine(1, 440m, 0, 25, 5m), Policy);
        Assert.Equal(440m, all.Deduction);     // capped at 22 days
        Assert.True(all.Tax >= 0);
    }

    [Fact]
    public void Missing_salary_uses_policy_default() =>
        Assert.Equal(500m, PayrollCalculator.Calculate(new PayrollCalculationLine(1, 0m, 0, 0, 0m), Policy).BasicSalary);

    [Fact]
    public void Policy_is_configurable()
    {
        var policy = new PayrollPolicy { AllowanceRate = 0m, TaxRate = 0.10m };
        var r = PayrollCalculator.Calculate(new PayrollCalculationLine(1, 1000m, 0, 0, 0m), policy);
        Assert.Equal(0m, r.Allowance);
        Assert.Equal(100m, r.Tax);
        Assert.Equal(900m, r.NetSalary);
    }

    [Fact]
    public void Validation_reports_every_problem()
    {
        var errors = PayrollCalculator.Validate(new PayrollCalculationRequest(
            new DateOnly(2026, 11, 30), new DateOnly(2026, 11, 1),
            [new PayrollCalculationLine(1, -5m, 0, 0, 0m), new PayrollCalculationLine(1, 100m, 0, 0, 0m)]));
        Assert.Contains(errors, e => e.Contains("periodEnd"));
        Assert.Contains(errors, e => e.Contains("only once"));
        Assert.Contains(errors, e => e.Contains("negative"));
    }

    [Fact]
    public void Valid_request_has_no_errors() =>
        Assert.Empty(PayrollCalculator.Validate(new PayrollCalculationRequest(
            new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), [new PayrollCalculationLine(1, 500m, 60, 0, 0m)])));
}
