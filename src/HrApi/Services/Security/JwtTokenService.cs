using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using HrManagementSystem.Application;
using HrManagementSystem.Domain;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace HrManagementSystem.Infrastructure.Security;

/// <summary>
/// Signing keys for JWTs. Preferred: RS256 with an RSA private key (Auth:RsaPrivateKeyPath or Auth:RsaPrivateKeyPem);
/// other services then validate tokens with the public key from /.well-known/jwks.json and never hold a secret.
/// Fallback: HS256 with the shared Auth:SigningKey (single-service deployments such as the current Cloud Run).
/// </summary>
public sealed class JwtKeyProvider
{
    public const string RetiredSigningKey = "HrManagementSystem-Dev-Signing-Key-ChangeMe!";
    public const int MinimumSigningKeyLength = 32;

    public JwtKeyProvider(IConfiguration configuration)
    {
        var pem = configuration["Auth:RsaPrivateKeyPem"];
        var path = configuration["Auth:RsaPrivateKeyPath"];
        if (string.IsNullOrWhiteSpace(pem) && !string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            pem = File.ReadAllText(path);
        }

        if (!string.IsNullOrWhiteSpace(pem))
        {
            var rsa = RSA.Create();
            rsa.ImportFromPem(pem);
            var publicParameters = rsa.ExportParameters(false);
            var keyId = Base64UrlEncoder.Encode(SHA256.HashData(publicParameters.Modulus!)[..12]);
            SigningKey = new RsaSecurityKey(rsa) { KeyId = keyId };
            Algorithm = SecurityAlgorithms.RsaSha256;
            var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(publicParameters) { KeyId = keyId });
            jwk.Use = "sig";
            jwk.Alg = Algorithm;
            PublicKey = jwk;
        }
        else
        {
            SigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(RequireSigningKey(configuration))) { KeyId = "hs256" };
            Algorithm = SecurityAlgorithms.HmacSha256;
        }
    }

    public SecurityKey SigningKey { get; }
    public string Algorithm { get; }

    /// <summary>Public JWK for RS256; null with HS256 (a shared secret must never be published).</summary>
    public JsonWebKey? PublicKey { get; }

    public static string RequireSigningKey(IConfiguration configuration)
    {
        var key = configuration["Auth:SigningKey"];
        if (string.IsNullOrWhiteSpace(key) ||
            key.Length < MinimumSigningKeyLength ||
            string.Equals(key, RetiredSigningKey, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "No JWT signing key: set Auth__RsaPrivateKeyPath (RS256, recommended) or Auth__SigningKey (HS256, at least 32 characters).");
        }

        return key;
    }

    /// <summary>Fails fast at startup when no usable key is configured.</summary>
    public static void EnsureConfigured(IConfiguration configuration) => _ = new JwtKeyProvider(configuration);
}

/// <summary>
/// Issues and validates standard JWTs (RFC 7519).
/// User tokens: token_use=user, sub=user id, role, perm[], emp, sst (security stamp checked on every request).
/// Client tokens (OAuth2 client credentials): token_use=client, client_id, scope.
/// </summary>
public sealed class JwtTokenService(IConfiguration configuration, JwtKeyProvider keys) : ITokenService
{
    public const string TokenUseClaim = "token_use";
    public const string PermissionClaim = "perm";
    public const string EmployeeClaim = "emp";
    public const string SecurityStampClaim = "sst";
    public const string ScopeClaim = "scope";
    public const string ClientIdClaim = "client_id";

    private readonly JsonWebTokenHandler _handler = new() { SetDefaultTimesOnTokenCreation = false };

    public string Issuer { get; } = configuration["Auth:Issuer"] ?? "hr-platform";
    public string Audience { get; } = configuration["Auth:Audience"] ?? "hr-platform";

    public TimeSpan UserTokenLifetime { get; } = TimeSpan.FromMinutes(
        double.TryParse(configuration["Auth:AccessTokenMinutes"], out var minutes) && minutes > 0 ? minutes
        : double.TryParse(configuration["Auth:TokenHours"], out var hours) && hours > 0 ? hours * 60 : 60);

    public TimeSpan ClientTokenLifetime { get; } = TimeSpan.FromMinutes(
        double.TryParse(configuration["Auth:ClientTokenMinutes"], out var clientMinutes) && clientMinutes > 0 ? clientMinutes : 30);

    public string CreateToken(UserAccount user, string role, IReadOnlyCollection<string> permissions)
    {
        if (string.IsNullOrWhiteSpace(user.SecurityStamp))
        {
            throw new InvalidOperationException("Cannot sign in this account until its security stamp is set.");
        }

        var claims = new Dictionary<string, object>
        {
            [JwtRegisteredClaimNames.Sub] = user.Id.ToString(),
            [TokenUseClaim] = "user",
            [JwtRegisteredClaimNames.Email] = user.Email,
            ["role"] = role,
            [PermissionClaim] = permissions.ToArray(),
            [SecurityStampClaim] = user.SecurityStamp,
        };
        if (user.EmployeeId is not null) claims[EmployeeClaim] = user.EmployeeId.Value;
        return Create(claims, UserTokenLifetime);
    }

    public string CreateClientToken(string clientId, IEnumerable<string> scopes) => Create(
        new Dictionary<string, object>
        {
            [JwtRegisteredClaimNames.Sub] = clientId,
            [TokenUseClaim] = "client",
            [ClientIdClaim] = clientId,
            [ScopeClaim] = string.Join(' ', scopes),
        },
        ClientTokenLifetime);

    public TokenValidationParameters ValidationParameters => new()
    {
        ValidIssuer = Issuer,
        ValidAudience = Audience,
        IssuerSigningKey = keys.SigningKey,
        ValidAlgorithms = [keys.Algorithm],
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        RequireExpirationTime = true,
        ClockSkew = TimeSpan.FromSeconds(30),
        NameClaimType = JwtRegisteredClaimNames.Sub,
        RoleClaimType = "role",
    };

    public bool TryValidate(string token, out UserContext? user)
    {
        user = null;
        var result = _handler.ValidateTokenAsync(token, ValidationParameters).GetAwaiter().GetResult();
        if (!result.IsValid) return false;
        user = ClaimsUser.ToUserContext(new ClaimsPrincipal(result.ClaimsIdentity));
        return user is not null;
    }

    private string Create(Dictionary<string, object> claims, TimeSpan lifetime)
    {
        var now = DateTime.UtcNow;
        claims[JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N");
        return _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now.Add(lifetime),
            Claims = claims,
            SigningCredentials = new SigningCredentials(keys.SigningKey, keys.Algorithm),
        });
    }
}

/// <summary>Maps an authenticated ClaimsPrincipal back to the app's user/client model.</summary>
public static class ClaimsUser
{
    public static UserContext? ToUserContext(ClaimsPrincipal principal)
    {
        if (principal.FindFirst(JwtTokenService.TokenUseClaim)?.Value != "user") return null;
        if (!int.TryParse(principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value, out var userId)) return null;
        var employee = principal.FindFirst(JwtTokenService.EmployeeClaim)?.Value;
        return new UserContext(
            userId,
            int.TryParse(employee, out var employeeId) ? employeeId : null,
            principal.FindFirst(JwtRegisteredClaimNames.Email)?.Value ?? string.Empty,
            principal.FindFirst("role")?.Value ?? string.Empty,
            principal.FindAll(JwtTokenService.PermissionClaim).Select(c => c.Value).ToArray(),
            principal.FindFirst(JwtTokenService.SecurityStampClaim)?.Value ?? string.Empty);
    }

    public static bool IsClient(ClaimsPrincipal principal) =>
        principal.FindFirst(JwtTokenService.TokenUseClaim)?.Value == "client";

    /// <summary>True when any "scope" claim (space separated, RFC 8693 style) contains the scope.</summary>
    public static bool HasScope(ClaimsPrincipal principal, string scope) =>
        principal.FindAll(JwtTokenService.ScopeClaim)
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Contains(scope, StringComparer.Ordinal);
}
