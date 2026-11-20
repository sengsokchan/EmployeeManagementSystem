using System.Text;
using System.Text.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace HrPlatform.Notifications;

/// <summary>
/// Consumes HR events from RabbitMQ (queue "notification-service.events" bound to the "hr.events" topic exchange).
/// At-least-once: messages are acked only after processing; duplicates are ignored by message id.
/// Failures are retried 3 times (with back-off) and then dead-lettered to "notification-service.events.dlq".
/// </summary>
public sealed class EventConsumer(
    IConfiguration configuration,
    NotificationStore store,
    HrDirectoryClient directory,
    EmailSender email,
    ILogger<EventConsumer> logger) : BackgroundService
{
    public const string Exchange = "hr.events";
    public const string DeadLetterExchange = "hr.events.dlx";
    public const string Queue = "notification-service.events";
    public const string DeadLetterQueue = "notification-service.events.dlq";
    private const int MaxRetries = 3;
    public static volatile bool Connected;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = configuration["Messaging:Host"] ?? "localhost",
            Port = configuration.GetValue("Messaging:Port", 5672),
            UserName = configuration["Messaging:User"] ?? "guest",
            Password = configuration["Messaging:Password"] ?? "guest",
            ClientProvidedName = "notification-service",
            DispatchConsumersAsync = true,
            AutomaticRecoveryEnabled = true,
        };

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var connection = factory.CreateConnection();
                using var channel = connection.CreateModel();
                channel.ExchangeDeclare(Exchange, ExchangeType.Topic, durable: true);
                channel.ExchangeDeclare(DeadLetterExchange, ExchangeType.Fanout, durable: true);
                channel.QueueDeclare(DeadLetterQueue, durable: true, exclusive: false, autoDelete: false);
                channel.QueueBind(DeadLetterQueue, DeadLetterExchange, string.Empty);
                channel.QueueDeclare(Queue, durable: true, exclusive: false, autoDelete: false,
                    arguments: new Dictionary<string, object> { ["x-dead-letter-exchange"] = DeadLetterExchange });
                foreach (var key in MessageComposer.HandledEvents) channel.QueueBind(Queue, Exchange, key);
                channel.BasicQos(0, 10, false);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.Received += async (_, delivery) => await HandleAsync(channel, delivery, stoppingToken);
                channel.BasicConsume(Queue, autoAck: false, consumer);
                Connected = true;
                logger.LogInformation("Consuming {Queue} from RabbitMQ {Host}", Queue, factory.HostName);

                while (!stoppingToken.IsCancellationRequested && connection.IsOpen)
                {
                    await Task.Delay(1000, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                Connected = false;
                logger.LogWarning("RabbitMQ unavailable ({Message}); retrying in 5 s", exception.Message);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ContinueWith(_ => { });
            }
        }

        Connected = false;
    }

    private async Task HandleAsync(IModel channel, BasicDeliverEventArgs delivery, CancellationToken cancellationToken)
    {
        var eventType = delivery.RoutingKey;
        var messageId = delivery.BasicProperties.MessageId ?? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(delivery.Body.Span));
        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["MessageId"] = messageId, ["EventType"] = eventType, ["CorrelationId"] = delivery.BasicProperties.CorrelationId,
        });

        try
        {
            using var json = JsonDocument.Parse(delivery.Body);
            var drafts = MessageComposer.Compose(eventType, json.RootElement);

            var resolved = new List<(NewNotification Item, EmployeeContact? Contact)>();
            foreach (var draft in drafts)
            {
                var contact = await directory.GetEmployeeAsync(draft.EmployeeId, cancellationToken);
                resolved.Add((new NewNotification(draft.EmployeeId, contact?.Email, draft.Title, draft.Body), contact));
            }

            if (!store.TrySaveOnce(messageId, eventType, resolved.Select(r => r.Item).ToList(), out var saved))
            {
                logger.LogInformation("Duplicate message ignored");
                channel.BasicAck(delivery.DeliveryTag, multiple: false);
                return;
            }

            foreach (var (id, item) in saved)
            {
                if (!email.Enabled || string.IsNullOrWhiteSpace(item.RecipientEmail))
                {
                    store.SetEmailStatus(id, "Skipped", email.Enabled ? "No email address" : "SMTP not configured");
                    continue;
                }

                try
                {
                    var name = resolved.FirstOrDefault(r => r.Item == item).Contact?.FullName ?? item.RecipientEmail;
                    await email.SendAsync(item.RecipientEmail, name, item.Title, item.Body, cancellationToken);
                    store.SetEmailStatus(id, "Sent", null);
                }
                catch (Exception exception)
                {
                    // The in-app notification is stored; a failed email is recorded, not retried as a whole message.
                    store.SetEmailStatus(id, "Failed", exception.Message.Length > 500 ? exception.Message[..500] : exception.Message);
                    logger.LogWarning(exception, "Email to {Email} failed", item.RecipientEmail);
                }
            }

            logger.LogInformation("Processed {EventType}: {Count} notification(s)", eventType, saved.Count);
            channel.BasicAck(delivery.DeliveryTag, multiple: false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var attempt = RetryCount(delivery.BasicProperties) + 1;
            if (exception is JsonException || attempt > MaxRetries)
            {
                logger.LogError(exception, "Giving up on message after {Attempts} attempt(s); sending it to the dead-letter queue", attempt);
                channel.BasicNack(delivery.DeliveryTag, multiple: false, requeue: false);   // -> DLX -> DLQ
                return;
            }

            logger.LogWarning(exception, "Processing failed (attempt {Attempt}/{Max}); retrying", attempt, MaxRetries);
            await Task.Delay(TimeSpan.FromSeconds(2 * attempt), cancellationToken);
            var properties = channel.CreateBasicProperties();
            properties.Persistent = true;
            properties.ContentType = delivery.BasicProperties.ContentType;
            properties.MessageId = messageId;
            properties.CorrelationId = delivery.BasicProperties.CorrelationId;
            properties.Type = delivery.BasicProperties.Type;
            properties.Headers = new Dictionary<string, object> { ["x-retry"] = attempt };
            channel.BasicPublish(Exchange, eventType, properties, delivery.Body);
            channel.BasicAck(delivery.DeliveryTag, multiple: false);
        }
    }

    private static int RetryCount(IBasicProperties properties) =>
        properties.Headers is not null && properties.Headers.TryGetValue("x-retry", out var value) && value is int count ? count : 0;
}
