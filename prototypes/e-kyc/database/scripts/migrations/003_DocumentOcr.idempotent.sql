BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205113427_DocumentOcr'
)
BEGIN
    CREATE TABLE [DocumentOcrResults] (
        [Id] uniqueidentifier NOT NULL,
        [KycSessionId] uniqueidentifier NOT NULL,
        [Attempt] int NOT NULL,
        [FrontEvidenceId] uniqueidentifier NOT NULL,
        [BackEvidenceId] uniqueidentifier NULL,
        [DocumentType] nvarchar(32) NULL,
        [ClassificationConfidence] decimal(5,4) NOT NULL,
        [RecommendedAction] nvarchar(16) NOT NULL,
        [Engine] nvarchar(32) NOT NULL,
        [EngineVersion] nvarchar(32) NOT NULL,
        [IsMock] bit NOT NULL,
        [SchemaVersion] nvarchar(32) NOT NULL,
        [CatalogueVersion] nvarchar(32) NOT NULL,
        [MaskingPolicyVersion] nvarchar(32) NOT NULL,
        [ReviewReasonsJson] nvarchar(1024) NULL,
        [RetryReasonsJson] nvarchar(1024) NULL,
        [WarningsJson] nvarchar(1024) NULL,
        [QualityJson] nvarchar(2048) NULL,
        [PreprocessMs] int NOT NULL,
        [OcrMs] int NOT NULL,
        [ExtractionMs] int NOT NULL,
        [TotalMs] int NOT NULL,
        [IsCurrent] bit NOT NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_DocumentOcrResults] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_DocumentOcrResults_KycSessions_KycSessionId] FOREIGN KEY ([KycSessionId]) REFERENCES [KycSessions] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205113427_DocumentOcr'
)
BEGIN
    CREATE TABLE [DocumentOcrFields] (
        [Id] uniqueidentifier NOT NULL,
        [DocumentOcrResultId] uniqueidentifier NOT NULL,
        [FieldName] nvarchar(64) NOT NULL,
        [Label] nvarchar(80) NOT NULL,
        [DisplayValue] nvarchar(512) NULL,
        [IsPrimaryIdentifier] bit NOT NULL,
        [IsMasked] bit NOT NULL,
        [Sensitivity] nvarchar(32) NOT NULL,
        [OcrConfidence] decimal(5,4) NOT NULL,
        [ExtractionConfidence] decimal(5,4) NOT NULL,
        [Band] nvarchar(16) NOT NULL,
        [ValidationStatus] nvarchar(32) NOT NULL,
        [ValidationCode] nvarchar(64) NULL,
        [Required] bit NOT NULL,
        [Side] nvarchar(8) NULL,
        [SortOrder] int NOT NULL,
        CONSTRAINT [PK_DocumentOcrFields] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_DocumentOcrFields_DocumentOcrResults_DocumentOcrResultId] FOREIGN KEY ([DocumentOcrResultId]) REFERENCES [DocumentOcrResults] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205113427_DocumentOcr'
)
BEGIN
    CREATE TABLE [RestrictedIdentifiers] (
        [Id] uniqueidentifier NOT NULL,
        [DocumentOcrResultId] uniqueidentifier NOT NULL,
        [KycSessionId] uniqueidentifier NOT NULL,
        [FieldName] nvarchar(64) NOT NULL,
        [DocumentType] nvarchar(32) NOT NULL,
        [KeyId] varbinary(8) NOT NULL,
        [Nonce] varbinary(12) NOT NULL,
        [Tag] varbinary(16) NOT NULL,
        [Ciphertext] varbinary(256) NOT NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_RestrictedIdentifiers] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_RestrictedIdentifiers_DocumentOcrResults_DocumentOcrResultId] FOREIGN KEY ([DocumentOcrResultId]) REFERENCES [DocumentOcrResults] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205113427_DocumentOcr'
)
BEGIN
    CREATE UNIQUE INDEX [IX_DocumentOcrFields_DocumentOcrResultId_FieldName] ON [DocumentOcrFields] ([DocumentOcrResultId], [FieldName]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205113427_DocumentOcr'
)
BEGIN
    CREATE UNIQUE INDEX [IX_DocumentOcrResults_KycSessionId_Attempt_FrontEvidenceId] ON [DocumentOcrResults] ([KycSessionId], [Attempt], [FrontEvidenceId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205113427_DocumentOcr'
)
BEGIN
    CREATE INDEX [IX_DocumentOcrResults_KycSessionId_IsCurrent] ON [DocumentOcrResults] ([KycSessionId], [IsCurrent]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205113427_DocumentOcr'
)
BEGIN
    CREATE UNIQUE INDEX [IX_RestrictedIdentifiers_DocumentOcrResultId_FieldName] ON [RestrictedIdentifiers] ([DocumentOcrResultId], [FieldName]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205113427_DocumentOcr'
)
BEGIN
    CREATE INDEX [IX_RestrictedIdentifiers_KycSessionId] ON [RestrictedIdentifiers] ([KycSessionId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205113427_DocumentOcr'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261205113427_DocumentOcr', N'10.0.15');
END;

COMMIT;
GO

