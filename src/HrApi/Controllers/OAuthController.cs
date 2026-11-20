using HrManagementSystem.Application;
using HrManagementSystem.Infrastructure.Security;
using Microsoft.AspNetCore.Mvc;

namespace HrManagementSystem.Api.Controllers;

/// <summary>
/// OAuth 2.0 authorization server endpoints (RFC 6749, RFC 8414) for system-to-system access.
/// Grants: client_credentials (partner systems, internal services) and refresh_token.
/// The password grant is intentionally not offered (removed in OAuth 2.1); people sign in at /api/auth/login.
/// </summary>
[ApiController]
[Produces("application/json")]
public sealed class OAuthController(
    ClientCredentialService clients,
    JwtTokenService tokens,
    JwtKeyProvider keys,
    IAuthService auth) : ControllerBase
{
    public static readonly IReadOnlyDictionary<string, string> Scopes = new Dictionary<string, string>
    {
        ["hr.employees.read"] = "Read the employee directory (partner API)",
        ["hr.payroll.read"] = "Read payslips (partner API)",
        ["hr.soap"] = "Call the SOAP HR service",
        ["payroll.calculate"] = "Call the Payroll service calculation API",
    };

    /// <summary>OAuth2 token endpoint. Form-encoded, client authentication with HTTP Basic (preferred) or client_id/client_secret in the form.</summary>
    /// <remarks>
    /// Example: curl -u partner-demo:SECRET -d grant_type=client_credentials -d scope=hr.employees.read http://localhost:5080/connect/token
    /// </remarks>
    [HttpPost("/connect/token")]
    [Consumes("application/x-www-form-urlencoded")]
    public IActionResult Token([FromForm] TokenForm form)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";

        switch (form.grant_type)
        {
            case "client_credentials":
            {
                var usedBasic = BasicAuthenticationHandler.TryParse(Request.Headers.Authorization.ToString(), out var basicId, out var basicSecret);
                var client = usedBasic ? clients.Validate(basicId, basicSecret) : clients.Validate(form.client_id, form.client_secret);
                if (client is null)
                {
                    if (usedBasic) Response.Headers.WWWAuthenticate = "Basic realm=\"hr-platform\"";
                    return StatusCode(StatusCodes.Status401Unauthorized, Error("invalid_client", "Client authentication failed."));
                }

                var requested = (form.scope ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var granted = requested.Length == 0 ? client.Scopes.ToArray() : requested;
                if (granted.Any(s => !client.Scopes.Contains(s, StringComparer.Ordinal)))
                {
                    return BadRequest(Error("invalid_scope", $"This client may request: {string.Join(' ', client.Scopes)}"));
                }

                return Ok(new
                {
                    access_token = tokens.CreateClientToken(client.ClientId, granted),
                    token_type = "Bearer",
                    expires_in = (int)tokens.ClientTokenLifetime.TotalSeconds,
                    scope = string.Join(' ', granted),
                });
            }

            case "refresh_token":
            {
                var result = auth.Refresh(form.refresh_token ?? string.Empty, HttpContext.ClientInfo());
                if (!result.Success) return BadRequest(Error(result.Error, result.Message));
                return Ok(new
                {
                    access_token = result.Tokens!.Token,
                    refresh_token = result.Tokens.RefreshToken,
                    token_type = "Bearer",
                    expires_in = result.Tokens.ExpiresIn,
                });
            }

            default:
                return BadRequest(Error("unsupported_grant_type", "Supported grant types: client_credentials, refresh_token."));
        }
    }

    /// <summary>Authorization server metadata (RFC 8414) / OpenID-style discovery used by other services to find the JWKS.</summary>
    [HttpGet("/.well-known/openid-configuration")]
    [HttpGet("/.well-known/oauth-authorization-server")]
    public IActionResult Discovery()
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        return Ok(new
        {
            issuer = tokens.Issuer,
            token_endpoint = $"{baseUrl}/connect/token",
            jwks_uri = $"{baseUrl}/.well-known/jwks.json",
            grant_types_supported = new[] { "client_credentials", "refresh_token" },
            token_endpoint_auth_methods_supported = new[] { "client_secret_basic", "client_secret_post" },
            scopes_supported = Scopes.Keys,
            response_types_supported = new[] { "token" },
            subject_types_supported = new[] { "public" },
            id_token_signing_alg_values_supported = new[] { keys.Algorithm },
        });
    }

    /// <summary>Public signing keys (RFC 7517). Empty when the server uses a shared HS256 secret.</summary>
    [HttpGet("/.well-known/jwks.json")]
    public IActionResult Jwks() => Ok(new
    {
        keys = keys.PublicKey is null
            ? Array.Empty<object>()
            : [new { kty = keys.PublicKey.Kty, use = keys.PublicKey.Use, kid = keys.PublicKey.Kid, alg = keys.PublicKey.Alg, n = keys.PublicKey.N, e = keys.PublicKey.E }],
    });

    private static object Error(string error, string description) => new { error, error_description = description };

    /// <summary>OAuth2 token request (field names follow RFC 6749).</summary>
#pragma warning disable IDE1006 // OAuth2 parameter names are snake_case by spec
    public sealed record TokenForm(string? grant_type, string? client_id, string? client_secret, string? scope, string? refresh_token);
#pragma warning restore IDE1006
}
