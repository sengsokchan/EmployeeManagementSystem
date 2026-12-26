using HrManagementSystem.Application;
using Microsoft.AspNetCore.Mvc;

namespace HrManagementSystem.Api.Controllers;

/// <summary>Sign-in for people (web/mobile): password login, JWT access tokens, rotating refresh tokens and device sessions.</summary>
[ApiController]
[Route("api/auth")]
[Produces("application/json")]
public sealed class AuthController(IAuthService service) : ControllerBase
{
    /// <summary>Sign in with email and password. Returns a JWT access token and a refresh token.</summary>
    /// <response code="200">Signed in.</response>
    /// <response code="401">Wrong email or password.</response>
    /// <response code="423">Locked until HR Admin resets the account.</response>
    /// <response code="429">Temporarily locked after repeated failures.</response>
    [HttpPost("login")]
    [ProducesResponseType<LoginResponse>(StatusCodes.Status200OK)]
    public IActionResult Login(LoginRequest request)
    {
        var result = service.Login(request, HttpContext.ClientInfo());
        AccessLog.SetWho(HttpContext, request.Email, result.Status == LoginResultStatus.Success ? null : "sign-in failed");
        Response.Headers.CacheControl = "no-store";
        return result.Status switch
        {
            LoginResultStatus.Success => Ok(result.Response),
            LoginResultStatus.TemporarilyLocked => StatusCode(
                StatusCodes.Status429TooManyRequests,
                new { message = result.Message, retryAt = result.RetryAt }),
            LoginResultStatus.AdminLocked => StatusCode(
                StatusCodes.Status423Locked,
                new { message = result.Message }),
            _ => Unauthorized(new { message = result.Message })
        };
    }

    /// <summary>Exchange a refresh token for a new access token. The refresh token is rotated: use the new one next time.</summary>
    /// <remarks>Presenting an already-used refresh token again signs out that whole session (stolen-token protection).</remarks>
    [HttpPost("refresh")]
    [ProducesResponseType<TokenPairResponse>(StatusCodes.Status200OK)]
    public IActionResult Refresh(RefreshRequest request)
    {
        Response.Headers.CacheControl = "no-store";
        var result = service.Refresh(request.RefreshToken, HttpContext.ClientInfo());
        return result.Success
            ? Ok(result.Tokens)
            : Unauthorized(new { error = result.Error, message = result.Message });
    }

    /// <summary>Sign out: revokes the refresh token (and its session). Access tokens expire on their own.</summary>
    [HttpPost("logout")]
    public IActionResult Logout(RefreshRequest? request)
    {
        service.Logout(request?.RefreshToken, HttpContext.CurrentUser());
        return NoContent();
    }

    /// <summary>Devices where the current user is signed in (from the User-Agent recorded at sign-in).</summary>
    /// <param name="currentRefreshToken">Optional: send your refresh token in the X-Refresh-Token header to mark the current device.</param>
    [HttpGet("sessions")]
    public IActionResult Sessions([FromHeader(Name = "X-Refresh-Token")] string? currentRefreshToken)
    {
        var user = ControllerResult.RequireUser(this);
        if (user is null) return ControllerResult.UnauthorizedResult(this);
        return Ok(service.GetSessions(user, currentRefreshToken));
    }

    /// <summary>Sign out one device.</summary>
    [HttpDelete("sessions/{id:long}")]
    public IActionResult RevokeSession(long id)
    {
        var user = ControllerResult.RequireUser(this);
        if (user is null) return ControllerResult.UnauthorizedResult(this);
        return service.RevokeSession(user, id) ? NoContent() : NotFound(new { message = "Session not found." });
    }

    [HttpPost("change-password")]
    public IActionResult ChangePassword(ChangePasswordRequest request)
    {
        var user = ControllerResult.RequireUser(this);
        if (user is null) return ControllerResult.UnauthorizedResult(this);

        try
        {
            var token = service.ChangePassword(user, request);
            return Ok(new { message = "Password updated. You can continue using the app.", token });
        }
        catch (Exception exception)
        {
            return ControllerResult.Error(this, exception);
        }
    }

    [HttpPost("forgot-password")]
    public IActionResult ForgotPassword(ForgotPasswordRequest request)
    {
        try
        {
            return Ok(service.ForgotPassword(request));
        }
        catch (Exception exception)
        {
            return ControllerResult.Error(this, exception);
        }
    }

    /// <summary>The signed-in user and their permissions.</summary>
    [HttpGet("/api/me")]
    public IActionResult Me()
    {
        var user = ControllerResult.RequireUser(this);
        return user is null ? ControllerResult.UnauthorizedResult(this) : Ok(service.GetCurrentUser(user));
    }
}
