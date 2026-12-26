using System.Reflection;
using System.Security.Claims;
using HrManagementSystem.Api;
using HrManagementSystem.Application;
using HrManagementSystem.Application.Services;
using HrManagementSystem.Domain;
using HrManagementSystem.Infrastructure.Security;
using Microsoft.AspNetCore.Http;

namespace HrApi.Tests;

/// <summary>Implements only the interface members a test sets up; any other call fails the test.</summary>
public class Stub : DispatchProxy
{
    private readonly Dictionary<string, Func<object?[], object?>> _members = [];

    public static T For<T>(Dictionary<string, Func<object?[], object?>> members) where T : class
    {
        var proxy = Create<T, Stub>();
        foreach (var (name, body) in members) ((Stub)(object)proxy)._members[name] = body;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        _members.TryGetValue(method!.Name, out var body) ? body(args ?? []) : throw new NotSupportedException(method.Name);
}

public class AccountBlockingTests
{
    private const int EmployeeId = 42, UserId = 7;
    private static readonly UserContext Admin = new(1, 10, "admin@hr.local", "HR Admin", ["employees.write"], "s");
    private readonly List<string> _revoked = [];
    private readonly List<string> _audit = [];
    private int _saves;

    private static Employee Person(EmployeeStatus status) => new(EmployeeId, "EMP042", "Dara", "Male", new DateOnly(1995, 1, 1), "dara@hr.local", "", 1, 1, 1,
        null, "Full-time", new DateOnly(2022, 1, 1), null, status, "", "", "", 500, DateTime.UtcNow, null);

    private static EmployeeWriteRequest Request(EmployeeStatus status) => new("Dara", "Male", new DateOnly(1995, 1, 1), "dara@hr.local", "", 1, 1, 1,
        null, "Full-time", new DateOnly(2022, 1, 1), null, status, "", "", "", 500);

    private EmployeeService Service()
    {
        var repository = Stub.For<IHrRepository>(new()
        {
            ["get_Users"] = _ => new List<UserAccount> { new(UserId, EmployeeId, 3, "dara@hr.local", "hash", false, false, "stamp") },
            ["get_Employees"] = _ => new List<Employee>(),
            ["get_Departments"] = _ => new List<Department>(),
            ["get_Positions"] = _ => new List<Position>(),
            ["get_Branches"] = _ => new List<Branch>(),
            ["DeactivateEmployee"] = a => { _saves++; return (int)a[0]! == EmployeeId ? Person(EmployeeStatus.Inactive) : null; },
            ["UpdateEmployee"] = a => { _saves++; return Person(((EmployeeWriteRequest)a[1]!).Status); },
            ["AddAudit"] = a => { _audit.Add($"{a[1]}: {a[4]}"); return null; },
        });
        var platform = Stub.For<IPlatformRepository>(new()
        {
            ["get_StoredProceduresAvailable"] = _ => true,
            ["RevokeAllSessions"] = a => { _revoked.Add($"{a[0]} {a[1]}"); return null; },
        });
        return new EmployeeService(repository, new PasswordHasher(), platform, Stub.For<IEventPublisher>([]));
    }

    [Fact]
    public void Deactivating_an_employee_ends_all_their_sessions()
    {
        Assert.True(Service().DeactivateEmployee(EmployeeId, Admin));
        Assert.Equal([$"{UserId} account-disabled"], _revoked);
        Assert.Contains("sign-in blocked", Assert.Single(_audit));
    }

    [Theory]
    [InlineData(EmployeeStatus.Inactive, true)]
    [InlineData(EmployeeStatus.Resigned, true)]
    [InlineData(EmployeeStatus.Active, false)]
    [InlineData(EmployeeStatus.OnLeave, false)]
    public void Editing_the_status_ends_sessions_only_when_the_person_left(EmployeeStatus status, bool ended)
    {
        Service().UpdateEmployee(EmployeeId, Request(status), Admin);
        Assert.Equal(ended ? 1 : 0, _revoked.Count);
    }

    [Fact]
    public void Admin_cannot_block_their_own_account()
    {
        var self = Admin with { EmployeeId = EmployeeId };
        Assert.Throws<InvalidOperationException>(() => Service().DeactivateEmployee(EmployeeId, self));
        Assert.Throws<InvalidOperationException>(() => Service().UpdateEmployee(EmployeeId, Request(EmployeeStatus.Resigned), self));
        Assert.Equal(0, _saves);
    }

    [Fact]
    public void User_without_permission_cannot_deactivate_anyone()
    {
        Assert.Throws<UnauthorizedAccessException>(() => Service().DeactivateEmployee(EmployeeId, Admin with { Permissions = [] }));
        Assert.Equal(0, _saves);
    }

    [Fact]
    public void Unknown_employee_is_reported_as_not_found() => Assert.False(Service().DeactivateEmployee(999, Admin));
}

public class UserRateLimitTests
{
    private static DefaultHttpContext Request(string use, string sub, string path = "/api/me")
    {
        var claims = new[] { new Claim(JwtTokenService.TokenUseClaim, use), new Claim("sub", sub) };
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
        context.Request.Path = path;
        return context;
    }

    private static int Allowed(System.Threading.RateLimiting.PartitionedRateLimiter<HttpContext> limiter, HttpContext context, int tries) =>
        Enumerable.Range(0, tries).Count(_ => limiter.AttemptAcquire(context).IsAcquired);

    [Fact]
    public void One_user_is_stopped_at_the_limit_and_others_are_not()
    {
        using var limiter = UserRateLimit.CreateLimiter(5);
        Assert.Equal(5, Allowed(limiter, Request("user", "7"), 20));
        Assert.Equal(5, Allowed(limiter, Request("user", "8"), 5));
    }

    [Fact]
    public void Limited_user_can_still_sign_out()
    {
        using var limiter = UserRateLimit.CreateLimiter(1);
        Assert.Equal(1, Allowed(limiter, Request("user", "7"), 3));
        Assert.Equal(1, Allowed(limiter, Request("user", "7", "/api/auth/logout"), 1));
    }

    [Fact]
    public void Partner_systems_and_anonymous_calls_are_not_limited_here()
    {
        using var limiter = UserRateLimit.CreateLimiter(1);
        Assert.Equal(5, Allowed(limiter, Request("client", "partner-demo"), 5));
        Assert.Equal(5, Allowed(limiter, new DefaultHttpContext(), 5));
    }

    [Fact]
    public void Zero_switches_the_limit_off()
    {
        using var limiter = UserRateLimit.CreateLimiter(0);
        Assert.Equal(50, Allowed(limiter, Request("user", "7"), 50));
    }
}
