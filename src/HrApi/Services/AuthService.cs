using HrManagementSystem.Application;
using HrManagementSystem.Domain;
using HrManagementSystem.Infrastructure.Security;

namespace HrManagementSystem.Application.Services;

public sealed record RefreshResult(bool Success, TokenPairResponse? Tokens, string Error, string Message);

public sealed class AuthService(
    IHrRepository repository,
    IPasswordHasher passwords,
    ITokenService tokens,
    RefreshTokenService refreshTokens,
    IPlatformRepository platform,
    ILogger<AuthService> logger) : IAuthService
{
    private const int MaxFailedAttempts = 5;
    private static readonly string DummyHash = new HrManagementSystem.Infrastructure.Security.PasswordHasher().Hash("timing-equaliser-not-a-real-password");

    public LoginResult Login(LoginRequest request, ClientInfo client)
    {
        var email = (request.Email ?? string.Empty).Trim();
        var password = (request.Password ?? string.Empty).Trim(); // ChangePassword stores the trimmed passphrase
        if (email.Length == 0 || password.Length == 0)
        {
            return new LoginResult(LoginResultStatus.InvalidCredentials, null, "Email and password are required.", null);
        }

        var security = repository.GetLoginSecurity(email);
        var now = DateTime.UtcNow;

        if (security.RequiresAdminReset)
        {
            return new LoginResult(LoginResultStatus.AdminLocked, null, "Too many failed sign-in attempts. Please contact HR Admin to unlock this account.", null);
        }

        if (security.LockoutEndAt is not null && security.LockoutEndAt > now)
        {
            return new LoginResult(LoginResultStatus.TemporarilyLocked, null, $"Too many wrong attempts. Try again in {Math.Max(1, (int)Math.Ceiling((security.LockoutEndAt.Value - now).TotalSeconds))} seconds.", security.LockoutEndAt);
        }

        var user = repository.Users.FirstOrDefault(u => u.Email.Equals(email, StringComparison.OrdinalIgnoreCase) && u.IsActive);
        // Always run one hash check so unknown emails take as long as wrong passwords (no account probing by timing).
        var passwordOk = passwords.Verify(password, user?.PasswordHash ?? DummyHash);
        if (user is null || !passwordOk)
        {
            var failedState = repository.RecordFailedLogin(email, user?.Id);
            if (failedState.RequiresAdminReset)
            {
                return new LoginResult(LoginResultStatus.AdminLocked, null, "Too many failed sign-in attempts. Please contact HR Admin to unlock this account.", null);
            }

            if (failedState.FailedAccessCount >= MaxFailedAttempts && failedState.LockoutEndAt is not null)
            {
                return new LoginResult(LoginResultStatus.TemporarilyLocked, null, $"Wrong password {MaxFailedAttempts} times. Sign-in is blocked for 30 seconds.", failedState.LockoutEndAt);
            }

            return new LoginResult(LoginResultStatus.InvalidCredentials, null, $"Invalid email or password. {MaxFailedAttempts - failedState.FailedAccessCount} attempt(s) remaining.", null);
        }

        var role = repository.Roles.Single(r => r.Id == user.RoleId);
        var permissions = repository.GetPermissions(role.Name);
        var employee = user.EmployeeId is null ? null : repository.Employees.FirstOrDefault(e => e.Id == user.EmployeeId);
        var token = tokens.CreateToken(user, role.Name, permissions);
        var refreshToken = refreshTokens.Enabled ? refreshTokens.Issue(user.Id, client) : null;
        repository.MarkSignedIn(user.Id);
        repository.ClearLoginSecurity(email);
        repository.AddAudit(user.Id, "Signed in", "User", user.Id.ToString(), $"{client.DeviceName}{(client.IpAddress is null ? "" : $" from {client.IpAddress}")}");

        var signedIn = new SignedInUser(
            user.Id,
            user.Email,
            role.Name,
            user.EmployeeId,
            employee?.FullName,
            permissions,
            user.MustChangePassword);

        return new LoginResult(
            LoginResultStatus.Success,
            new LoginResponse(token, signedIn, user.MustChangePassword, refreshToken, ExpiresIn(), "Bearer"),
            user.MustChangePassword
                ? "Signed in. Please set a new passphrase before continuing."
                : "Signed in successfully.",
            null);
    }

    public RefreshResult Refresh(string refreshToken, ClientInfo client)
    {
        if (!refreshTokens.Enabled) return new RefreshResult(false, null, "unsupported", "Refresh tokens are not enabled on this server.");

        var (rotation, newToken) = refreshTokens.Rotate(refreshToken, client);
        if (rotation.Result == "reuse-detected")
        {
            logger.LogWarning("Refresh token reuse detected for user {UserId} from {Device} {Ip}; all sessions of that sign-in were revoked.",
                rotation.UserId, client.DeviceName, client.IpAddress);
            if (rotation.UserId is { } stolenFor)
            {
                repository.AddAudit(stolenFor, "Refresh token reuse detected", "User", stolenFor.ToString(),
                    $"Session revoked. Reused from {client.DeviceName} {client.IpAddress}".Trim());
            }

            return new RefreshResult(false, null, "invalid_grant", "This sign-in was ended for security reasons. Please sign in again.");
        }

        if (rotation.Result != "ok" || newToken is null || rotation.UserId is null)
        {
            return new RefreshResult(false, null, "invalid_grant", "The refresh token is invalid or expired. Please sign in again.");
        }

        var user = repository.Users.FirstOrDefault(u => u.Id == rotation.UserId && u.IsActive);
        if (user is null)
        {
            refreshTokens.Revoke(newToken, "account-disabled");
            return new RefreshResult(false, null, "invalid_grant", "This account is no longer active.");
        }

        var role = repository.Roles.Single(r => r.Id == user.RoleId);
        var access = tokens.CreateToken(user, role.Name, repository.GetPermissions(role.Name));
        repository.MarkSignedIn(user.Id);
        return new RefreshResult(true, new TokenPairResponse(access, newToken, ExpiresIn()), string.Empty, "Token refreshed.");
    }

    public void Logout(string? refreshToken, UserContext? user)
    {
        if (!refreshTokens.Enabled || string.IsNullOrWhiteSpace(refreshToken)) return;
        var owner = refreshTokens.Revoke(refreshToken, "logout");
        if (owner is not null) repository.AddAudit(owner.Value, "Signed out", "User", owner.Value.ToString(), "Session ended");
    }

    public IReadOnlyList<SessionView> GetSessions(UserContext user, string? currentRefreshToken) =>
        refreshTokens.Enabled
            ? platform.GetActiveSessions(user.UserId, string.IsNullOrWhiteSpace(currentRefreshToken) ? null : RefreshTokenService.Hash(currentRefreshToken.Trim()))
            : [];

    public bool RevokeSession(UserContext user, long sessionId)
    {
        if (!refreshTokens.Enabled || !platform.RevokeSession(sessionId, user.UserId)) return false;
        repository.AddAudit(user.UserId, "Revoked session", "User", user.UserId.ToString(), $"Session {sessionId}");
        return true;
    }

    private int ExpiresIn() => tokens is JwtTokenService jwt ? (int)jwt.UserTokenLifetime.TotalSeconds : 3600;

    public CurrentUserView? GetCurrentUser(UserContext user)
    {
        var account = repository.Users.FirstOrDefault(u => u.Id == user.UserId);
        var employee = user.EmployeeId is null ? null : repository.Employees.FirstOrDefault(e => e.Id == user.EmployeeId);
        return new CurrentUserView(
            user.UserId,
            user.Email,
            user.Role,
            user.EmployeeId,
            employee?.FullName,
            user.Permissions,
            account?.MustChangePassword ?? false);
    }

    public string ChangePassword(UserContext user, ChangePasswordRequest request)
    {
        var account = repository.Users.FirstOrDefault(u => u.Id == user.UserId && u.IsActive)
            ?? throw new UnauthorizedAccessException();

        if (!passwords.Verify(request.CurrentPassword, account.PasswordHash))
        {
            throw new InvalidOperationException("Current password is incorrect.");
        }

        if (!PasswordPolicy.TryValidate(request.NewPassword, out var message))
        {
            throw new ArgumentException(message);
        }

        if (string.Equals(request.CurrentPassword.Trim(), request.NewPassword.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException("New passphrase must be different from the temporary password.");
        }

        repository.UpdateUserPassword(account.Id, passwords.Hash(request.NewPassword.Trim()), mustChangePassword: false);
        if (refreshTokens.Enabled) platform.RevokeAllSessions(account.Id, "password-changed");   // sign out other devices
        repository.AddAudit(user.UserId, "Changed password", "User", account.Id.ToString(), "Password updated; other sessions signed out");

        var updated = repository.Users.First(u => u.Id == account.Id);
        var role = repository.Roles.Single(r => r.Id == updated.RoleId);
        var permissions = repository.GetPermissions(role.Name);
        return tokens.CreateToken(updated, role.Name, permissions);
    }

    public PasswordResetAcknowledgement ForgotPassword(ForgotPasswordRequest request)
    {
        const string message =
            "If those details match an active account, HR has been asked to reset your password. Contact your HR admin to receive a temporary passphrase.";

        var email = (request.Email ?? string.Empty).Trim();
        var employeeCode = (request.EmployeeCode ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(employeeCode))
        {
            throw new ArgumentException("Email and employee code are required.");
        }

        var user = repository.Users.FirstOrDefault(u =>
            u.Email.Equals(email, StringComparison.OrdinalIgnoreCase) && u.IsActive);
        var employee = user?.EmployeeId is null
            ? null
            : repository.Employees.FirstOrDefault(e => e.Id == user.EmployeeId);

        var matched =
            user is not null &&
            employee is not null &&
            employee.EmployeeCode.Equals(employeeCode, StringComparison.OrdinalIgnoreCase) &&
            employee.Email.Equals(email, StringComparison.OrdinalIgnoreCase);

        if (matched)
        {
            repository.RequestPasswordReset(user!.Id, employee!.Id);
            repository.AddAudit(
                user.Id,
                "Requested password reset",
                "User",
                user.Id.ToString(),
                "Self-service reset requested. No password was issued.");
        }

        return new PasswordResetAcknowledgement(message);
    }
}
