using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace HrPlatform.Notifications;

/// <summary>
/// Reads employee contact details from the HR API partner endpoint. Authenticates as OAuth2 client
/// "notification-service" (client_credentials grant, scope hr.employees.read); the token is cached until shortly before expiry.
/// </summary>
public sealed class HrDirectoryClient(IHttpClientFactory httpFactory, IConfiguration configuration, ILogger<HrDirectoryClient> logger)
{
    public const string HttpClientName = "hr-api";
    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt;

    public async Task<EmployeeContact?> GetEmployeeAsync(int id, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/partner/v1/employees/{id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(cancellationToken));
        using var response = await httpFactory.CreateClient(HttpClientName).SendAsync(request, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) _token = null;   // force a new token next time
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<EmployeeContact>(cancellationToken);
    }

    private async Task<string> TokenAsync(CancellationToken cancellationToken)
    {
        if (_token is not null && DateTimeOffset.UtcNow < _expiresAt) return _token;
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _expiresAt) return _token;
            var clientId = configuration["HrApi:ClientId"] ?? "notification-service";
            var secret = configuration["HrApi:ClientSecret"] ?? throw new InvalidOperationException("HrApi:ClientSecret is missing.");
            using var request = new HttpRequestMessage(HttpMethod.Post, "connect/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["scope"] = "hr.employees.read",
                }),
            };
            // RFC 6749 2.3.1: client id/secret form-encoded, then HTTP Basic.
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(clientId)}:{Uri.EscapeDataString(secret)}")));
            using var response = await httpFactory.CreateClient(HttpClientName).SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            var token = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken)
                        ?? throw new InvalidOperationException("Empty token response.");
            _token = token.access_token;
            _expiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, token.expires_in - 60));
            logger.LogInformation("Obtained OAuth2 client token for {ClientId} (scope {Scope})", clientId, token.scope);
            return _token;
        }
        finally
        {
            _lock.Release();
        }
    }

#pragma warning disable IDE1006
    private sealed record TokenResponse(string access_token, int expires_in, string? scope);
#pragma warning restore IDE1006
}

/// <summary>Sends email through SMTP (Mailpit locally, the bank's mail relay in production).</summary>
public sealed class EmailSender(IConfiguration configuration)
{
    public bool Enabled => !string.IsNullOrWhiteSpace(configuration["Smtp:Host"]);

    public async Task SendAsync(string toEmail, string toName, string subject, string body, CancellationToken cancellationToken)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(configuration["Smtp:FromName"] ?? "HR Platform", configuration["Smtp:FromEmail"] ?? "no-reply@hr.local"));
        message.To.Add(new MailboxAddress(toName, toEmail));
        message.Subject = subject;
        message.Body = new TextPart("plain") { Text = body + "\n\n-- \nThis is an automatic message from the HR system." };

        using var smtp = new SmtpClient();
        await smtp.ConnectAsync(configuration["Smtp:Host"]!, configuration.GetValue("Smtp:Port", 25),
            configuration.GetValue("Smtp:UseTls", false) ? SecureSocketOptions.StartTls : SecureSocketOptions.None, cancellationToken);
        if (configuration["Smtp:User"] is { Length: > 0 } user)
        {
            await smtp.AuthenticateAsync(user, configuration["Smtp:Password"] ?? string.Empty, cancellationToken);
        }

        await smtp.SendAsync(message, cancellationToken);
        await smtp.DisconnectAsync(true, cancellationToken);
    }
}
