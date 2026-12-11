IF OBJECT_ID(N'[__EFMigrationsHistory]') IS NULL
BEGIN
    CREATE TABLE [__EFMigrationsHistory] (
        [MigrationId] nvarchar(150) NOT NULL,
        [ProductVersion] nvarchar(32) NOT NULL,
        CONSTRAINT [PK___EFMigrationsHistory] PRIMARY KEY ([MigrationId])
    );
END;
GO

BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE TABLE [AdminAuditLogs] (
        [Id] bigint NOT NULL IDENTITY,
        [UserId] uniqueidentifier NULL,
        [UserName] nvarchar(64) NOT NULL,
        [Action] nvarchar(64) NOT NULL,
        [EntityType] nvarchar(64) NOT NULL,
        [EntityId] nvarchar(64) NULL,
        [PreviousValue] nvarchar(max) NULL,
        [NewValue] nvarchar(max) NULL,
        [IpAddress] nvarchar(64) NULL,
        [Timestamp] datetimeoffset NOT NULL,
        CONSTRAINT [PK_AdminAuditLogs] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE TABLE [Roles] (
        [Id] uniqueidentifier NOT NULL,
        [Name] nvarchar(64) NOT NULL,
        [Description] nvarchar(256) NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        [UpdatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_Roles] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE TABLE [Users] (
        [Id] uniqueidentifier NOT NULL,
        [UserName] nvarchar(64) NOT NULL,
        [NormalizedUserName] nvarchar(64) NOT NULL,
        [DisplayName] nvarchar(128) NOT NULL,
        [PasswordHash] nvarchar(512) NOT NULL,
        [SecurityStamp] nvarchar(64) NOT NULL,
        [IsActive] bit NOT NULL,
        [FailedLoginCount] int NOT NULL,
        [LockoutEndsAt] datetimeoffset NULL,
        [LastLoginAt] datetimeoffset NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        [UpdatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_Users] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE TABLE [WorkflowDefinitions] (
        [Id] uniqueidentifier NOT NULL,
        [Code] nvarchar(64) NOT NULL,
        [Name] nvarchar(128) NOT NULL,
        [Description] nvarchar(512) NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        [UpdatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_WorkflowDefinitions] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE TABLE [UserRoles] (
        [UserId] uniqueidentifier NOT NULL,
        [RoleId] uniqueidentifier NOT NULL,
        [AssignedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_UserRoles] PRIMARY KEY ([UserId], [RoleId]),
        CONSTRAINT [FK_UserRoles_Roles_RoleId] FOREIGN KEY ([RoleId]) REFERENCES [Roles] ([Id]) ON DELETE CASCADE,
        CONSTRAINT [FK_UserRoles_Users_UserId] FOREIGN KEY ([UserId]) REFERENCES [Users] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE TABLE [WorkflowVersions] (
        [Id] uniqueidentifier NOT NULL,
        [WorkflowDefinitionId] uniqueidentifier NOT NULL,
        [VersionNumber] int NOT NULL,
        [Status] nvarchar(40) NOT NULL,
        [Notes] nvarchar(512) NULL,
        [CreatedByUserId] uniqueidentifier NULL,
        [PublishedByUserId] uniqueidentifier NULL,
        [PublishedAt] datetimeoffset NULL,
        [BasedOnVersionId] uniqueidentifier NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        [UpdatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_WorkflowVersions] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_WorkflowVersions_WorkflowDefinitions_WorkflowDefinitionId] FOREIGN KEY ([WorkflowDefinitionId]) REFERENCES [WorkflowDefinitions] ([Id]) ON DELETE NO ACTION
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE TABLE [KycSessions] (
        [Id] uniqueidentifier NOT NULL,
        [Reference] nvarchar(32) NOT NULL,
        [WorkflowVersionId] uniqueidentifier NOT NULL,
        [WorkflowVersionNumber] int NOT NULL,
        [ConfigurationSnapshotJson] nvarchar(max) NOT NULL,
        [StationProgressJson] nvarchar(max) NOT NULL,
        [Status] nvarchar(40) NOT NULL,
        [CurrentStation] nvarchar(40) NOT NULL,
        [Outcome] nvarchar(40) NOT NULL,
        [ProgressPercent] int NOT NULL,
        [ManualReviewRequired] bit NOT NULL,
        [DocumentType] nvarchar(32) NULL,
        [StatusMessage] nvarchar(256) NULL,
        [AccessTokenHash] nvarchar(128) NOT NULL,
        [ClientIp] nvarchar(64) NULL,
        [StartedAt] datetimeoffset NULL,
        [CompletedAt] datetimeoffset NULL,
        [RowVersion] rowversion NOT NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        [UpdatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_KycSessions] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_KycSessions_WorkflowVersions_WorkflowVersionId] FOREIGN KEY ([WorkflowVersionId]) REFERENCES [WorkflowVersions] ([Id]) ON DELETE NO ACTION
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE TABLE [WorkflowStations] (
        [Id] uniqueidentifier NOT NULL,
        [WorkflowVersionId] uniqueidentifier NOT NULL,
        [StationKey] nvarchar(40) NOT NULL,
        [Sequence] int NOT NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        [UpdatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_WorkflowStations] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_WorkflowStations_WorkflowVersions_WorkflowVersionId] FOREIGN KEY ([WorkflowVersionId]) REFERENCES [WorkflowVersions] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE TABLE [CapturedEvidence] (
        [Id] uniqueidentifier NOT NULL,
        [KycSessionId] uniqueidentifier NOT NULL,
        [EvidenceType] nvarchar(40) NOT NULL,
        [StorageKey] nvarchar(260) NOT NULL,
        [ContentType] nvarchar(32) NOT NULL,
        [SizeBytes] bigint NOT NULL,
        [Sha256] nvarchar(64) NOT NULL,
        [Attempt] int NOT NULL,
        [IsCurrent] bit NOT NULL,
        [CapturedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_CapturedEvidence] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_CapturedEvidence_KycSessions_KycSessionId] FOREIGN KEY ([KycSessionId]) REFERENCES [KycSessions] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE TABLE [KycSessionEvents] (
        [Id] bigint NOT NULL IDENTITY,
        [KycSessionId] uniqueidentifier NOT NULL,
        [EventType] nvarchar(40) NOT NULL,
        [Station] nvarchar(40) NULL,
        [Message] nvarchar(512) NULL,
        [DataJson] nvarchar(max) NULL,
        [OccurredAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_KycSessionEvents] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_KycSessionEvents_KycSessions_KycSessionId] FOREIGN KEY ([KycSessionId]) REFERENCES [KycSessions] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE TABLE [VerificationResults] (
        [Id] uniqueidentifier NOT NULL,
        [KycSessionId] uniqueidentifier NOT NULL,
        [Station] nvarchar(40) NOT NULL,
        [CheckType] nvarchar(40) NOT NULL,
        [Status] nvarchar(40) NOT NULL,
        [Score] decimal(5,4) NULL,
        [Threshold] decimal(5,4) NULL,
        [IsMock] bit NOT NULL,
        [Attempt] int NOT NULL,
        [IsCurrent] bit NOT NULL,
        [Summary] nvarchar(256) NULL,
        [ResultJson] nvarchar(max) NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_VerificationResults] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_VerificationResults_KycSessions_KycSessionId] FOREIGN KEY ([KycSessionId]) REFERENCES [KycSessions] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE TABLE [StationConfigurations] (
        [Id] uniqueidentifier NOT NULL,
        [WorkflowStationId] uniqueidentifier NOT NULL,
        [Title] nvarchar(80) NOT NULL,
        [Instructions] nvarchar(500) NOT NULL,
        [IsEnabled] bit NOT NULL,
        [CaptureType] nvarchar(40) NOT NULL,
        [RequireBackSide] bit NOT NULL,
        [OcrEnabled] bit NOT NULL,
        [FraudCheckEnabled] bit NOT NULL,
        [FaceMatchEnabled] bit NOT NULL,
        [LivenessEnabled] bit NOT NULL,
        [MinConfidence] decimal(5,4) NOT NULL,
        [LivenessThreshold] decimal(5,4) NOT NULL,
        [MaxRetries] int NOT NULL,
        [TimeoutSeconds] int NOT NULL,
        [FailureAction] nvarchar(40) NOT NULL,
        [AlwaysRequireManualReview] bit NOT NULL,
        [CreatedAt] datetimeoffset NOT NULL,
        [UpdatedAt] datetimeoffset NOT NULL,
        CONSTRAINT [PK_StationConfigurations] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_StationConfigurations_WorkflowStations_WorkflowStationId] FOREIGN KEY ([WorkflowStationId]) REFERENCES [WorkflowStations] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_AdminAuditLogs_EntityType_EntityId] ON [AdminAuditLogs] ([EntityType], [EntityId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_AdminAuditLogs_Timestamp] ON [AdminAuditLogs] ([Timestamp]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_CapturedEvidence_KycSessionId_EvidenceType_IsCurrent] ON [CapturedEvidence] ([KycSessionId], [EvidenceType], [IsCurrent]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_KycSessionEvents_EventType] ON [KycSessionEvents] ([EventType]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_KycSessionEvents_KycSessionId_OccurredAt] ON [KycSessionEvents] ([KycSessionId], [OccurredAt]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_KycSessions_CreatedAt] ON [KycSessions] ([CreatedAt]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE UNIQUE INDEX [IX_KycSessions_Reference] ON [KycSessions] ([Reference]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_KycSessions_Status] ON [KycSessions] ([Status]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_KycSessions_WorkflowVersionId] ON [KycSessions] ([WorkflowVersionId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE UNIQUE INDEX [IX_Roles_Name] ON [Roles] ([Name]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE UNIQUE INDEX [IX_StationConfigurations_WorkflowStationId] ON [StationConfigurations] ([WorkflowStationId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_UserRoles_RoleId] ON [UserRoles] ([RoleId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE UNIQUE INDEX [IX_Users_NormalizedUserName] ON [Users] ([NormalizedUserName]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_VerificationResults_KycSessionId_CheckType] ON [VerificationResults] ([KycSessionId], [CheckType]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE UNIQUE INDEX [IX_WorkflowDefinitions_Code] ON [WorkflowDefinitions] ([Code]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE UNIQUE INDEX [IX_WorkflowStations_WorkflowVersionId_Sequence] ON [WorkflowStations] ([WorkflowVersionId], [Sequence]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE UNIQUE INDEX [IX_WorkflowStations_WorkflowVersionId_StationKey] ON [WorkflowStations] ([WorkflowVersionId], [StationKey]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_WorkflowVersions_WorkflowDefinitionId_Status] ON [WorkflowVersions] ([WorkflowDefinitionId], [Status]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    CREATE UNIQUE INDEX [IX_WorkflowVersions_WorkflowDefinitionId_VersionNumber] ON [WorkflowVersions] ([WorkflowDefinitionId], [VersionNumber]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205073756_InitialCreate'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261205073756_InitialCreate', N'10.0.15');
END;

COMMIT;
GO

