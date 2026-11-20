using System.Text.Json;
using HrPlatform.Notifications;

namespace NotificationService.Tests;

public class MessageComposerTests
{
    private static IReadOnlyList<Draft> Compose(string type, object payload) =>
        MessageComposer.Compose(type, JsonSerializer.SerializeToElement(payload));

    [Fact]
    public void Leave_request_notifies_every_approver_once()
    {
        var drafts = Compose("leave.requested", new
        {
            leaveId = 1, employeeId = 9, employeeName = "Mao Samnang", leaveType = "Annual leave",
            startDate = "2026-11-26", endDate = "2026-11-28", days = 3, reason = "Visiting parents",
            approverEmployeeIds = new[] { 2, 2 },
        });
        var draft = Assert.Single(drafts);
        Assert.Equal(2, draft.EmployeeId);
        Assert.Contains("Mao Samnang", draft.Title);
        Assert.Contains("26 Nov 2026", draft.Body);
        Assert.Contains("សំណើសុំច្បាប់", draft.Body);   // Khmer line included
    }

    [Fact]
    public void Manager_approval_tells_employee_and_hr()
    {
        var drafts = Compose("leave.decided", new
        {
            employeeId = 9, employeeName = "Mao Samnang", leaveType = "Annual leave", startDate = "2026-11-26",
            endDate = "2026-11-28", status = "ManagerApproved", comment = "OK", approverEmployeeIds = new[] { 1 },
        });
        Assert.Equal(2, drafts.Count);
        Assert.Contains(drafts, d => d.EmployeeId == 9 && d.Body.Contains("waiting for HR"));
        Assert.Contains(drafts, d => d.EmployeeId == 1 && d.Title.Contains("HR approval"));
    }

    [Theory]
    [InlineData("Approved", "approved")]
    [InlineData("Rejected", "rejected")]
    public void Final_decision_goes_to_employee(string status, string word)
    {
        var draft = Assert.Single(Compose("leave.decided", new
        {
            employeeId = 4, leaveType = "Sick leave", startDate = "2026-11-24", endDate = "2026-11-24", status, comment = (string?)null,
        }));
        Assert.Equal(4, draft.EmployeeId);
        Assert.Contains(word, draft.Body);
        Assert.DoesNotContain("Comment:", draft.Body);
    }

    [Fact]
    public void Salary_paid_shows_month_and_amount()
    {
        var draft = Assert.Single(Compose("payroll.paid", new { employeeId = 3, periodStart = "2026-10-01", netSalary = 807.54m, currency = "USD" }));
        Assert.Contains("October 2026", draft.Title);
        Assert.Contains("USD 807.54", draft.Body);
    }

    [Fact]
    public void Welcome_message_never_contains_a_password()
    {
        var draft = Assert.Single(Compose("employee.created", new { employeeId = 30, fullName = "New Person", loginEmail = "new.person@hr.local" }));
        Assert.Contains("temporary password in person", draft.Body);
    }

    [Fact]
    public void Unknown_events_produce_nothing() => Assert.Empty(Compose("something.else", new { employeeId = 1 }));
}
