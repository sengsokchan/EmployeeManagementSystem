using System.Text;
using System.Text.Json;
using HrManagementSystem.Application;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace HrManagementSystem.Infrastructure.Messaging;

/// <summary>Integration event names (RabbitMQ routing keys on the "hr.events" topic exchange).</summary>
public static class HrEvents
{
    public const string Exchange = "hr.events";
    public const string LeaveRequested = "leave.requested";
    public const string LeaveDecided = "leave.decided";
    public const string PayrollPaid = "payroll.paid";
    public const string EmployeeCreated = "employee.created";
    public const string PasswordReset = "employee.password-reset";
}

/// <summary>
/// Transactional-outbox publisher: events are written to dbo.OutboxMessages next to the business change and
/// delivered to RabbitMQ by <see cref="OutboxDispatcher"/>, so a broker outage never fails or loses a user action.
/// Disabled (no-op) unless Messaging:Enabled=true, e.g. on the single-service Cloud Run deployment.
/// </summary>
public sealed class OutboxEventPublisher(
    IPlatformRepository platform,
    IConfiguration configuration,
    IHttpContextAccessor http,
    ILogger<OutboxEventPublisher> logger) : IEventPublisher
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly bool _enabled = configuration.GetValue("Messaging:Enabled", false);

    public void Publish(string eventType, object payload)
    {
        if (!_enabled) return;
        try
        {
            var context = http.HttpContext;
            var correlationId = context?.Request.Headers["X-Correlation-ID"].FirstOrDefault() ?? context?.TraceIdentifier;
            platform.EnqueueOutbox(eventType, JsonSerializer.Serialize(payload, Json), correlationId);
        }
        catch (Exception exception)
        {
            // The user's action already succeeded; a missing notification must not turn it into an error.
            logger.LogError(exception, "Could not store {EventType} event in the outbox", eventType);
        }
    }
}

/// <summary>Background worker that publishes outbox rows to RabbitMQ with publisher confirms (at-least-once delivery).</summary>
public sealed class OutboxDispatcher(
    IPlatformRepository platform,
    IConfiguration configuration,
    ILogger<OutboxDispatcher> logger) : BackgroundService
{
    public static volatile bool Connected;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Messaging:Enabled", false)) return;

        var factory = new ConnectionFactory
        {
            HostName = configuration["Messaging:Host"] ?? "localhost",
            Port = configuration.GetValue("Messaging:Port", 5672),
            UserName = configuration["Messaging:User"] ?? "guest",
            Password = configuration["Messaging:Password"] ?? "guest",
            ClientProvidedName = "hr-api outbox",
            AutomaticRecoveryEnabled = true,
        };

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var connection = factory.CreateConnection();
                using var channel = connection.CreateModel();
                channel.ExchangeDeclare(HrEvents.Exchange, ExchangeType.Topic, durable: true);
                channel.ConfirmSelect();
                Connected = true;
                logger.LogInformation("Outbox dispatcher connected to RabbitMQ {Host}", factory.HostName);

                while (!stoppingToken.IsCancellationRequested && connection.IsOpen)
                {
                    var batch = platform.GetUnsentOutbox(50);
                    foreach (var message in batch)
                    {
                        try
                        {
                            var properties = channel.CreateBasicProperties();
                            properties.Persistent = true;
                            properties.ContentType = "application/json";
                            properties.MessageId = message.MessageId.ToString();
                            properties.CorrelationId = message.CorrelationId;
                            properties.Type = message.EventType;
                            properties.AppId = "hr-api";
                            properties.Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                            channel.BasicPublish(HrEvents.Exchange, message.EventType, mandatory: false, properties, Encoding.UTF8.GetBytes(message.Payload));
                            channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));
                            platform.MarkOutboxSent(message.Id);
                        }
                        catch (Exception exception) when (exception is not OperationInterruptedException and not AlreadyClosedException)
                        {
                            platform.MarkOutboxFailed(message.Id, exception.Message);
                            logger.LogWarning(exception, "Publishing outbox message {Id} ({Type}) failed", message.Id, message.EventType);
                        }
                    }

                    await Task.Delay(batch.Count == 50 ? 50 : 1000, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                Connected = false;
                logger.LogWarning("RabbitMQ unavailable ({Message}); events stay in the outbox. Retrying in 5 s.", exception.Message);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ContinueWith(_ => { });
            }
        }

        Connected = false;
    }
}
