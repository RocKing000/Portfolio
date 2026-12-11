BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210072333_LivenessStreamProgress'
)
BEGIN
    ALTER TABLE [LivenessAttempts] ADD [ProgressJson] nvarchar(2000) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261210072333_LivenessStreamProgress'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261210072333_LivenessStreamProgress', N'10.0.15');
END;

COMMIT;
GO

