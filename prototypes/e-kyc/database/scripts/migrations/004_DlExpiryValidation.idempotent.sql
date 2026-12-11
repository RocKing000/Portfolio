BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205135241_DlExpiryValidation'
)
BEGIN
    ALTER TABLE [DocumentOcrResults] ADD [ExpiryCode] nvarchar(64) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205135241_DlExpiryValidation'
)
BEGIN
    ALTER TABLE [DocumentOcrResults] ADD [ExpiryDate] date NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205135241_DlExpiryValidation'
)
BEGIN
    ALTER TABLE [DocumentOcrResults] ADD [ExpiryDecidedAt] datetimeoffset NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205135241_DlExpiryValidation'
)
BEGIN
    ALTER TABLE [DocumentOcrResults] ADD [ExpiryDecidedBy] nvarchar(64) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205135241_DlExpiryValidation'
)
BEGIN
    ALTER TABLE [DocumentOcrResults] ADD [ExpiryEvaluatedOn] date NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205135241_DlExpiryValidation'
)
BEGIN
    ALTER TABLE [DocumentOcrResults] ADD [ExpiryStatus] nvarchar(16) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205135241_DlExpiryValidation'
)
BEGIN
    ALTER TABLE [DocumentOcrResults] ADD [ExpiryTimeZone] nvarchar(64) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205135241_DlExpiryValidation'
)
BEGIN
    ALTER TABLE [DocumentOcrResults] ADD [RejectReasonsJson] nvarchar(1024) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205135241_DlExpiryValidation'
)
BEGIN
    EXEC(N'UPDATE [DocumentOcrResults] SET [ExpiryStatus] = ''UNRESOLVED'', [ExpiryCode] = ''EXPIRY_NOT_EVALUATED'',
        [ExpiryDecidedBy] = ''migration:R1'', [ExpiryDecidedAt] = SYSDATETIMEOFFSET()
    WHERE [DocumentType] = ''DRIVING_LICENSE'' AND [ExpiryStatus] IS NULL;');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205135241_DlExpiryValidation'
)
BEGIN
    EXEC(N'CREATE TRIGGER [TR_DocumentOcrResults_ExpiredIsFinal] ON [DocumentOcrResults] AFTER UPDATE AS
    BEGIN
        SET NOCOUNT ON;
        IF EXISTS (SELECT 1 FROM deleted d JOIN inserted i ON i.[Id] = d.[Id]
                   WHERE d.[ExpiryStatus] = ''EXPIRED''
                     AND (i.[ExpiryStatus] IS NULL OR i.[ExpiryStatus] <> ''EXPIRED''
                          OR ISNULL(i.[ExpiryDate], ''00010101'') <> ISNULL(d.[ExpiryDate], ''00010101'')))
            THROW 51003, ''An EXPIRED document status is final and cannot be changed.'', 1;
    END');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205135241_DlExpiryValidation'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261205135241_DlExpiryValidation', N'10.0.15');
END;

COMMIT;
GO

