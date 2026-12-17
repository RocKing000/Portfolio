using System.Security.Cryptography;
using Kyc.API.Configuration;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Auth;
using Kyc.API.Services.Workflow;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kyc.API.Data.Seed;

/// <summary>
/// Seeds roles, development accounts and the default published workflow (v1).
/// Passwords come from configuration (user-secrets / environment); if absent in Development
/// a random password is generated and written to a git-ignored local file. Nothing is hard-coded.
/// No biometric or document data is ever seeded.
/// </summary>
public sealed class DatabaseSeeder(
    KycDbContext db,
    IPasswordHasher<User> hasher,
    IOptions<SeedOptions> options,
    IWebHostEnvironment env,
    ILogger<DatabaseSeeder> logger)
{
    public async Task SeedAsync(CancellationToken ct = default)
    {
        var opts = options.Value;
        if (!opts.Enabled) return;

        var adminRole = await EnsureRoleAsync(Roles.Administrator, "Full access: workflow configuration, publishing, sessions and audit.", ct);
        var operatorRole = await EnsureRoleAsync(Roles.KycOperator, "Read access to sessions and the dashboard.", ct);

        // The role exists so that it can be granted; no account is given it here (see StaffCommand).
        await EnsureRoleAsync(Roles.IndependentApprover, "Approves or refuses another person's exceptional approval request.", ct);

        var created = new List<string>();
        var seededDefault = opts.DefaultWorkflow;
        if (seededDefault is not (DefaultWorkflow.Code or DefaultWorkflow.OneDocumentCode))
            throw new InvalidOperationException($"Seed:DefaultWorkflow must be {DefaultWorkflow.Code} or {DefaultWorkflow.OneDocumentCode}.");
        var anyDefault = await db.WorkflowDefinitions.AnyAsync(d => d.IsDefault, ct);
        if (await EnsureUserAsync(opts.AdminUserName, "Development Administrator", opts.AdminPassword, adminRole, ct) is { } adminPwd)
            created.Add($"{opts.AdminUserName} / {adminPwd}   (role: {Roles.Administrator})");
        if (await EnsureUserAsync(opts.OperatorUserName, "Development KYC Operator", opts.OperatorPassword, operatorRole, ct) is { } opPwd)
            created.Add($"{opts.OperatorUserName} / {opPwd}   (role: {Roles.KycOperator})");

        if (!await db.WorkflowDefinitions.AnyAsync(d => d.Code == DefaultWorkflow.Code, ct))
        {
            var definition = new WorkflowDefinition
            {
                Id = Guid.NewGuid(),
                Code = DefaultWorkflow.Code,
                Name = DefaultWorkflow.Name,
                Description = "Camera-first KYC journey with six fixed stations.",
                IsDefault = !anyDefault && seededDefault == DefaultWorkflow.Code,
            };
            definition.Versions.Add(new WorkflowVersion
            {
                Id = Guid.NewGuid(),
                VersionNumber = 1,
                Status = WorkflowVersionStatus.PUBLISHED,
                Notes = "Initial seeded configuration",
                PublishedAt = DateTimeOffset.UtcNow,
                Stations = DefaultWorkflow.Stations.Select(DefaultWorkflow.ToEntity).ToList(),
            });
            db.WorkflowDefinitions.Add(definition);
            logger.LogInformation("Seeded default workflow {Code} v1", DefaultWorkflow.Code);
        }

        if (!await db.WorkflowDefinitions.AnyAsync(d => d.Code == DefaultWorkflow.OneDocumentCode, ct))
        {
            var choice = new WorkflowDefinition
            {
                Id = Guid.NewGuid(), Code = DefaultWorkflow.OneDocumentCode, Name = DefaultWorkflow.OneDocumentName,
                Description = "The applicant chooses one of Aadhaar, PAN or passport.", IsDefault = !anyDefault && seededDefault == DefaultWorkflow.OneDocumentCode,
            };
            choice.Versions.Add(new WorkflowVersion
            {
                Id = Guid.NewGuid(), VersionNumber = 1, Status = WorkflowVersionStatus.PUBLISHED, UsesRequirements = true,
                Notes = "Seeded: one identity document (owner decision D21)", PublishedAt = DateTimeOffset.UtcNow,
                Stations = DefaultWorkflow.Stations.Select(DefaultWorkflow.ToEntity).ToList(),
                Requirements = DefaultWorkflow.OneDocumentRequirements.Select(DefaultWorkflow.ToEntity).ToList(),
            });
            db.WorkflowDefinitions.Add(choice);
            logger.LogInformation("Seeded workflow {Code} v1 (default: {Default})", DefaultWorkflow.OneDocumentCode, !anyDefault && seededDefault == DefaultWorkflow.OneDocumentCode);
        }

        await db.SaveChangesAsync(ct);
        await UpgradeDocumentCaptureTimeoutAsync(ct);

        if (created.Count > 0 && (env.IsDevelopment() || env.IsEnvironment("Testing")))
        {
            var file = PathResolver.Resolve(env.ContentRootPath, opts.CredentialsFile);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.AppendAllLinesAsync(file,
                [$"# E-KYC local development accounts (created {DateTimeOffset.Now:u}). Delete this file after noting the passwords.", .. created], ct);
            logger.LogWarning("Development accounts created. Credentials written to {File}", file);
        }
    }

    /// <summary>Marks the version written by the one-time upgrade, so a later deliberate change back is never overridden.</summary>
    public const string TimeoutUpgradeNote = "Owner decision 2026-12-11: Document Capture time limit 600 seconds";

    /// <summary>
    /// Moves an existing default workflow from the old 300-second Document Capture limit to 600 seconds by publishing a new
    /// version, once. Published versions are never edited, and sessions keep the snapshot they started with.
    /// </summary>
    private async Task UpgradeDocumentCaptureTimeoutAsync(CancellationToken ct)
    {
        var active = await db.WorkflowVersions.AsSplitQuery()
            .Include(v => v.WorkflowDefinition)
            .Include(v => v.Stations).ThenInclude(s => s.Configuration)
            .Include(v => v.Requirements).ThenInclude(r => r.Sides)
            .SingleOrDefaultAsync(v => v.WorkflowDefinition.Code == DefaultWorkflow.Code && v.Status == WorkflowVersionStatus.PUBLISHED, ct);
        if (active?.Stations.SingleOrDefault(s => s.StationKey == StationKey.DOCUMENT_CAPTURE)?.Configuration.TimeoutSeconds != 300) return;
        if (await db.WorkflowVersions.AnyAsync(v => v.WorkflowDefinitionId == active.WorkflowDefinitionId && v.Notes == TimeoutUpgradeNote, ct)) return;

        var stations = active.Stations.OrderBy(s => s.Sequence).Select(s => DefaultWorkflow.ToEntity(DefaultWorkflow.ToSnapshot(s))).ToList();
        stations.Single(s => s.StationKey == StationKey.DOCUMENT_CAPTURE).Configuration.TimeoutSeconds = 600;
        var upgraded = new WorkflowVersion
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = active.WorkflowDefinitionId,
            VersionNumber = await db.WorkflowVersions.Where(v => v.WorkflowDefinitionId == active.WorkflowDefinitionId).MaxAsync(v => v.VersionNumber, ct) + 1,
            Status = WorkflowVersionStatus.PUBLISHED,
            Notes = TimeoutUpgradeNote,
            PublishedAt = DateTimeOffset.UtcNow,
            BasedOnVersionId = active.Id,
            UsesRequirements = active.UsesRequirements,
            Stations = stations,
            Requirements = active.Requirements.OrderBy(r => r.DisplayOrder).Select(r => DefaultWorkflow.ToEntity(DefaultWorkflow.ToSnapshot(r))).ToList(),
        };
        active.Status = WorkflowVersionStatus.RETIRED;
        db.WorkflowVersions.Add(upgraded);
        db.AdminAuditLogs.Add(new AdminAuditLog
        {
            UserName = "system:upgrade", Action = "WORKFLOW_PUBLISHED", EntityType = "WorkflowVersion", EntityId = upgraded.Id.ToString(),
            PreviousValue = $"{{\"version\":{active.VersionNumber},\"documentCaptureTimeoutSeconds\":300}}",
            NewValue = $"{{\"version\":{upgraded.VersionNumber},\"documentCaptureTimeoutSeconds\":600}}",
            Timestamp = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(ct);
        logger.LogWarning("Published {Code} v{Version}: Document Capture time limit is now 600 seconds", DefaultWorkflow.Code, upgraded.VersionNumber);
    }

    private async Task<Role> EnsureRoleAsync(string name, string description, CancellationToken ct)
    {
        var role = await db.Roles.FirstOrDefaultAsync(r => r.Name == name, ct);
        if (role is not null) return role;
        role = new Role { Id = Guid.NewGuid(), Name = name, Description = description };
        db.Roles.Add(role);
        return role;
    }

    /// <summary>Creates the user if missing. Returns the generated password (if one was generated) for the credentials file.</summary>
    private async Task<string?> EnsureUserAsync(string userName, string displayName, string? configuredPassword, Role role, CancellationToken ct)
    {
        var normalized = userName.ToUpperInvariant();
        if (await db.Users.AnyAsync(u => u.NormalizedUserName == normalized, ct)) return null;

        string? generated = null;
        var password = configuredPassword;
        if (string.IsNullOrWhiteSpace(password))
        {
            if (!env.IsDevelopment() && !env.IsEnvironment("Testing"))
            {
                logger.LogWarning("Seed password for {User} not configured; account not created.", userName);
                return null;
            }
            password = generated = GeneratePassword();
        }

        var user = new User
        {
            Id = Guid.NewGuid(),
            UserName = userName,
            NormalizedUserName = normalized,
            DisplayName = displayName,
            PasswordHash = "",
            SecurityStamp = AuthService.NewStamp(),
        };
        user.PasswordHash = hasher.HashPassword(user, password);
        user.UserRoles.Add(new UserRole { User = user, Role = role, AssignedAt = DateTimeOffset.UtcNow });
        db.Users.Add(user);
        return generated;
    }

    private static string GeneratePassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";
        return "Kyc-" + new string(RandomNumberGenerator.GetItems<char>(alphabet, 14));
    }
}
