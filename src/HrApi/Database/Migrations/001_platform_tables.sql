-- 001: tables for OAuth2 clients, refresh-token sessions and the transactional outbox.
-- Applied once by DatabaseMigrator (tracked in dbo.SchemaVersions).

IF OBJECT_ID(N'dbo.ApiClients', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ApiClients (
        Id INT IDENTITY(1,1) PRIMARY KEY,
        ClientId NVARCHAR(80) NOT NULL CONSTRAINT UQ_ApiClients_ClientId UNIQUE,
        Name NVARCHAR(160) NOT NULL,
        SecretHash NVARCHAR(400) NOT NULL,          -- PBKDF2, same format as user passwords
        Scopes NVARCHAR(400) NOT NULL,              -- space separated, e.g. "hr.employees.read hr.soap"
        IsActive BIT NOT NULL CONSTRAINT DF_ApiClients_IsActive DEFAULT 1,
        CreatedAt DATETIME2 NOT NULL CONSTRAINT DF_ApiClients_CreatedAt DEFAULT SYSUTCDATETIME(),
        LastUsedAt DATETIME2 NULL
    );
END
GO

IF OBJECT_ID(N'dbo.RefreshTokens', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.RefreshTokens (
        Id BIGINT IDENTITY(1,1) PRIMARY KEY,
        UserId INT NOT NULL CONSTRAINT FK_RefreshTokens_Users REFERENCES dbo.Users(Id),
        FamilyId UNIQUEIDENTIFIER NOT NULL,         -- one family per sign-in; rotation keeps the family
        TokenHash CHAR(64) NOT NULL CONSTRAINT UQ_RefreshTokens_TokenHash UNIQUE,   -- SHA-256 hex, raw token never stored
        CreatedAt DATETIME2 NOT NULL CONSTRAINT DF_RefreshTokens_CreatedAt DEFAULT SYSUTCDATETIME(),
        ExpiresAt DATETIME2 NOT NULL,
        LastUsedAt DATETIME2 NULL,
        RevokedAt DATETIME2 NULL,
        RevokedReason NVARCHAR(40) NULL,            -- rotated | logout | revoked-by-user | reuse-detected | password-changed
        ReplacedById BIGINT NULL,
        UserAgent NVARCHAR(400) NULL,
        IpAddress NVARCHAR(64) NULL,
        DeviceName NVARCHAR(160) NULL
    );
    CREATE INDEX IX_RefreshTokens_User ON dbo.RefreshTokens (UserId, RevokedAt);
    CREATE INDEX IX_RefreshTokens_Family ON dbo.RefreshTokens (FamilyId);
END
GO

IF OBJECT_ID(N'dbo.OutboxMessages', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.OutboxMessages (
        Id BIGINT IDENTITY(1,1) PRIMARY KEY,
        MessageId UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_Outbox_MessageId DEFAULT NEWID(),
        EventType NVARCHAR(120) NOT NULL,
        Payload NVARCHAR(MAX) NOT NULL,
        CorrelationId NVARCHAR(64) NULL,
        CreatedAt DATETIME2 NOT NULL CONSTRAINT DF_Outbox_CreatedAt DEFAULT SYSUTCDATETIME(),
        SentAt DATETIME2 NULL,
        Attempts INT NOT NULL CONSTRAINT DF_Outbox_Attempts DEFAULT 0,
        LastError NVARCHAR(1000) NULL
    );
    CREATE INDEX IX_Outbox_Unsent ON dbo.OutboxMessages (Id) WHERE SentAt IS NULL;
END
GO
