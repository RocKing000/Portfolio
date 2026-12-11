BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210070617_FinalDecisionPurge'
)
BEGIN
    CREATE TABLE [CasePurges] (
        [Id] uniqueidentifier NOT NULL,
        [KycSessionId] uniqueidentifier NOT NULL,
        [Trigger] nvarchar(40) NOT NULL,
        [Status] nvarchar(40) NOT NULL,
        [RequiredAt] datetimeoffset NOT NULL,
        [Attempts] int NOT NULL,
        [LastAttemptAt] datetimeoffset NULL,
        [NextAttemptAt] datetimeoffset NULL,
        [LastFailure] nvarchar(256) NULL,
        [CompletedAt] datetimeoffset NULL,
        [VerifiedAt] datetimeoffset NULL,
        [ImagesDeleted] int NOT NULL,
        [ValuesDeleted] int NOT NULL,
        [RowVersion] rowversion NOT NULL,
        CONSTRAINT [PK_CasePurges] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_CasePurges_KycSessions_KycSessionId] FOREIGN KEY ([KycSessionId]) REFERENCES [KycSessions] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210070617_FinalDecisionPurge'
)
BEGIN
    CREATE UNIQUE INDEX [IX_CasePurges_KycSessionId] ON [CasePurges] ([KycSessionId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210070617_FinalDecisionPurge'
)
BEGIN
    CREATE INDEX [IX_CasePurges_NextAttemptAt] ON [CasePurges] ([NextAttemptAt]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210070617_FinalDecisionPurge'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261210070617_FinalDecisionPurge', N'10.0.15');
END;

COMMIT;
GO

