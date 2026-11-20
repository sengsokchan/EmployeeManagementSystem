using HrManagementSystem.Application;
using HrManagementSystem.Infrastructure.Security;

namespace HrManagementSystem.Api;

public static class HttpContextExtensions
{
    /// <summary>The signed-in user from a validated user JWT (null for anonymous or client tokens).</summary>
    public static UserContext? CurrentUser(this HttpContext context) =>
        context.User.Identity?.IsAuthenticated == true ? ClaimsUser.ToUserContext(context.User) : null;

    public static ClientInfo ClientInfo(this HttpContext context)
    {
        var userAgent = context.Request.Headers.UserAgent.ToString();
        return new ClientInfo(
            string.IsNullOrWhiteSpace(userAgent) ? null : userAgent,
            context.Connection.RemoteIpAddress?.ToString(),
            UserAgentDescriber.Describe(userAgent));
    }
}
