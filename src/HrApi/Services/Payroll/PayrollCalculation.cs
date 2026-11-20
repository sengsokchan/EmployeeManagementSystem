using System.Net.Http.Headers;
using System.Net.Http.Json;
using HrManagementSystem.Application;
using HrManagementSystem.Infrastructure.Security;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace HrManagementSystem.Application.Services;

public sealed record PayrollCalculationLine(int EmployeeId, decimal BasicSalary, int OvertimeMinutes, int AbsentDays, decimal UnpaidLeaveDays);
public sealed record PayrollCalculationRequest(DateOnly PeriodStart, DateOnly PeriodEnd, IReadOnlyList<PayrollCalculationLine> Lines);
public sealed record PayrollCalculationResult(
    int EmployeeId, decimal BasicSalary, decimal Allowance, decimal Bonus, decimal OvertimePay, decimal Tax, decimal Deduction, decimal NetSalary);
public sealed record PayrollCalculationResponse(string PolicyVersion, IReadOnlyList<PayrollCalculationResult> Results);

/// <summary>Computes salary lines. Remote = the Payroll microservice; Local = same policy in-process (single-service deployments).</summary>
public interface IPayrollCalculator
{
    string Mode { get; }
    Task<PayrollCalculationResponse> CalculateAsync(PayrollCalculationRequest request, CancellationToken cancellationToken);
}

/// <summary>A required downstream service is unavailable; mapped to HTTP 503.</summary>
public sealed class DownstreamUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// In-process payroll policy, identical to the Payroll service's default "kh-2026.1" policy:
/// allowance 10% of basic, overtime 1.5x hourly (basic / 176 h), deduction basic / 22 per absent or unpaid day,
/// tax 5% of (gross - deductions).
/// </summary>
public sealed class LocalPayrollCalculator : IPayrollCalculator
{
    public string Mode => "local";

    public Task<PayrollCalculationResponse> CalculateAsync(PayrollCalculationRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new PayrollCalculationResponse("kh-2026.1-local", request.Lines.Select(Calculate).ToList()));

    public static PayrollCalculationResult Calculate(PayrollCalculationLine line)
    {
        var basic = line.BasicSalary > 0 ? line.BasicSalary : 500m;
        var allowance = Math.Round(basic * 0.10m, 2);
        var overtime = Math.Round(basic / 176m * 1.5m * line.OvertimeMinutes / 60m, 2);
        var deduction = Math.Round(basic / 22m * (line.AbsentDays + line.UnpaidLeaveDays), 2);
        var tax = Math.Round(Math.Max(0, basic + allowance + overtime - deduction) * 0.05m, 2);
        return new PayrollCalculationResult(line.EmployeeId, basic, allowance, 0m, overtime, tax, deduction,
            basic + allowance + overtime - tax - deduction);
    }
}

/// <summary>
/// Calls the Payroll service (POST /api/v1/payroll/calculate) with an OAuth2 client token for "hr-api"
/// (scope payroll.calculate). Retries, timeouts and a circuit breaker come from the standard resilience handler.
/// </summary>
public sealed class RemotePayrollCalculator(HttpClient http, JwtTokenService tokens, ILogger<RemotePayrollCalculator> logger) : IPayrollCalculator
{
    public string Mode => "payroll-service";

    public async Task<PayrollCalculationResponse> CalculateAsync(PayrollCalculationRequest request, CancellationToken cancellationToken)
    {
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "api/v1/payroll/calculate") { Content = JsonContent.Create(request) };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.CreateClientToken("hr-api", ["payroll.calculate"]));
            using var response = await http.SendAsync(message, cancellationToken);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<PayrollCalculationResponse>(cancellationToken)
                   ?? throw new DownstreamUnavailableException("The Payroll service returned an empty response.");
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutRejectedException or BrokenCircuitException or TaskCanceledException
                                              && !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Payroll service call failed");
            throw new DownstreamUnavailableException(
                "The Payroll service is unavailable right now. No payroll was created; please try again in a minute.", exception);
        }
    }
}
