BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210094355_DocumentFaceComparisons'
)
BEGIN
    ALTER TABLE [LivenessAttempts] ADD [PadMinimum] float NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210094355_DocumentFaceComparisons'
)
BEGIN
    ALTER TABLE [LivenessAttempts] ADD [PadScore] float NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210094355_DocumentFaceComparisons'
)
BEGIN
    ALTER TABLE [LivenessAttempts] ADD [PadThresholdVersion] nvarchar(64) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210094355_DocumentFaceComparisons'
)
BEGIN
    CREATE TABLE [DocumentPortraits] (
        [Id] uniqueidentifier NOT NULL,
        [KycSessionId] uniqueidentifier NOT NULL,
        [DocumentKey] nvarchar(64) NOT NULL,
        [DocumentType] nvarchar(32) NOT NULL,
        [SourceKey] nvarchar(64) NOT NULL,
        [PortraitEvidenceId] uniqueidentifier NULL,
        [PortraitEvidenceSha256] nvarchar(64) NULL,
        [Status] nvarchar(24) NOT NULL,
        [ReasonCode] nvarchar(48) NULL,
        [DetectorId] nvarchar(32) NULL,
        [ExtractorVersion] nvarchar(48) NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_DocumentPortraits] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210094355_DocumentFaceComparisons'
)
BEGIN
    CREATE TABLE [FaceComparisons] (
        [Id] uniqueidentifier NOT NULL,
        [KycSessionId] uniqueidentifier NOT NULL,
        [DocumentKey] nvarchar(64) NOT NULL,
        [DocumentType] nvarchar(32) NOT NULL,
        [PortraitId] uniqueidentifier NULL,
        [DocumentEvidenceId] uniqueidentifier NULL,
        [DocumentEvidenceSha256] nvarchar(64) NULL,
        [SelfieEvidenceId] uniqueidentifier NULL,
        [SelfieEvidenceSha256] nvarchar(64) NULL,
        [Outcome] nvarchar(24) NOT NULL,
        [ReasonCode] nvarchar(48) NOT NULL,
        [Score] float NULL,
        [Threshold] float NULL,
        [ThresholdVersion] nvarchar(64) NULL,
        [ModelId] nvarchar(64) NULL,
        [ModelVersion] nvarchar(32) NULL,
        [PolicyVersion] nvarchar(32) NOT NULL,
        [ContractVersion] nvarchar(32) NOT NULL,
        [IdempotencyKey] nvarchar(64) NULL,
        [IsCurrent] bit NOT NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_FaceComparisons] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210094355_DocumentFaceComparisons'
)
BEGIN
    CREATE INDEX [IX_DocumentPortraits_KycSessionId_SourceKey] ON [DocumentPortraits] ([KycSessionId], [SourceKey]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210094355_DocumentFaceComparisons'
)
BEGIN
    EXEC(N'CREATE UNIQUE INDEX [IX_FaceComparisons_IdempotencyKey] ON [FaceComparisons] ([IdempotencyKey]) WHERE [IdempotencyKey] IS NOT NULL');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210094355_DocumentFaceComparisons'
)
BEGIN
    CREATE INDEX [IX_FaceComparisons_KycSessionId_IsCurrent] ON [FaceComparisons] ([KycSessionId], [IsCurrent]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210094355_DocumentFaceComparisons'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261210094355_DocumentFaceComparisons', N'10.0.15');
END;

COMMIT;
GO

