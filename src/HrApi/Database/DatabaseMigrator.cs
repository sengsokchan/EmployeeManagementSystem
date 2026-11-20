using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace HrManagementSystem.Infrastructure.Persistence;

/// <summary>
/// Applies the embedded scripts in Database/Migrations in name order, each in a transaction, and records
/// them in dbo.SchemaVersions. Scripts whose name contains "procedures" are repeatable: they are re-run
/// whenever their content changes (they only use CREATE OR ALTER).
/// Enabled with Database:ApplyMigrations=true (off by default so production schema changes stay deliberate).
/// </summary>
public static partial class DatabaseMigrator
{
    public static void Apply(string connectionString, ILogger logger)
    {
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        Execute(connection, null,
            """
            IF OBJECT_ID(N'dbo.SchemaVersions', N'U') IS NULL
                CREATE TABLE dbo.SchemaVersions (
                    ScriptName NVARCHAR(200) NOT NULL PRIMARY KEY,
                    Checksum CHAR(64) NOT NULL,
                    AppliedAt DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME())
            """);

        var assembly = typeof(DatabaseMigrator).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)).Order())
        {
            var name = resource[(resource.IndexOf("Migrations.", StringComparison.Ordinal) + "Migrations.".Length)..];
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var text = new StreamReader(stream);
            var script = text.ReadToEnd();
            var checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(script)));

            using var lookup = new SqlCommand("SELECT Checksum FROM dbo.SchemaVersions WHERE ScriptName = @Name", connection);
            lookup.Parameters.AddWithValue("@Name", name);
            var applied = lookup.ExecuteScalar() as string;
            var repeatable = name.Contains("procedures", StringComparison.OrdinalIgnoreCase);

            if (applied == checksum) continue;
            if (applied is not null && !repeatable)
            {
                logger.LogWarning("Migration {Script} changed after it was applied; add a new script instead of editing it.", name);
                continue;
            }

            using var transaction = connection.BeginTransaction();
            foreach (var batch in BatchSeparator().Split(script).Where(b => !string.IsNullOrWhiteSpace(b)))
            {
                Execute(connection, transaction, batch);
            }

            using var record = new SqlCommand(
                """
                MERGE dbo.SchemaVersions AS t USING (SELECT @Name AS ScriptName) AS s ON t.ScriptName = s.ScriptName
                WHEN MATCHED THEN UPDATE SET Checksum = @Checksum, AppliedAt = SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (ScriptName, Checksum) VALUES (@Name, @Checksum);
                """, connection, transaction);
            record.Parameters.AddWithValue("@Name", name);
            record.Parameters.AddWithValue("@Checksum", checksum);
            record.ExecuteNonQuery();
            transaction.Commit();
            logger.LogInformation("Applied database script {Script}", name);
        }
    }

    private static void Execute(SqlConnection connection, SqlTransaction? transaction, string sql)
    {
        using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 120 };
        command.ExecuteNonQuery();
    }

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex BatchSeparator();
}
