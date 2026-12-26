using System.Threading.Channels;

namespace HrPlatform.Gateway.Security;

/// <summary>
/// Sends short messages to a Telegram chat. Off until a bot token and chat id are set. Messages are grouped, at most one
/// per minute, so a large attack does not send hundreds of them. The bot token is part of the Telegram address, so it must
/// never reach the log: the HTTP client has no loggers and errors are written without the address.
/// </summary>
public sealed class PhoneMessages(IConfiguration config, IHttpClientFactory clients, ILogger<PhoneMessages> logger) : BackgroundService
{
    public const string HttpClientName = "telegram";
    private const int LinesPerMessage = 12;
    private readonly string? _token = config["Security:Telegram:BotToken"];
    private readonly string? _chat = config["Security:Telegram:ChatId"];
    private readonly string _api = (config["Security:Telegram:Api"] ?? "https://api.telegram.org").TrimEnd('/');
    private readonly TimeSpan _pause = TimeSpan.FromSeconds(config.GetValue("Security:Telegram:PauseSeconds", 60));
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropOldest });

    public bool Enabled => !string.IsNullOrWhiteSpace(_token) && !string.IsNullOrWhiteSpace(_chat);

    public void Queue(string line)
    {
        if (Enabled) _queue.Writer.TryWrite(line);
    }

    public static string Compose(IReadOnlyList<string> lines) =>
        string.Join("\n", lines.Take(LinesPerMessage)) + (lines.Count > LinesPerMessage ? $"\n...and {lines.Count - LinesPerMessage} more. Open the security page." : "");

    public async Task<bool> Send(string text, CancellationToken stop)
    {
        try
        {
            using var body = JsonContent.Create(new { chat_id = _chat, text });
            await body.LoadIntoBufferAsync();       // a known length instead of a chunked request
            using var response = await clients.CreateClient(HttpClientName).PostAsync($"{_api}/bot{_token}/sendMessage", body, stop);
            if (response.IsSuccessStatusCode) return true;
            logger.LogError("Telegram refused the message with status {Status}", (int)response.StatusCode);
        }
        catch (Exception exception) when (!stop.IsCancellationRequested)
        {
            logger.LogError("Telegram cannot be reached ({Error})", exception.GetType().Name);
        }
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!Enabled)
        {
            logger.LogInformation("Phone messages are off (Security:Telegram is not set)");
            return;
        }
        while (await _queue.Reader.WaitToReadAsync(stop))
        {
            await Task.Delay(TimeSpan.FromSeconds(3), stop);        // collect what belongs together
            var lines = new List<string>();
            while (_queue.Reader.TryRead(out var line)) lines.Add(line);
            for (var attempt = 1; attempt <= 3 && !await Send(Compose(lines), stop); attempt++) await Task.Delay(TimeSpan.FromSeconds(10 * attempt), stop);
            await Task.Delay(_pause, stop);
        }
    }
}
