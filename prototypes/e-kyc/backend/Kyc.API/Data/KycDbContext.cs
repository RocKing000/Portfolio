using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Workflow;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Data;

public class KycDbContext(DbContextOptions<KycDbContext> options, TimeProvider clock) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<UserRole> UserRoles => Set<UserRole>();
    public DbSet<WorkflowDefinition> WorkflowDefinitions => Set<WorkflowDefinition>();
    public DbSet<WorkflowVersion> WorkflowVersions => Set<WorkflowVersion>();
    public DbSet<WorkflowStation> WorkflowStations => Set<WorkflowStation>();
    public DbSet<WorkflowDocumentRequirement> WorkflowRequirements => Set<WorkflowDocumentRequirement>();
    public DbSet<WorkflowRequirementSide> WorkflowRequirementSides => Set<WorkflowRequirementSide>();
    public DbSet<SessionRequirementProgress> SessionRequirementProgress => Set<SessionRequirementProgress>();
    public DbSet<StationConfiguration> StationConfigurations => Set<StationConfiguration>();
    public DbSet<KycSession> KycSessions => Set<KycSession>();
    public DbSet<KycSessionEvent> KycSessionEvents => Set<KycSessionEvent>();
    public DbSet<CapturedEvidence> CapturedEvidence => Set<CapturedEvidence>();
    public DbSet<VerificationResult> VerificationResults => Set<VerificationResult>();
    public DbSet<AdminAuditLog> AdminAuditLogs => Set<AdminAuditLog>();
    public DbSet<ReviewRecord> ReviewRecords => Set<ReviewRecord>();
    public DbSet<DecisionEventRecord> DecisionEvents => Set<DecisionEventRecord>();
    public DbSet<AssessmentRecord> AssessmentRecords => Set<AssessmentRecord>();
    public DbSet<DocumentOcrResult> DocumentOcrResults => Set<DocumentOcrResult>();
    public DbSet<DocumentOcrField> DocumentOcrFields => Set<DocumentOcrField>();
    public DbSet<RestrictedIdentifier> RestrictedIdentifiers => Set<RestrictedIdentifier>();
    public DbSet<DocumentOcrText> DocumentOcrTexts => Set<DocumentOcrText>();
    public DbSet<CasePurge> CasePurges => Set<CasePurge>();
    public DbSet<ExpiredEvidencePurge> ExpiredEvidencePurges => Set<ExpiredEvidencePurge>();
    public DbSet<WorkTask> WorkTasks => Set<WorkTask>();
    public DbSet<ImageQualityComparison> ImageQualityComparisons => Set<ImageQualityComparison>();
    public DbSet<LivenessAttempt> LivenessAttempts => Set<LivenessAttempt>();
    public DbSet<FaceMatchAttempt> FaceMatchAttempts => Set<FaceMatchAttempt>();
    public DbSet<DocumentPortrait> DocumentPortraits => Set<DocumentPortrait>();
    public DbSet<FaceComparison> FaceComparisons => Set<FaceComparison>();
    public DbSet<WorkTaskDependency> WorkTaskDependencies => Set<WorkTaskDependency>();
    public DbSet<WorkTaskAttempt> WorkTaskAttempts => Set<WorkTaskAttempt>();
    public DbSet<WorkTaskEvent> WorkTaskEvents => Set<WorkTaskEvent>();
    public DbSet<TaskOperation> TaskOperations => Set<TaskOperation>();
    public DbSet<TaskOutboxMessage> TaskOutbox => Set<TaskOutboxMessage>();
    public DbSet<TaskWorkerRegistration> TaskWorkers => Set<TaskWorkerRegistration>();
    public DbSet<DocumentRouteSelection> RouteSelections => Set<DocumentRouteSelection>();
    public DbSet<DocumentIdentificationAttempt> IdentificationAttempts => Set<DocumentIdentificationAttempt>();
    public DbSet<CaptureRequest> CaptureRequests => Set<CaptureRequest>();

    /// <summary>Database triggers that make the audit tables append-only (created by migration).</summary>
    public const string AuditTrigger = "TR_AdminAuditLogs_AppendOnly";
    public const string ReviewTrigger = "TR_ReviewRecords_AppendOnly";
    public const string DecisionEventTrigger = "TR_DecisionEvents_AppendOnly";
    public const string AssessmentTrigger = "TR_AssessmentRecords_AppendOnly";
    public const string RouteSelectionTrigger = "TR_DocumentRouteSelections_AppendOnly";
    public const string IdentificationAttemptTrigger = "TR_DocumentIdentificationAttempts_AppendOnly";
    public const string CaptureRequestTrigger = "TR_CaptureRequests_AppendOnly";
    /// <summary>Rule R1: an EXPIRED document status cannot be changed (created by migration DlExpiryValidation).</summary>
    public const string ExpiredIsFinalTrigger = "TR_DocumentOcrResults_ExpiredIsFinal";

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        // Store every enum as readable text.
        builder.Properties<Enum>().HaveConversion<string>().HaveMaxLength(40);
        builder.Properties<decimal>().HavePrecision(5, 4);
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        ConfigureTasks(b);
        b.Entity<ImageQualityComparison>(e =>
        {
            e.HasIndex(x => new { x.EvidenceId, x.ImplementationVersion, x.ConfigVersion }).IsUnique();
            e.HasIndex(x => new { x.Status, x.CreatedAt });
            e.HasIndex(x => x.KycSessionId);
            e.HasIndex(x => x.ShadowTaskId);
            e.HasOne<KycSession>().WithMany().HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.NoAction);
        });
        b.Entity<LivenessAttempt>(e =>
        {
            e.HasIndex(x => new { x.KycSessionId, x.AttemptNumber }).IsUnique();
            e.HasIndex(x => x.ChallengeId).IsUnique();
            e.HasOne<KycSession>().WithMany().HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.NoAction);
        });
        b.Entity<DocumentPortrait>(e => e.HasIndex(x => new { x.KycSessionId, x.SourceKey }));
        b.Entity<FaceComparison>(e =>
        {
            e.HasIndex(x => x.IdempotencyKey).IsUnique().HasFilter("[IdempotencyKey] IS NOT NULL");
            e.HasIndex(x => new { x.KycSessionId, x.IsCurrent });
        });
        b.Entity<FaceMatchAttempt>(e =>
        {
            e.HasIndex(x => x.IdempotencyKey).IsUnique().HasFilter("[IdempotencyKey] IS NOT NULL");
            e.HasIndex(x => new { x.KycSessionId, x.CreatedAt });
            e.HasOne<KycSession>().WithMany().HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.NoAction);
        });
        b.Entity<User>(e =>
        {
            e.HasIndex(x => x.NormalizedUserName).IsUnique();
            e.HasIndex(x => x.PersonReference);
        });
        b.Entity<Role>(e => e.HasIndex(x => x.Name).IsUnique());
        b.Entity<UserRole>(e =>
        {
            e.HasKey(x => new { x.UserId, x.RoleId });
            e.HasOne(x => x.User).WithMany(u => u.UserRoles).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Role).WithMany(r => r.UserRoles).HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<WorkflowDefinition>(e => e.HasIndex(x => x.Code).IsUnique());
        b.Entity<WorkflowVersion>(e =>
        {
            e.HasOne(x => x.WorkflowDefinition).WithMany(d => d.Versions)
                .HasForeignKey(x => x.WorkflowDefinitionId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.WorkflowDefinitionId, x.VersionNumber }).IsUnique();
            e.HasIndex(x => new { x.WorkflowDefinitionId, x.Status });
        });
        b.Entity<WorkflowDocumentRequirement>(e =>
        {
            e.HasOne(x => x.WorkflowVersion).WithMany(v => v.Requirements)
                .HasForeignKey(x => x.WorkflowVersionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.WorkflowVersionId, x.Key }).IsUnique();
            e.HasIndex(x => new { x.WorkflowVersionId, x.DisplayOrder });
            e.Property(x => x.MinOcrConfidence).HasPrecision(5, 4);
            e.Property(x => x.MinImageQuality).HasPrecision(5, 4);
        });
        b.Entity<WorkflowRequirementSide>(e =>
        {
            e.HasOne(x => x.Requirement).WithMany(r => r.Sides)
                .HasForeignKey(x => x.RequirementId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.RequirementId, x.SideKey }).IsUnique();
            e.HasIndex(x => new { x.RequirementId, x.Sequence }).IsUnique();
        });
        b.Entity<SessionRequirementProgress>(e =>
        {
            e.HasOne(x => x.KycSession).WithMany().HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.KycSessionId, x.RequirementKey, x.SideKey }).IsUnique();
            e.HasOne<CapturedEvidence>().WithMany().HasForeignKey(x => x.CurrentEvidenceId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<WorkflowStation>(e =>
        {
            e.HasOne(x => x.WorkflowVersion).WithMany(v => v.Stations)
                .HasForeignKey(x => x.WorkflowVersionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.WorkflowVersionId, x.StationKey }).IsUnique();
            e.HasIndex(x => new { x.WorkflowVersionId, x.Sequence }).IsUnique();
            e.HasOne(x => x.Configuration).WithOne(c => c.WorkflowStation)
                .HasForeignKey<StationConfiguration>(c => c.WorkflowStationId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<StationConfiguration>(e => e.HasIndex(x => x.WorkflowStationId).IsUnique());

        b.Entity<KycSession>(e =>
        {
            e.HasIndex(x => x.Reference).IsUnique();
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => new { x.ReviewStatus, x.CompletedAt });
            e.HasIndex(x => new { x.Status, x.UpdatedAt });
            e.HasOne(x => x.WorkflowVersion).WithMany()
                .HasForeignKey(x => x.WorkflowVersionId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<KycSessionEvent>(e =>
        {
            e.HasOne(x => x.KycSession).WithMany(s => s.Events).HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.KycSessionId, x.OccurredAt });
            e.HasIndex(x => x.EventType);
        });
        b.Entity<CapturedEvidence>(e =>
        {
            e.HasOne(x => x.KycSession).WithMany(s => s.Evidence).HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.KycSessionId, x.EvidenceType, x.IsCurrent });
            e.HasIndex(x => x.DeletedAt);
        });
        b.Entity<VerificationResult>(e =>
        {
            e.HasOne(x => x.KycSession).WithMany(s => s.VerificationResults).HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.KycSessionId, x.CheckType });
        });
        b.Entity<AdminAuditLog>(e =>
        {
            e.ToTable(t => t.HasTrigger(AuditTrigger));
            e.HasIndex(x => x.Timestamp);
            e.HasIndex(x => new { x.EntityType, x.EntityId });
        });
        b.Entity<ReviewRecord>(e =>
        {
            e.ToTable(t => t.HasTrigger(ReviewTrigger));
            // Restrict (not cascade): review history must outlive anything else.
            e.HasOne(x => x.KycSession).WithMany(s => s.ReviewRecords).HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.KycSessionId, x.CreatedAt });
        });
        b.Entity<DecisionEventRecord>(e =>
        {
            e.ToTable("DecisionEvents", t => t.HasTrigger(DecisionEventTrigger));
            // Restrict, as for review records: the decision record outlives anything else.
            e.HasOne(x => x.KycSession).WithMany().HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.EventId).IsUnique();
            e.HasIndex(x => new { x.KycSessionId, x.Id });
        });
        b.Entity<AssessmentRecord>(e =>
        {
            e.ToTable("AssessmentRecords", t => t.HasTrigger(AssessmentTrigger));
            // Restrict, as for decision events: the assessments a decision rested on outlive anything else.
            e.HasOne(x => x.KycSession).WithMany().HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.AssessmentId).IsUnique();
            e.HasIndex(x => new { x.KycSessionId, x.SubjectKey, x.Revision }).IsUnique();
        });
        ConfigureOcr(b);
        ConfigureRouting(b);
    }

    private static void ConfigureRouting(ModelBuilder b)
    {
        b.Entity<DocumentRouteSelection>(e =>
        {
            e.ToTable("DocumentRouteSelections", t =>
            {
                t.HasTrigger(RouteSelectionTrigger);
                // The chain: a root has no predecessor; every later selection names the one immediately before it.
                t.HasCheckConstraint("CK_DocumentRouteSelections_Chain",
                    "([Seq] = 1 AND [PrevSeq] IS NULL AND [SupersedesSelectionId] IS NULL) OR " +
                    "([Seq] > 1 AND [PrevSeq] = [Seq] - 1 AND [SupersedesSelectionId] IS NOT NULL)");
            });
            e.HasOne<KycSession>().WithMany().HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.Restrict);
            // One selection per sequence number: one root (Seq 1), no two selections competing for the same place.
            e.HasAlternateKey(x => new { x.KycSessionId, x.RequirementKey, x.Seq });
            e.HasAlternateKey(x => new { x.KycSessionId, x.RequirementKey, x.Id, x.Seq });
            // Same session and requirement, and the predecessor's own Seq must be PrevSeq: this one composite key does both.
            e.HasOne<DocumentRouteSelection>().WithMany()
                .HasForeignKey(x => new { x.KycSessionId, x.RequirementKey, x.SupersedesSelectionId, x.PrevSeq })
                .HasPrincipalKey(x => new { x.KycSessionId, x.RequirementKey, x.Id, x.Seq })
                .OnDelete(DeleteBehavior.Restrict);
            // One successor per selection: no fork.
            e.HasIndex(x => new { x.KycSessionId, x.RequirementKey, x.SupersedesSelectionId }).IsUnique()
                .HasFilter("[SupersedesSelectionId] IS NOT NULL").HasDatabaseName("IX_DocumentRouteSelections_OneSuccessor");
            // One selection per completed identification: two outcomes cannot establish competing selections.
            e.HasIndex(x => x.IdentificationAttemptId).IsUnique().HasDatabaseName("IX_DocumentRouteSelections_OnePerAttempt");
            e.HasOne<DocumentIdentificationAttempt>().WithMany().HasForeignKey(x => x.IdentificationAttemptId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<CapturedEvidence>().WithMany().HasForeignKey(x => x.PrimaryEvidenceId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<DocumentIdentificationAttempt>(e =>
        {
            e.ToTable("DocumentIdentificationAttempts", t =>
            {
                t.HasTrigger(IdentificationAttemptTrigger);
                t.HasCheckConstraint("CK_DocumentIdentificationAttempts_Kind",
                    "([IsCompleted] = 1 AND [Outcome] IS NOT NULL AND [TechnicalFailure] IS NULL) OR " +
                    "([IsCompleted] = 0 AND [Outcome] IS NULL AND [TechnicalFailure] IS NOT NULL)");
            });
            e.HasOne<KycSession>().WithMany().HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<CapturedEvidence>().WithMany().HasForeignKey(x => x.EvidenceId).OnDelete(DeleteBehavior.Restrict);
            // Retries are allowed: attempts are numbered per evidence. There is deliberately no unique EvidenceId.
            e.HasIndex(x => new { x.EvidenceId, x.AttemptSeq }).IsUnique();
            // ...but only one attempt per evidence may be a completed outcome.
            e.HasIndex(x => x.EvidenceId).IsUnique().HasFilter("[IsCompleted] = 1").HasDatabaseName("IX_DocumentIdentificationAttempts_OneCompleted");
            e.HasIndex(x => new { x.KycSessionId, x.RequirementKey, x.CreatedAt });
        });
        b.Entity<CaptureRequest>(e =>
        {
            e.ToTable("CaptureRequests", t => t.HasTrigger(CaptureRequestTrigger));
            e.HasOne<KycSession>().WithMany().HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.KycSessionId, x.IdempotencyKey }).IsUnique().HasDatabaseName("IX_CaptureRequests_SessionKey");
        });
        // The evidence, progress and OCR rows point at a selection; they are never deleted by deleting one (selections are append-only).
        b.Entity<CapturedEvidence>(e =>
        {
            e.HasOne<DocumentRouteSelection>().WithMany().HasForeignKey(x => x.RouteSelectionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<DocumentIdentificationAttempt>().WithMany().HasForeignKey(x => x.IdentificationAttemptId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<SessionRequirementProgress>(e =>
            e.HasOne<DocumentRouteSelection>().WithMany().HasForeignKey(x => x.RouteSelectionId).OnDelete(DeleteBehavior.Restrict));
        b.Entity<DocumentOcrResult>(e =>
        {
            e.HasOne<DocumentRouteSelection>().WithMany().HasForeignKey(x => x.RouteSelectionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<DocumentIdentificationAttempt>().WithMany().HasForeignKey(x => x.IdentificationAttemptId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureOcr(ModelBuilder b)
    {
        b.Entity<DocumentOcrResult>(e =>
        {
            e.ToTable(t => t.HasTrigger(ExpiredIsFinalTrigger));
            e.HasOne(x => x.KycSession).WithMany().HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.Cascade);
            // One analysis per capture attempt and front image: reprocessing reuses it instead of re-running OCR.
            e.HasIndex(x => new { x.KycSessionId, x.Attempt, x.FrontEvidenceId }).IsUnique();
            e.HasIndex(x => new { x.KycSessionId, x.IsCurrent });
        });
        b.Entity<DocumentOcrField>(e =>
        {
            e.HasOne(x => x.DocumentOcrResult).WithMany(r => r.Fields).HasForeignKey(x => x.DocumentOcrResultId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.DocumentOcrResultId, x.FieldName }).IsUnique();
        });
        b.Entity<CasePurge>(e =>
        {
            e.HasOne(x => x.KycSession).WithMany().HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.KycSessionId).IsUnique();
            e.HasIndex(x => x.NextAttemptAt);
        });
        b.Entity<ExpiredEvidencePurge>(e =>
        {
            e.HasOne(x => x.KycSession).WithMany().HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.KycSessionId).IsUnique();
            e.HasIndex(x => x.NextAttemptAt);
        });
        b.Entity<DocumentOcrText>(e =>
        {
            e.HasOne(x => x.DocumentOcrResult).WithMany().HasForeignKey(x => x.DocumentOcrResultId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.DocumentOcrResultId).IsUnique();
            e.HasIndex(x => x.KycSessionId);
            e.Property(x => x.KeyId).HasMaxLength(8);
            e.Property(x => x.MaskedNonce).HasMaxLength(12);
            e.Property(x => x.MaskedTag).HasMaxLength(16);
            e.Property(x => x.UnmaskedNonce).HasMaxLength(12);
            e.Property(x => x.UnmaskedTag).HasMaxLength(16);
        });
        b.Entity<RestrictedIdentifier>(e =>
        {
            e.HasOne(x => x.DocumentOcrResult).WithMany().HasForeignKey(x => x.DocumentOcrResultId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.DocumentOcrResultId, x.FieldName }).IsUnique();
            e.HasIndex(x => x.KycSessionId);
            e.Property(x => x.KeyId).HasMaxLength(8);
            e.Property(x => x.Nonce).HasMaxLength(12);
            e.Property(x => x.Tag).HasMaxLength(16);
            e.Property(x => x.Ciphertext).HasMaxLength(256);
        });
    }

    private static void ConfigureTasks(ModelBuilder b)
    {
        b.Entity<WorkTask>(e =>
        {
            e.ToTable("WorkTasks");
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
            // Queue discovery: only QUEUED rows are indexed, ordered the way the claim query reads them.
            e.HasIndex(x => new { x.ScheduledAt, x.Priority }).HasFilter("[Status] = 'QUEUED'").HasDatabaseName("IX_WorkTasks_Queued");
            e.HasIndex(x => x.LeaseExpiresAt).HasFilter("[Status] = 'RUNNING'").HasDatabaseName("IX_WorkTasks_RunningLease");
            e.HasIndex(x => x.ScheduledAt).HasFilter("[Status] = 'RETRY_PENDING'").HasDatabaseName("IX_WorkTasks_RetryDue");
            e.HasIndex(x => new { x.KycSessionId, x.CreatedAt });
            e.HasIndex(x => new { x.TaskType, x.Status });
            e.HasIndex(x => x.OperationId);
            e.HasOne<KycSession>().WithMany().HasForeignKey(x => x.KycSessionId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne<TaskOperation>().WithMany().HasForeignKey(x => x.OperationId).OnDelete(DeleteBehavior.NoAction);
            e.HasMany(x => x.Dependencies).WithOne().HasForeignKey(d => d.TaskId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<WorkTaskDependency>(e =>
        {
            e.HasKey(x => new { x.TaskId, x.DependsOnTaskId });
            e.HasOne<WorkTask>().WithMany().HasForeignKey(x => x.DependsOnTaskId).OnDelete(DeleteBehavior.NoAction);
            e.HasIndex(x => x.DependsOnTaskId);
        });
        b.Entity<WorkTaskAttempt>(e =>
        {
            e.HasIndex(x => new { x.TaskId, x.AttemptNumber }).IsUnique();
            e.HasOne<WorkTask>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<WorkTaskEvent>(e =>
        {
            e.HasIndex(x => new { x.TaskId, x.Id });
            e.HasOne<WorkTask>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<TaskOperation>(e =>
        {
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
            e.HasIndex(x => new { x.KycSessionId, x.CreatedAt });
        });
        b.Entity<TaskOutboxMessage>(e =>
        {
            e.ToTable("TaskOutbox");
            e.HasIndex(x => x.Id).HasFilter("[DispatchedAt] IS NULL").HasDatabaseName("IX_TaskOutbox_Pending");
        });
        b.Entity<TaskWorkerRegistration>(e => e.HasKey(x => x.WorkerId));
    }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        // Append-only tables: refuse modifications before they reach the database (the trigger is the backstop).
        var tampered = ChangeTracker.Entries()
            .Where(e => e.Entity is ReviewRecord or AdminAuditLog or DecisionEventRecord or AssessmentRecord or DocumentRouteSelection or DocumentIdentificationAttempt or CaptureRequest && e.State is EntityState.Modified or EntityState.Deleted)
            .Select(e => e.Entity.GetType().Name).Distinct().ToList();
        if (tampered.Count > 0)
            throw new InvalidOperationException($"{string.Join(", ", tampered)} records are append-only and cannot be changed or deleted.");

        // Independence of a second approver rests on who an account belongs to, so that is never rewritten.
        foreach (var user in ChangeTracker.Entries<User>().Where(e => e.State == EntityState.Modified))
        {
            var reference = user.Property(u => u.PersonReference);
            if (reference.IsModified && reference.OriginalValue is not null && reference.CurrentValue != reference.OriginalValue)
                throw new InvalidOperationException("The person reference of a staff account cannot be changed once recorded.");
        }

        var now = clock.GetUtcNow();
        foreach (var entry in ChangeTracker.Entries<AuditableEntity>())
        {
            if (entry.State == EntityState.Added)
            {
                entry.Entity.CreatedAt = now;
                entry.Entity.UpdatedAt = now;
            }
            else if (entry.State == EntityState.Modified)
            {
                entry.Entity.UpdatedAt = now;
            }
        }
        await RefuseMaterialForFinalisedCasesAsync(cancellationToken);
        await RecordRequiredPurgesAsync(now, cancellationToken);
        try
        {
            return await base.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException && ex.InnerException is SqlException { Number: 2601 or 2627 } sql
                                           && sql.Message.Contains("IX_CasePurges_KycSessionId", StringComparison.Ordinal))
        {
            // Two requests deciding the same case at once: the purge record's unique index caught it before the row version did.
            throw new DbUpdateConcurrencyException("The case was decided by another request.", ex);
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException && ex.InnerException is SqlException { Number: 2601 or 2627 } sql
                                           && (sql.Message.Contains("IX_DocumentRouteSelections_", StringComparison.Ordinal)
                                               || sql.Message.Contains("AK_DocumentRouteSelections_", StringComparison.Ordinal)
                                               || sql.Message.Contains("IX_DocumentIdentificationAttempts_", StringComparison.Ordinal)))
        {
            // Two requests changing the same requirement's route at once: one selection per place in the chain, one winner.
            throw new DbUpdateConcurrencyException("The document route was changed by another request.", ex);
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException && ex.InnerException is SqlException { Number: 2601 or 2627 } sql
                                           && sql.Message.Contains("IX_AssessmentRecords_", StringComparison.Ordinal))
        {
            // Two requests assessing the same subject at once: one revision number, one winner.
            throw new DbUpdateConcurrencyException("The case was assessed by another request.", ex);
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException && ex.InnerException is SqlException { Number: 2601 or 2627 } sql
                                           && sql.Message.Contains("IX_LivenessAttempts_", StringComparison.Ordinal))
        {
            // Two requests starting a liveness attempt at once: one attempt number, one winner.
            throw new DbUpdateConcurrencyException("A liveness check was started by another request.", ex);
        }
    }

    /// <summary>
    /// A case that reaches a final decision gets its purge record in the same transaction as the decision, whichever code path
    /// decided it, so a crash between deciding and deleting cannot lose the requirement.
    /// </summary>
    private async Task RecordRequiredPurgesAsync(DateTimeOffset now, CancellationToken ct)
    {
        var decided = ChangeTracker.Entries<KycSession>()
            .Where(e => e.Entity.RawPurgeOnDecision && FinalDecision.IsFinal(e.Entity.Outcome)
                && (e.State == EntityState.Added
                    || (e.State == EntityState.Modified && e.Property(s => s.Outcome).OriginalValue != e.Entity.Outcome)))
            .Select(e => e.Entity).ToList();
        foreach (var session in decided)
        {
            if (await CasePurges.AnyAsync(p => p.KycSessionId == session.Id, ct)) continue;
            CasePurges.Add(new CasePurge
            {
                Id = Guid.NewGuid(), KycSessionId = session.Id, Trigger = session.Outcome, Status = CasePurgeStatus.PENDING,
                RequiredAt = now, NextAttemptAt = now,
            });
            AdminAuditLogs.Add(new AdminAuditLog
            {
                UserName = "system:retention", Action = "PURGE_REQUIRED", EntityType = "KycSession", EntityId = session.Id.ToString(),
                NewValue = $"{{\"trigger\":\"{session.Outcome}\"}}", Timestamp = now,
            });
        }
    }

    /// <summary>A late upload or a slow analysis cannot recreate evidence, text or identifiers of a finalised case.</summary>
    private async Task RefuseMaterialForFinalisedCasesAsync(CancellationToken ct)
    {
        var sessionIds = ChangeTracker.Entries().Where(e => e.State == EntityState.Added)
            .Select(e => e.Entity switch
            {
                CapturedEvidence c => c.KycSessionId,
                DocumentOcrText t => t.KycSessionId,
                RestrictedIdentifier r => r.KycSessionId,
                _ => Guid.Empty,
            })
            .Where(id => id != Guid.Empty).Distinct().ToList();
        foreach (var id in sessionIds)
            if (await CasePurges.AnyAsync(p => p.KycSessionId == id, ct))
                throw new WorkflowViolationException("CASE_FINALISED", "This case has a final decision; nothing more can be added to it.");
    }
}
