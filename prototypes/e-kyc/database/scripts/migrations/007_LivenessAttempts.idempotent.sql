BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206115341_LivenessAttempts'
)
BEGIN
    CREATE TABLE [LivenessAttempts] (
        [Id] uniqueidentifier NOT NULL,
        [KycSessionId] uniqueidentifier NOT NULL,
        [AttemptNumber] int NOT NULL,
        [ChallengeId] uniqueidentifier NOT NULL,
        [ChallengeSequence] nvarchar(64) NOT NULL,
        [State] nvarchar(40) NOT NULL,
        [IssuedAt] datetimeoffset NOT NULL,
        [ExpiresAt] datetimeoffset NOT NULL,
        [SubmittedAt] datetimeoffset NULL,
        [CompletedAt] datetimeoffset NULL,
        [FrameCount] int NOT NULL,
        [Outcome] nvarchar(24) NULL,
        [ReasonCodesJson] nvarchar(512) NULL,
        [PolicyVersion] nvarchar(32) NOT NULL,
        [DetectorId] nvarchar(32) NULL,
        [PadModelId] nvarchar(64) NULL,
        [PadModelVersion] nvarchar(32) NULL,
        [ConfidenceJson] nvarchar(512) NULL,
        [ChallengeCompleted] bit NOT NULL,
        [DurationMs] int NULL,
        [EvidenceId] uniqueidentifier NULL,
        [RowVersion] rowversion NOT NULL,
        CONSTRAINT [PK_LivenessAttempts] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_LivenessAttempts_KycSessions_KycSessionId] FOREIGN KEY ([KycSessionId]) REFERENCES [KycSessions] ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206115341_LivenessAttempts'
)
BEGIN
    CREATE UNIQUE INDEX [IX_LivenessAttempts_ChallengeId] ON [LivenessAttempts] ([ChallengeId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206115341_LivenessAttempts'
)
BEGIN
    CREATE UNIQUE INDEX [IX_LivenessAttempts_KycSessionId_AttemptNumber] ON [LivenessAttempts] ([KycSessionId], [AttemptNumber]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206115341_LivenessAttempts'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261206115341_LivenessAttempts', N'10.0.15');
END;

COMMIT;
GO

