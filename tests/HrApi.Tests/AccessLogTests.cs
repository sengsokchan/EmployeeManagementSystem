using System.Security.Claims;
using HrManagementSystem.Api;
using HrManagementSystem.Infrastructure.Security;
using Microsoft.AspNetCore.Http;

namespace HrApi.Tests;

public class AccessLogTests
{
    private static DefaultHttpContext SignedIn(params Claim[] claims) =>
        new() { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };

    [Fact]
    public void Signed_in_user_is_named_by_email() =>
        Assert.Equal("dara@hr.local", AccessLog.Who(SignedIn(new("token_use", "user"), new("sub", "7"), new("email", "dara@hr.local"))));

    [Fact]
    public void Partner_system_is_named_by_client_id() =>
        Assert.Equal("partner: core-bank", AccessLog.Who(SignedIn(new(JwtTokenService.TokenUseClaim, "client"), new(JwtTokenService.ClientIdClaim, "core-bank"))));

    [Fact]
    public void Failed_sign_in_shows_the_account_that_was_tried()
    {
        var context = new DefaultHttpContext();
        AccessLog.SetWho(context, " Dara@HR.local ", "sign-in failed");
        Assert.Equal("dara@hr.local (sign-in failed)", AccessLog.Who(context));
    }

    [Theory]
    [InlineData("MySecretPassword1")]
    [InlineData(null)]
    public void Text_that_is_not_an_email_is_never_recorded(string? typed)
    {
        var context = new DefaultHttpContext();
        AccessLog.SetWho(context, typed, "sign-in failed");
        Assert.Equal(AccessLog.NotSignedIn, AccessLog.Who(context));
    }

    [Fact]
    public void Control_characters_and_long_text_are_removed() => Assert.Equal("ab", AccessLog.Clean("a\r\nbcd", 2));
}
