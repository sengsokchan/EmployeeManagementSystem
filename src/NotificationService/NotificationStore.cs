using Microsoft.Data.SqlClient;

namespace HrPlatform.Notifications;

public sealed record NotificationItem(long Id, string EventType, string Title, string Body, DateTime CreatedAt, DateTime? ReadAt);

public sealed record NewNotification(int RecipientEmployeeId, string? RecipientEmail, string Title, string Body);

/// <summary>
/// The service's own database (HrNotifications) - database-per-service: nothing else reads or writes it.
/// Idempotent processing: a RabbitMQ message id is recorded in ProcessedMessages in the same transaction
/// as its notifications, so redelivered messages are ignored.
/// </summary>
public sealed class NotificationStore(IConfiguration configuration, ILogger<NotificationStore> logger)
{
    private readonly string _connectionString = configuration.GetConnectionString("Notifications")
        ?? throw new InvalidOperationException("ConnectionStrings:Notifications is missing.");

    public void EnsureCreated()
    {
        var builder = new SqlConnectionStringBuilder(_connectionString);
        var database = builder.InitialCatalog;
        builder.InitialCatalog = "master";
        using (var master = new SqlConnection(builder.ConnectionString))
        {
            master.Open();
            using var create = new SqlCommand($"IF DB_ID(@Name) IS NULL CREATE DATABASE [{database.Replace("]", "]]")}]", master);
            create.Parameters.AddWithValue("@Name", database);
            create.ExecuteNonQuery();
        }

        Execute(
            """
            IF OBJECT_ID(N'dbo.ProcessedMessages', N'U') IS NULL
                CREATE TABLE dbo.ProcessedMessages (
                    MessageId NVARCHAR(64) NOT NULL PRIMARY KEY,
                    EventType NVARCHAR(120) NOT NULL,
                    ProcessedAt DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME());
            IF OBJECT_ID(N'dbo.Notifications', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.Notifications (
                    Id BIGINT IDENTITY(1,1) PRIMARY KEY,
                    MessageId NVARCHAR(64) NOT NULL,
                    EventType NVARCHAR(120) NOT NULL,
                    RecipientEmployeeId INT NOT NULL,
                    RecipientEmail NVARCHAR(180) NULL,
                    Title NVARCHAR(200) NOT NULL,
                    Body NVARCHAR(2000) NOT NULL,
                    CreatedAt DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                    ReadAt DATETIME2 NULL,
                    EmailStatus NVARCHAR(20) NOT NULL DEFAULT N'Pending',
                    EmailError NVARCHAR(500) NULL);
                CREATE INDEX IX_Notifications_Recipient ON dbo.Notifications (RecipientEmployeeId, CreatedAt DESC);
            END
            """);
        logger.LogInformation("Notification database {Database} is ready", database);
    }

    /// <summary>Stores the notifications for one message. Returns false if the message was already processed.</summary>
    public bool TrySaveOnce(string messageId, string eventType, IReadOnlyList<NewNotification> notifications, out IReadOnlyList<(long Id, NewNotification Item)> saved)
    {
        var rows = new List<(long, NewNotification)>();
        saved = rows;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        try
        {
            using (var mark = new SqlCommand("INSERT INTO dbo.ProcessedMessages (MessageId, EventType) VALUES (@Id, @Type)", connection, transaction))
            {
                mark.Parameters.AddWithValue("@Id", messageId);
                mark.Parameters.AddWithValue("@Type", eventType);
                mark.ExecuteNonQuery();
            }
        }
        catch (SqlException exception) when (exception.Number is 2627 or 2601)   // duplicate key = already processed
        {
            transaction.Rollback();
            return false;
        }

        foreach (var item in notifications)
        {
            using var insert = new SqlCommand(
                """
                INSERT INTO dbo.Notifications (MessageId, EventType, RecipientEmployeeId, RecipientEmail, Title, Body)
                OUTPUT inserted.Id
                VALUES (@MessageId, @Type, @Recipient, @Email, @Title, @Body)
                """, connection, transaction);
            insert.Parameters.AddWithValue("@MessageId", messageId);
            insert.Parameters.AddWithValue("@Type", eventType);
            insert.Parameters.AddWithValue("@Recipient", item.RecipientEmployeeId);
            insert.Parameters.AddWithValue("@Email", (object?)item.RecipientEmail ?? DBNull.Value);
            insert.Parameters.AddWithValue("@Title", item.Title);
            insert.Parameters.AddWithValue("@Body", item.Body);
            rows.Add(((long)insert.ExecuteScalar()!, item));
        }

        transaction.Commit();
        return true;
    }

    public void SetEmailStatus(long id, string status, string? error) => Execute(
        "UPDATE dbo.Notifications SET EmailStatus = @Status, EmailError = @Error WHERE Id = @Id",
        new SqlParameter("@Id", id), new SqlParameter("@Status", status), new SqlParameter("@Error", (object?)error ?? DBNull.Value));

    public (IReadOnlyList<NotificationItem> Items, int Unread) ForEmployee(int employeeId, int take)
    {
        using var connection = Open();
        using var command = new SqlCommand(
            """
            SELECT TOP (@Take) Id, EventType, Title, Body, CreatedAt, ReadAt
            FROM dbo.Notifications WHERE RecipientEmployeeId = @Employee ORDER BY CreatedAt DESC, Id DESC;
            SELECT COUNT(*) FROM dbo.Notifications WHERE RecipientEmployeeId = @Employee AND ReadAt IS NULL;
            """, connection);
        command.Parameters.AddWithValue("@Take", take);
        command.Parameters.AddWithValue("@Employee", employeeId);
        using var reader = command.ExecuteReader();
        var items = new List<NotificationItem>();
        while (reader.Read())
        {
            items.Add(new NotificationItem(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc),
                reader.IsDBNull(5) ? null : DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc)));
        }

        reader.NextResult();
        reader.Read();
        return (items, reader.GetInt32(0));
    }

    public bool MarkRead(long id, int employeeId) => Execute(
        "UPDATE dbo.Notifications SET ReadAt = SYSUTCDATETIME() WHERE Id = @Id AND RecipientEmployeeId = @Employee AND ReadAt IS NULL",
        new SqlParameter("@Id", id), new SqlParameter("@Employee", employeeId)) > 0;

    private SqlConnection Open()
    {
        var connection = new SqlConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private int Execute(string sql, params SqlParameter[] parameters)
    {
        using var connection = Open();
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        return command.ExecuteNonQuery();
    }
}
