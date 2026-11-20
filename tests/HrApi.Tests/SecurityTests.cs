using System.Security.Cryptography;
using System.Text;
using HrManagementSystem.Application;
using HrManagementSystem.Domain;
using HrManagementSystem.Infrastructure.Security;
using Microsoft.Extensions.Configuration;

namespace HrApi.Tests;

public class JwtTokenServiceTests
{
    private static readonly string RsaPem = RSA.Create(2048).ExportRSAPrivateKeyPem();

    private static (JwtTokenService Tokens, JwtKeyProvider Keys) Create(Dictionary<string, string?> settings)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var keys = new JwtKeyProvider(config);
        return (new JwtTokenService(config, keys), keys);
    }

    private static readonly UserAccount Alice = new(7, 42, 3, "alice@hr.local", "hash", true, false, "stamp-1");

    [Fact]
    public void Rs256_user_token_round_trips_with_permissions_and_employee()
    {
        var (tokens, keys) = Create(new() { ["Auth:RsaPrivateKeyPem"] = RsaPem });
        var jwt = tokens.CreateToken(Alice, "Manager", ["leave.read", "leave.approve.manager"]);

        Assert.Equal("RS256", keys.Algorithm);
        Assert.Equal(3, jwt.Split('.').Length);
        Assert.True(tokens.TryValidate(jwt, out var user));
        Assert.Equal(7, user!.UserId);
        Assert.Equal(42, user.EmployeeId);
        Assert.Equal("Manager", user.Role);
        Assert.Equal(["leave.read", "leave.approve.manager"], user.Permissions);
        Assert.Equal("stamp-1", user.SecurityStamp);
    }

    [Fact]
    public void Tampered_token_is_rejected()
    {
        var (tokens, _) = Create(new() { ["Auth:RsaPrivateKeyPem"] = RsaPem });
        var parts = tokens.CreateToken(Alice, "Employee", []).Split('.');
        var payload = Encoding.UTF8.GetString(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(parts[1]))
            .Replace("\"Employee\"", "\"HR Admin\"");
        var forged = $"{parts[0]}.{Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(payload)}.{parts[2]}";

        Assert.False(tokens.TryValidate(forged, out _));
    }

    [Fact]
    public void Token_signed_by_another_key_is_rejected()
    {
        var (issuer, _) = Create(new() { ["Auth:RsaPrivateKeyPem"] = RSA.Create(2048).ExportRSAPrivateKeyPem() });
        var (verifier, _) = Create(new() { ["Auth:RsaPrivateKeyPem"] = RsaPem });
        Assert.False(verifier.TryValidate(issuer.CreateToken(Alice, "Employee", []), out _));
    }

    [Fact]
    public void Client_token_is_not_a_user_and_carries_scopes()
    {
        var (tokens, _) = Create(new() { ["Auth:RsaPrivateKeyPem"] = RsaPem });
        var jwt = tokens.CreateClientToken("partner-demo", ["hr.employees.read", "hr.soap"]);

        Assert.False(tokens.TryValidate(jwt, out _));   // TryValidate only accepts user tokens
        var handler = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler();
        var result = handler.ValidateTokenAsync(jwt, tokens.ValidationParameters).GetAwaiter().GetResult();
        Assert.True(result.IsValid);
        var principal = new System.Security.Claims.ClaimsPrincipal(result.ClaimsIdentity);
        Assert.True(ClaimsUser.IsClient(principal));
        Assert.True(ClaimsUser.HasScope(principal, "hr.soap"));
        Assert.False(ClaimsUser.HasScope(principal, "hr.payroll.read"));
    }

    [Fact]
    public void Jwks_publishes_only_the_public_key()
    {
        var (_, keys) = Create(new() { ["Auth:RsaPrivateKeyPem"] = RsaPem });
        Assert.NotNull(keys.PublicKey);
        Assert.Equal("RSA", keys.PublicKey!.Kty);
        Assert.False(string.IsNullOrEmpty(keys.PublicKey.N));
        Assert.True(string.IsNullOrEmpty(keys.PublicKey.D));   // private exponent never exposed
    }

    [Fact]
    public void Hs256_fallback_works_and_publishes_no_key()
    {
        var (tokens, keys) = Create(new() { ["Auth:SigningKey"] = new string('k', 48) });
        Assert.Equal("HS256", keys.Algorithm);
        Assert.Null(keys.PublicKey);
        Assert.True(tokens.TryValidate(tokens.CreateToken(Alice, "Employee", []), out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("too-short")]
    [InlineData(JwtKeyProvider.RetiredSigningKey)]
    public void Missing_or_weak_key_fails_fast(string? key)
    {
        Assert.Throws<InvalidOperationException>(() => Create(new() { ["Auth:SigningKey"] = key }));
    }
}

public class BasicAuthenticationTests
{
    private static string Header(string value) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    [Fact]
    public void Parses_client_id_and_secret()
    {
        Assert.True(BasicAuthenticationHandler.TryParse(Header("partner-demo:s3cr:et"), out var id, out var secret));
        Assert.Equal("partner-demo", id);
        Assert.Equal("s3cr:et", secret);   // only the first colon separates
    }

    [Fact]
    public void Decodes_form_encoded_credentials_per_rfc6749()
    {
        Assert.True(BasicAuthenticationHandler.TryParse(Header("my%20client:p%40ss"), out var id, out var secret));
        Assert.Equal("my client", id);
        Assert.Equal("p@ss", secret);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Bearer abc")]
    [InlineData("Basic !!!not-base64")]
    public void Rejects_other_or_malformed_headers(string header)
    {
        Assert.False(BasicAuthenticationHandler.TryParse(header, out _, out _));
    }

    [Fact]
    public void Rejects_missing_colon() =>
        Assert.False(BasicAuthenticationHandler.TryParse(Header("no-colon"), out _, out _));
}

public class UserAgentTests
{
    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36", "Chrome 131 on Windows 10")]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Mobile/15E148 Safari/604.1", "Mobile Safari 17 on iOS 17 (iPhone)")]
    [InlineData("curl/8.4.0", "curl 8")]
    [InlineData("core-banking-sync/4.2", "core-banking-sync 4.2")]
    [InlineData("", "Unknown device")]
    [InlineData(null, "Unknown device")]
    public void Describes_devices(string? userAgent, string expected) =>
        Assert.Equal(expected, UserAgentDescriber.Describe(userAgent));
}

public class RefreshTokenHashTests
{
    [Fact]
    public void Hash_is_stable_hex_sha256_and_differs_per_token()
    {
        var a = RefreshTokenService.Hash("token-a");
        Assert.Equal(64, a.Length);
        Assert.Equal(a, RefreshTokenService.Hash("token-a"));
        Assert.NotEqual(a, RefreshTokenService.Hash("token-b"));
    }
}

public class PasswordHasherTests
{
    [Fact]
    public void Verifies_correct_password_only()
    {
        var hasher = new PasswordHasher();
        var hash = hasher.Hash("Sample-Pass-Word-42");
        Assert.StartsWith("pbkdf2$100000$", hash);
        Assert.True(hasher.Verify("Sample-Pass-Word-42", hash));
        Assert.False(hasher.Verify("maple-train-moon-16", hash));
    }

    [Theory]
    [InlineData("")]
    [InlineData("pbkdf2$abc$salt$key")]
    [InlineData("pbkdf2$100000$not-base64$%%%")]
    public void Corrupt_hash_fails_closed(string stored) =>
        Assert.False(new PasswordHasher().Verify("anything", stored));
}

public class PayrollAndLeaveRuleTests
{
    [Fact]
    public void Local_payroll_policy_matches_payroll_service_policy()
    {
        var line = HrManagementSystem.Application.Services.LocalPayrollCalculator.Calculate(
            new HrManagementSystem.Application.Services.PayrollCalculationLine(1, 880m, 120, 1, 0.5m));
        Assert.Equal(88.00m, line.Allowance);
        Assert.Equal(15.00m, line.OvertimePay);       // 880/176 = 5/h x 1.5 x 2 h
        Assert.Equal(60.00m, line.Deduction);         // 880/22 = 40/day x 1.5 days
        Assert.Equal(46.15m, line.Tax);               // 5% of (880+88+15-60)
        Assert.Equal(876.85m, line.NetSalary);
    }

    [Theory]
    [InlineData("2026-11-23", "2026-11-25", false, 3)]
    [InlineData("2026-11-23", "2026-11-23", true, 0.5)]
    public void Leave_days(string start, string end, bool half, decimal expected) =>
        Assert.Equal(expected, LeaveCalculator.CalculateDays(DateOnly.Parse(start), DateOnly.Parse(end), half));

    [Fact]
    public void Half_day_must_be_a_single_day() =>
        Assert.Throws<ArgumentException>(() => LeaveCalculator.CalculateDays(new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 24), true));
}
