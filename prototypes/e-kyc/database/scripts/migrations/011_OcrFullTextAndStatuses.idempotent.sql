BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210054631_OcrFullTextAndStatuses'
)
BEGIN
    ALTER TABLE [KycSessions] ADD [RawPurgeOnDecision] bit NOT NULL DEFAULT CAST(0 AS bit);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210054631_OcrFullTextAndStatuses'
)
BEGIN
    ALTER TABLE [DocumentOcrResults] ADD [FieldNotesJson] nvarchar(2048) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210054631_OcrFullTextAndStatuses'
)
BEGIN
    ALTER TABLE [DocumentOcrResults] ADD [RegistryVersion] nvarchar(32) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210054631_OcrFullTextAndStatuses'
)
BEGIN
    ALTER TABLE [DocumentOcrFields] ADD [CandidatesJson] nvarchar(2048) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210054631_OcrFullTextAndStatuses'
)
BEGIN
    ALTER TABLE [DocumentOcrFields] ADD [CanonicalKey] nvarchar(64) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210054631_OcrFullTextAndStatuses'
)
BEGIN
    ALTER TABLE [DocumentOcrFields] ADD [FieldStatus] nvarchar(16) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210054631_OcrFullTextAndStatuses'
)
BEGIN
    ALTER TABLE [DocumentOcrFields] ADD [NotesJson] nvarchar(512) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210054631_OcrFullTextAndStatuses'
)
BEGIN
    ALTER TABLE [DocumentOcrFields] ADD [Reconciliation] nvarchar(24) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210054631_OcrFullTextAndStatuses'
)
BEGIN
    ALTER TABLE [DocumentOcrFields] ADD [Source] nvarchar(16) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210054631_OcrFullTextAndStatuses'
)
BEGIN
    CREATE TABLE [DocumentOcrTexts] (
        [Id] uniqueidentifier NOT NULL,
        [DocumentOcrResultId] uniqueidentifier NOT NULL,
        [KycSessionId] uniqueidentifier NOT NULL,
        [KeyId] varbinary(8) NOT NULL,
        [MaskedNonce] varbinary(12) NOT NULL,
        [MaskedTag] varbinary(16) NOT NULL,
        [MaskedCiphertext] varbinary(max) NOT NULL,
        [UnmaskedNonce] varbinary(12) NULL,
        [UnmaskedTag] varbinary(16) NULL,
        [UnmaskedCiphertext] varbinary(max) NULL,
        [UnmaskedPurgedAt] datetimeoffset NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_DocumentOcrTexts] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_DocumentOcrTexts_DocumentOcrResults_DocumentOcrResultId] FOREIGN KEY ([DocumentOcrResultId]) REFERENCES [DocumentOcrResults] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210054631_OcrFullTextAndStatuses'
)
BEGIN
    CREATE UNIQUE INDEX [IX_DocumentOcrTexts_DocumentOcrResultId] ON [DocumentOcrTexts] ([DocumentOcrResultId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210054631_OcrFullTextAndStatuses'
)
BEGIN
    CREATE INDEX [IX_DocumentOcrTexts_KycSessionId] ON [DocumentOcrTexts] ([KycSessionId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210054631_OcrFullTextAndStatuses'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261210054631_OcrFullTextAndStatuses', N'10.0.15');
END;

COMMIT;
GO

