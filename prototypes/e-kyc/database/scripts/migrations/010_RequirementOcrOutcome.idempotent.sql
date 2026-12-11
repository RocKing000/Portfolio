BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261207071753_RequirementOcrOutcome'
)
BEGIN
    ALTER TABLE [DocumentOcrResults] ADD [OutcomeReasonsJson] nvarchar(1024) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261207071753_RequirementOcrOutcome'
)
BEGIN
    ALTER TABLE [DocumentOcrResults] ADD [RequirementOutcome] nvarchar(16) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261207071753_RequirementOcrOutcome'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261207071753_RequirementOcrOutcome', N'10.0.15');
END;

COMMIT;
GO

