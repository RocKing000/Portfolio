BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205084559_ReviewRetentionExpiry'
)
BEGIN
    ALTER TABLE [KycSessions] ADD [ReviewStatus] nvarchar(40) NOT NULL DEFAULT N'NOT_REQUIRED';
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205084559_ReviewRetentionExpiry'
)
BEGIN
    ALTER TABLE [CapturedEvidence] ADD [DeletedAt] datetimeoffset NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205084559_ReviewRetentionExpiry'
)
BEGIN
    ALTER TABLE [CapturedEvidence] ADD [DeletedBy] nvarchar(64) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205084559_ReviewRetentionExpiry'
)
BEGIN
    ALTER TABLE [CapturedEvidence] ADD [DeletionReason] nvarchar(256) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205084559_ReviewRetentionExpiry'
)
BEGIN
    CREATE TABLE [ReviewRecords] (
        [Id] uniqueidentifier NOT NULL,
        [KycSessionId] uniqueidentifier NOT NULL,
        [Round] int NOT NULL,
        [Action] nvarchar(40) NOT NULL,
        [RecaptureTarget] nvarchar(40) NULL,
        [Comment] nvarchar(2000) NOT NULL,
        [ApplicantMessage] nvarchar(256) NULL,
        [ReviewerUserId] uniqueidentifier NULL,
        [ReviewerName] nvarchar(64) NOT NULL,
        [StatusBefore] nvarchar(40) NOT NULL,
        [StatusAfter] nvarchar(40) NOT NULL,
        [OutcomeBefore] nvarchar(40) NOT NULL,
        [OutcomeAfter] nvarchar(40) NOT NULL,
        [IpAddress] nvarchar(64) NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_ReviewRecords] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_ReviewRecords_KycSessions_KycSessionId] FOREIGN KEY ([KycSessionId]) REFERENCES [KycSessions] ([Id]) ON DELETE NO ACTION
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205084559_ReviewRetentionExpiry'
)
BEGIN
    CREATE INDEX [IX_KycSessions_ReviewStatus_CompletedAt] ON [KycSessions] ([ReviewStatus], [CompletedAt]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205084559_ReviewRetentionExpiry'
)
BEGIN
    CREATE INDEX [IX_KycSessions_Status_UpdatedAt] ON [KycSessions] ([Status], [UpdatedAt]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205084559_ReviewRetentionExpiry'
)
BEGIN
    CREATE INDEX [IX_CapturedEvidence_DeletedAt] ON [CapturedEvidence] ([DeletedAt]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205084559_ReviewRetentionExpiry'
)
BEGIN
    CREATE INDEX [IX_ReviewRecords_KycSessionId_CreatedAt] ON [ReviewRecords] ([KycSessionId], [CreatedAt]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205084559_ReviewRetentionExpiry'
)
BEGIN
    EXEC(N'UPDATE KycSessions SET ReviewStatus = ''PENDING'' WHERE Status = ''MANUAL_REVIEW'';');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205084559_ReviewRetentionExpiry'
)
BEGIN
    EXEC(N'CREATE TRIGGER [TR_ReviewRecords_AppendOnly] ON [ReviewRecords] AFTER UPDATE, DELETE AS
    BEGIN
        SET NOCOUNT ON;
        THROW 51001, ''ReviewRecords is append-only: review history cannot be changed or deleted.'', 1;
    END');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205084559_ReviewRetentionExpiry'
)
BEGIN
    EXEC(N'CREATE TRIGGER [TR_AdminAuditLogs_AppendOnly] ON [AdminAuditLogs] AFTER UPDATE, DELETE AS
    BEGIN
        SET NOCOUNT ON;
        THROW 51002, ''AdminAuditLogs is append-only: audit history cannot be changed or deleted.'', 1;
    END');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205084559_ReviewRetentionExpiry'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261205084559_ReviewRetentionExpiry', N'10.0.15');
END;

COMMIT;
GO

