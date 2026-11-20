using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using HrManagementSystem.Application;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using ClientInfo = HrManagementSystem.Application.ClientInfo;
using Parser = UAParser.Parser;

namespace HrManagementSystem.Infrastructure.Security;

/// <summary>Turns a raw User-Agent header into a readable device name, e.g. "Chrome 131 on Windows 10".</summary>
public static class UserAgentDescriber
{
    private static readonly Parser Parser = Parser.GetDefault();

    public static string Describe(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return "Unknown device";
        var info = Parser.Parse(userAgent);
        var browser = info.UA.Family == "Other" ? FirstProduct(userAgent) : Join(info.UA.Family, info.UA.Major);
        var os = info.OS.Family == "Other" ? null : Join(info.OS.Family, info.OS.Major);
        var device = info.Device.Family is "Other" or "Spider" ? null : info.Device.Family;
        var text = os is null ? browser : $"{browser} on {os}";
        return device is null || text.Contains(device, StringComparison.OrdinalIgnoreCase) ? text : $"{text} ({device})";
    }

    private static string Join(string family, string? major) => string.IsNullOrEmpty(major) ? family : $"{family} {major}";

    // e.g. "curl/8.4.0" -> "curl 8.4.0", "python-requests/2.32" -> "python-requests 2.32"
    private static string FirstProduct(string userAgent)
    {
        var product = userAgent.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        return product.Replace('/', ' ');
    }
}

/// <summary>
/// Refresh tokens: random 256-bit values given to the client once; only their SHA-256 hash is stored.
/// Each use rotates the token (dbo.usp_RotateRefreshToken); re-using an old one revokes the whole sign-in.
/// </summary>
public sealed class RefreshTokenService(IPlatformRepository platform, IConfiguration configuration)
{
    private readonly TimeSpan _lifetime = TimeSpan.FromDays(
        double.TryParse(configuration["Auth:RefreshTokenDays"], out var days) && days > 0 ? days : 14);

    public bool Enabled => platform.StoredProceduresAvailable;

    public string Issue(int userId, ClientInfo client)
    {
        var token = NewToken();
        platform.InsertRefreshToken(userId, Guid.NewGuid(), Hash(token), DateTime.UtcNow.Add(_lifetime), client);
        return token;
    }

    public (RefreshRotation Rotation, string? NewToken) Rotate(string token, ClientInfo client)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200) return (new RefreshRotation("invalid", null), null);
        var next = NewToken();
        var rotation = platform.RotateRefreshToken(Hash(token.Trim()), Hash(next), DateTime.UtcNow.Add(_lifetime), client);
        return (rotation, rotation.Result == "ok" ? next : null);
    }

    public int? Revoke(string token, string reason) =>
        string.IsNullOrWhiteSpace(token) ? null : platform.RevokeRefreshToken(Hash(token.Trim()), reason);

    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string NewToken() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
}

/// <summary>Validates OAuth2 client credentials (client_id + client_secret) against dbo.ApiClients.</summary>
public sealed class ClientCredentialService(IPlatformRepository platform, IPasswordHasher hasher)
{
    private static readonly string DummyHash = new PasswordHasher().Hash("timing-equaliser-not-a-real-secret");

    public ApiClient? Validate(string? clientId, string? clientSecret)
    {
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrEmpty(clientSecret) || clientId.Length > 80) return null;
        var client = platform.FindClient(clientId.Trim());
        var ok = hasher.Verify(clientSecret, client?.SecretHash ?? DummyHash);   // constant work for unknown clients
        if (client is null || !ok || !client.IsActive) return null;
        platform.TouchClient(client.Id);
        return client;
    }
}

/// <summary>
/// HTTP Basic authentication (RFC 7617) for system integrations that cannot do OAuth2, e.g. the SOAP endpoint.
/// The credentials are an API client's id and secret; the resulting principal carries the client's scopes.
/// </summary>
public sealed class BasicAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ClientCredentialService clients)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Basic";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!TryParse(Request.Headers.Authorization.ToString(), out var clientId, out var secret))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var client = clients.Validate(clientId, secret);
        if (client is null) return Task.FromResult(AuthenticateResult.Fail("Invalid client credentials."));

        var identity = new ClaimsIdentity(
            [
                new Claim(JwtRegisteredClaimNames.Sub, client.ClientId),
                new Claim(JwtTokenService.TokenUseClaim, "client"),
                new Claim(JwtTokenService.ClientIdClaim, client.ClientId),
                new Claim(JwtTokenService.ScopeClaim, string.Join(' ', client.Scopes)),
            ],
            SchemeName, JwtRegisteredClaimNames.Sub, "role");
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Basic realm=\"hr-platform\", charset=\"UTF-8\"";
        return base.HandleChallengeAsync(properties);
    }

    public static bool TryParse(string header, out string clientId, out string secret)
    {
        clientId = secret = string.Empty;
        if (!AuthenticationHeaderValue.TryParse(header, out var value) ||
            !SchemeName.Equals(value.Scheme, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(value.Parameter))
        {
            return false;
        }

        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(value.Parameter));
            var colon = decoded.IndexOf(':');
            if (colon <= 0) return false;
            clientId = Uri.UnescapeDataString(decoded[..colon]);   // RFC 6749 2.3.1: form-urlencoded before Basic
            secret = Uri.UnescapeDataString(decoded[(colon + 1)..]);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>Creates/updates the OAuth2 clients listed under Bootstrap:ApiClients (secrets come from env/secret store).</summary>
public static class ApiClientSeeder
{
    public static void Seed(IConfiguration configuration, IPlatformRepository platform, IPasswordHasher hasher, ILogger logger)
    {
        foreach (var section in configuration.GetSection("Bootstrap:ApiClients").GetChildren())
        {
            var clientId = section["ClientId"];
            var secret = section["Secret"];
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(secret)) continue;
            if (secret.Length < 24)
            {
                logger.LogWarning("Skipped API client {ClientId}: its secret must be at least 24 characters.", clientId);
                continue;
            }

            var existing = platform.FindClient(clientId);
            var scopes = section["Scopes"] ?? string.Empty;
            if (existing is not null && hasher.Verify(secret, existing.SecretHash) &&
                string.Join(' ', existing.Scopes) == scopes && existing.Name == (section["Name"] ?? clientId))
            {
                continue;
            }

            platform.UpsertClient(clientId, section["Name"] ?? clientId, hasher.Hash(secret), scopes);
            logger.LogInformation("API client {ClientId} registered with scopes: {Scopes}", clientId, scopes);
        }
    }
}
