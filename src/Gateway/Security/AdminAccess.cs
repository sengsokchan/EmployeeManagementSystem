using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace HrPlatform.Gateway.Security;

/// <summary>
/// Allows only a signed-in HR Admin. The HR API checks the token (/api/me), so a password change or reset and an idle
/// session also close the security page. Like everywhere in the system, an access token stays valid until it expires.
/// </summary>
public sealed class AdminAccess(IHttpClientFactory clients, TimeProvider time)
{
    public const string HttpClientName = "hr-api";
    private sealed record Me(string Email, string Role, bool MustChangePassword);
    private readonly ConcurrentDictionary<string, (string Email, DateTimeOffset Until)> _known = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _addresses = new();

    /// <summary>Returns the admin's email, or the status code to refuse with.</summary>
    public async Task<(string? Email, int Status)> Check(HttpContext http)
    {
        if (!AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization, out var header) ||
            !"Bearer".Equals(header.Scheme, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(header.Parameter))
            return (null, StatusCodes.Status401Unauthorized);

        var now = time.GetUtcNow();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(header.Parameter)));
        if (!_known.TryGetValue(key, out var known) || known.Until <= now)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "api/me") { Headers = { Authorization = header } };
            request.Headers.TryAddWithoutValidation("User-Agent", http.Request.Headers.UserAgent.ToString());
            Me? me;
            try
            {
                using var response = await clients.CreateClient(HttpClientName).SendAsync(request, http.RequestAborted);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return (null, StatusCodes.Status401Unauthorized);
                if (!response.IsSuccessStatusCode) return (null, StatusCodes.Status503ServiceUnavailable);
                me = await response.Content.ReadFromJsonAsync<Me>(http.RequestAborted);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                return (null, StatusCodes.Status503ServiceUnavailable);
            }
            if (me is not { Role: "HR Admin", MustChangePassword: false }) return (null, StatusCodes.Status403Forbidden);
            foreach (var old in _known.Where(k => k.Value.Until <= now)) _known.TryRemove(old.Key, out _);
            _known[key] = known = (me.Email, now.AddSeconds(15));
        }
        _addresses[GeoIp.Normalize(http.Connection.RemoteIpAddress)] = now;
        return (known.Email, StatusCodes.Status200OK);
    }

    /// <summary>Internal addresses, and addresses an admin used in the last 24 hours, are never blocked automatically.</summary>
    public bool CanBlock(string ip) =>
        IPAddress.TryParse(ip, out var address) && !GeoIp.IsPrivate(address) &&
        !(_addresses.TryGetValue(ip, out var seen) && time.GetUtcNow() - seen < TimeSpan.FromHours(24));
}
