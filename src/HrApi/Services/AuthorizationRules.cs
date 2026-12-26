using HrManagementSystem.Domain;

namespace HrManagementSystem.Application;

public static class AuthorizationRules
{
    public static bool Can(UserContext user, string permission) =>
        user.Permissions.Contains(permission, StringComparer.OrdinalIgnoreCase);

    /// <summary>Only current staff may sign in. SqlHrRepository keeps Users.IsActive in step with this rule.</summary>
    public static bool MaySignIn(EmployeeStatus status) => status is EmployeeStatus.Active or EmployeeStatus.OnLeave;
}
