BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    ALTER TABLE [WorkflowVersions] ADD [UsesRequirements] bit NOT NULL DEFAULT CAST(0 AS bit);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    ALTER TABLE [WorkflowDefinitions] ADD [IsDefault] bit NOT NULL DEFAULT CAST(0 AS bit);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    ALTER TABLE [DocumentOcrResults] ADD [RequirementKey] nvarchar(64) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    ALTER TABLE [CapturedEvidence] ADD [RequirementKey] nvarchar(64) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    ALTER TABLE [CapturedEvidence] ADD [SideKey] nvarchar(32) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    CREATE TABLE [SessionRequirementProgress] (
        [Id] uniqueidentifier NOT NULL,
        [KycSessionId] uniqueidentifier NOT NULL,
        [RequirementKey] nvarchar(64) NOT NULL,
        [SideKey] nvarchar(32) NOT NULL,
        [ExpectedDocumentType] nvarchar(32) NOT NULL,
        [Status] nvarchar(40) NOT NULL,
        [AttemptsUsed] int NOT NULL,
        [CurrentEvidenceId] uniqueidentifier NULL,
        [LastReasonCode] nvarchar(64) NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        [UpdatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_SessionRequirementProgress] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_SessionRequirementProgress_CapturedEvidence_CurrentEvidenceId] FOREIGN KEY ([CurrentEvidenceId]) REFERENCES [CapturedEvidence] ([Id]) ON DELETE NO ACTION,
        CONSTRAINT [FK_SessionRequirementProgress_KycSessions_KycSessionId] FOREIGN KEY ([KycSessionId]) REFERENCES [KycSessions] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    CREATE TABLE [WorkflowRequirements] (
        [Id] uniqueidentifier NOT NULL,
        [WorkflowVersionId] uniqueidentifier NOT NULL,
        [Key] nvarchar(64) NOT NULL,
        [Name] nvarchar(120) NOT NULL,
        [DocumentType] nvarchar(40) NOT NULL,
        [IsRequired] bit NOT NULL,
        [DisplayOrder] int NOT NULL,
        [Instructions] nvarchar(500) NULL,
        [AlternativeGroup] nvarchar(64) NULL,
        [MinOcrConfidence] decimal(5,4) NULL,
        [MinImageQuality] decimal(5,4) NULL,
        [RecaptureAllowed] bit NOT NULL,
        [MaxAttempts] int NOT NULL,
        [OcrProfile] nvarchar(32) NOT NULL,
        [RequiredFieldsJson] nvarchar(1024) NULL,
        [ValidationPolicy] nvarchar(32) NOT NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        [UpdatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_WorkflowRequirements] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_WorkflowRequirements_WorkflowVersions_WorkflowVersionId] FOREIGN KEY ([WorkflowVersionId]) REFERENCES [WorkflowVersions] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    CREATE TABLE [WorkflowRequirementSides] (
        [Id] uniqueidentifier NOT NULL,
        [RequirementId] uniqueidentifier NOT NULL,
        [SideKey] nvarchar(32) NOT NULL,
        [Label] nvarchar(80) NOT NULL,
        [Instruction] nvarchar(300) NULL,
        [Sequence] int NOT NULL,
        [IsRequired] bit NOT NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        [UpdatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_WorkflowRequirementSides] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_WorkflowRequirementSides_WorkflowRequirements_RequirementId] FOREIGN KEY ([RequirementId]) REFERENCES [WorkflowRequirements] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    CREATE INDEX [IX_SessionRequirementProgress_CurrentEvidenceId] ON [SessionRequirementProgress] ([CurrentEvidenceId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    CREATE UNIQUE INDEX [IX_SessionRequirementProgress_KycSessionId_RequirementKey_SideKey] ON [SessionRequirementProgress] ([KycSessionId], [RequirementKey], [SideKey]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    CREATE INDEX [IX_WorkflowRequirements_WorkflowVersionId_DisplayOrder] ON [WorkflowRequirements] ([WorkflowVersionId], [DisplayOrder]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    CREATE UNIQUE INDEX [IX_WorkflowRequirements_WorkflowVersionId_Key] ON [WorkflowRequirements] ([WorkflowVersionId], [Key]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    CREATE UNIQUE INDEX [IX_WorkflowRequirementSides_RequirementId_Sequence] ON [WorkflowRequirementSides] ([RequirementId], [Sequence]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    CREATE UNIQUE INDEX [IX_WorkflowRequirementSides_RequirementId_SideKey] ON [WorkflowRequirementSides] ([RequirementId], [SideKey]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    EXEC(N'UPDATE [WorkflowDefinitions] SET [IsDefault] = 1 WHERE [Code] = N''STANDARD_KYC'' AND NOT EXISTS (SELECT 1 FROM [WorkflowDefinitions] WHERE [IsDefault] = 1);');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206150448_WorkflowRequirements'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261206150448_WorkflowRequirements', N'10.0.15');
END;

COMMIT;
GO

