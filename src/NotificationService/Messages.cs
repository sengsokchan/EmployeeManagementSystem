using System.Globalization;
using System.Text.Json;

namespace HrPlatform.Notifications;

public sealed record EmployeeContact(int Id, string EmployeeCode, string FullName, string Email, int? ManagerId, string Status);

/// <summary>A notification to one person, before it is stored/sent.</summary>
public sealed record Draft(int EmployeeId, string Title, string Body);

/// <summary>
/// Turns HR integration events into bilingual (English + Khmer) notifications.
/// Pure function of the event JSON, so it is unit tested without RabbitMQ.
/// </summary>
public static class MessageComposer
{
    public static readonly string[] HandledEvents =
        ["leave.requested", "leave.decided", "payroll.paid", "employee.created", "employee.password-reset"];

    public static IReadOnlyList<Draft> Compose(string eventType, JsonElement e)
    {
        switch (eventType)
        {
            case "leave.requested":
            {
                var who = Text(e, "employeeName") ?? "An employee";
                var body = $"{who} requested {Text(e, "leaveType")} from {Date(e, "startDate")} to {Date(e, "endDate")} " +
                           $"({Number(e, "days")} day(s)). Reason: {Text(e, "reason")}.\nPlease approve or reject it in the HR system.\n" +
                           $"មានសំណើសុំច្បាប់ថ្មីពី {who} កំពុងរង់ចាំការអនុម័តរបស់អ្នក។";
                return Ids(e, "approverEmployeeIds")
                    .Select(id => new Draft(id, $"New leave request from {who} / សំណើសុំច្បាប់ថ្មី", body))
                    .ToList();
            }

            case "leave.decided":
            {
                var status = Text(e, "status");
                var leaveType = Text(e, "leaveType");
                var dates = $"{Date(e, "startDate")} to {Date(e, "endDate")}";
                var comment = Text(e, "comment") is { Length: > 0 } c ? $"\nComment: {c}" : string.Empty;
                var drafts = new List<Draft>();
                var employeeId = Int(e, "employeeId");
                if (employeeId is not null)
                {
                    drafts.Add(status switch
                    {
                        "ManagerApproved" => new Draft(employeeId.Value, "Leave approved by your manager / អ្នកគ្រប់គ្រងបានអនុម័ត",
                            $"Your {leaveType} ({dates}) was approved by your manager and is now waiting for HR.{comment}\n" +
                            "សំណើសុំច្បាប់របស់អ្នកត្រូវបានអ្នកគ្រប់គ្រងអនុម័ត ហើយកំពុងរង់ចាំផ្នែកធនធានមនុស្ស។"),
                        "Approved" => new Draft(employeeId.Value, "Leave approved / សំណើសុំច្បាប់ត្រូវបានអនុម័ត",
                            $"Your {leaveType} ({dates}) is approved.{comment}\nសំណើសុំច្បាប់របស់អ្នកត្រូវបានអនុម័ត។"),
                        _ => new Draft(employeeId.Value, "Leave rejected / សំណើសុំច្បាប់ត្រូវបានបដិសេធ",
                            $"Your {leaveType} ({dates}) was rejected.{comment}\nសំណើសុំច្បាប់របស់អ្នកត្រូវបានបដិសេធ។"),
                    });
                }

                if (status == "ManagerApproved")
                {
                    var who = Text(e, "employeeName") ?? "An employee";
                    drafts.AddRange(Ids(e, "approverEmployeeIds").Select(id => new Draft(id,
                        $"Leave waiting for HR approval: {who} / រង់ចាំការអនុម័តពីធនធានមនុស្ស",
                        $"{who}'s {leaveType} ({dates}) was approved by their manager and needs final HR approval.")));
                }

                return drafts;
            }

            case "payroll.paid":
            {
                var employeeId = Int(e, "employeeId");
                if (employeeId is null) return [];
                var month = DateTime.TryParse(Text(e, "periodStart"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
                    ? start.ToString("MMMM yyyy", CultureInfo.InvariantCulture)
                    : Text(e, "periodStart");
                var net = e.TryGetProperty("netSalary", out var n) && n.TryGetDecimal(out var amount) ? amount.ToString("N2", CultureInfo.InvariantCulture) : "?";
                return [new Draft(employeeId.Value, $"Salary paid for {month} / ប្រាក់ខែត្រូវបានបើកផ្តល់",
                    $"Your salary for {month} has been paid: {Text(e, "currency") ?? "USD"} {net}. Your payslip is in the HR system.\n" +
                    "ប្រាក់ខែរបស់អ្នកត្រូវបានបើកផ្តល់ហើយ។")];
            }

            case "employee.created":
            {
                var employeeId = Int(e, "employeeId");
                if (employeeId is null) return [];
                return [new Draft(employeeId.Value, "Welcome to the team / សូមស្វាគមន៍",
                    $"Welcome, {Text(e, "fullName")}! Your HR account ({Text(e, "loginEmail")}) is ready. " +
                    "HR will give you a temporary password in person; you will choose your own at first sign-in.\n" +
                    "សូមស្វាគមន៍មកកាន់ក្រុមការងាររបស់យើង!")];
            }

            case "employee.password-reset":
            {
                var employeeId = Int(e, "employeeId");
                if (employeeId is null) return [];
                return [new Draft(employeeId.Value, "Your password was reset / ពាក្យសម្ងាត់ត្រូវបានកំណត់ឡើងវិញ",
                    "HR reset your HR system password and signed you out of all devices. If you did not ask for this, contact HR immediately.\n" +
                    "ពាក្យសម្ងាត់របស់អ្នកត្រូវបានកំណត់ឡើងវិញ។")];
            }

            default:
                return [];
        }
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => v.ToString(),
        } : null;

    private static string Date(JsonElement e, string name) =>
        DateOnly.TryParse(Text(e, name), CultureInfo.InvariantCulture, out var d) ? d.ToString("dd MMM yyyy", CultureInfo.InvariantCulture) : Text(e, name) ?? "?";

    private static string Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.TryGetDecimal(out var d) ? d.ToString("0.#", CultureInfo.InvariantCulture) : "?";

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : null;

    private static IEnumerable<int> Ids(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.TryGetInt32(out _)).Select(x => x.GetInt32()).Distinct()
            : [];
}
