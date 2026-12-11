BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206132512_FaceMatchAttempts'
)
BEGIN
    CREATE TABLE [FaceMatchAttempts] (
        [Id] uniqueidentifier NOT NULL,
        [KycSessionId] uniqueidentifier NOT NULL,
        [PassportEvidenceId] uniqueidentifier NULL,
        [SelfieEvidenceId] uniqueidentifier NULL,
        [PassportEvidenceSha256] nvarchar(64) NULL,
        [SelfieEvidenceSha256] nvarchar(64) NULL,
        [IdempotencyKey] nvarchar(64) NULL,
        [Outcome] nvarchar(24) NOT NULL,
        [ReasonCodesJson] nvarchar(512) NULL,
        [RecaptureTarget] nvarchar(16) NULL,
        [PolicyVersion] nvarchar(32) NOT NULL,
        [ContractVersion] nvarchar(32) NOT NULL,
        [DetectorId] nvarchar(32) NULL,
        [ModelId] nvarchar(64) NULL,
        [ModelVersion] nvarchar(32) NULL,
        [ModelAvailable] bit NOT NULL,
        [ThresholdCalibrated] bit NOT NULL,
        [DurationMs] int NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_FaceMatchAttempts] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_FaceMatchAttempts_KycSessions_KycSessionId] FOREIGN KEY ([KycSessionId]) REFERENCES [KycSessions] ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206132512_FaceMatchAttempts'
)
BEGIN
    EXEC(N'CREATE UNIQUE INDEX [IX_FaceMatchAttempts_IdempotencyKey] ON [FaceMatchAttempts] ([IdempotencyKey]) WHERE [IdempotencyKey] IS NOT NULL');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206132512_FaceMatchAttempts'
)
BEGIN
    CREATE INDEX [IX_FaceMatchAttempts_KycSessionId_CreatedAt] ON [FaceMatchAttempts] ([KycSessionId], [CreatedAt]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206132512_FaceMatchAttempts'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261206132512_FaceMatchAttempts', N'10.0.15');
END;

COMMIT;
GO

