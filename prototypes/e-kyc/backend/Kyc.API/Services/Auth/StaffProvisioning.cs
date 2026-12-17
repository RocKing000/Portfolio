using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services.Auth;

public sealed class StaffProvisioningException(string message) : Exception(message);

/// <summary>
/// Staff references and second-approval authority. Reachable only from the host command (<see cref="StaffCommand"/>): no
/// web endpoint calls it, so no signed-in user can create or authorise the person who approves their own request. Every
/// change is written to the append-only audit log in the same transaction.
/// </summary>
public sealed partial class StaffProvisioning(KycDbContext db, IPasswordHasher<User> hasher, TimeProvider clock)
{
    [GeneratedRegex(@"^[\p{L}\p{Nd}][\p{L}\p{Nd} ._/-]{1,62}[\p{L}\p{Nd}]$")]
    private static partial Regex Reference();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9._-]{2,63}$")]
    private static partial Regex UserNames();

    /// <summary>A new account whose only authority is second approval. Returns its generated password, which is not stored.</summary>
    public async Task<string> CreateApproverAsync(string userName, string displayName, string personReference, string by, CancellationToken ct)
    {
        if (!UserNames().IsMatch(userName)) throw new StaffProvisioningException("A user name is 3 to 64 letters, digits, dots, hyphens or underscores.");
        if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 128) throw new StaffProvisioningException("A display name is required.");
        var reference = Normalise(personReference);
        var normalized = userName.ToUpperInvariant();
        if (await db.Users.AnyAsync(u => u.NormalizedUserName == normalized, ct))
            throw new StaffProvisioningException($"An account named {userName} already exists.");

        var password = NewPassword();
        var user = new User
        {
            Id = Guid.NewGuid(), UserName = userName, NormalizedUserName = normalized, DisplayName = displayName.Trim(),
            PersonReference = reference, PasswordHash = "", SecurityStamp = AuthService.NewStamp(),
        };
        user.PasswordHash = hasher.HashPassword(user, password);
        db.Users.Add(user);
        Record(by, "STAFF_ACCOUNT_CREATED", user.Id, null, new { userName, personReference = reference });
        user.UserRoles.Add(new UserRole { User = user, Role = await ApproverRoleAsync(ct), AssignedAt = clock.GetUtcNow() });
        Record(by, "APPROVER_AUTHORITY_GRANTED", user.Id, new { approver = false }, new { approver = true, userName });
        await db.SaveChangesAsync(ct);
        return password;
    }

    /// <summary>A new reviewer (Administrator) or operator account. Returns its generated password, which is not stored.</summary>
    public async Task<string> CreateStaffAsync(string userName, string role, string displayName, string personReference, string by,
        CancellationToken ct)
    {
        var name = role.ToLowerInvariant() switch
        {
            "reviewer" or "administrator" => Roles.Administrator,
            "operator" => Roles.KycOperator,
            _ => throw new StaffProvisioningException("The role is reviewer or operator. Use create-approver for a second approver."),
        };
        if (!UserNames().IsMatch(userName)) throw new StaffProvisioningException("A user name is 3 to 64 letters, digits, dots, hyphens or underscores.");
        if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 128) throw new StaffProvisioningException("A display name is required.");
        var reference = Normalise(personReference);
        var normalized = userName.ToUpperInvariant();
        if (await db.Users.AnyAsync(u => u.NormalizedUserName == normalized, ct))
            throw new StaffProvisioningException($"An account named {userName} already exists.");
        var held = await db.Roles.FirstOrDefaultAsync(r => r.Name == name, ct)
            ?? throw new StaffProvisioningException("The role does not exist yet. Start the application once first.");

        var password = NewPassword();
        var user = new User
        {
            Id = Guid.NewGuid(), UserName = userName, NormalizedUserName = normalized, DisplayName = displayName.Trim(),
            PersonReference = reference, PasswordHash = "", SecurityStamp = AuthService.NewStamp(),
        };
        user.PasswordHash = hasher.HashPassword(user, password);
        user.UserRoles.Add(new UserRole { User = user, Role = held, AssignedAt = clock.GetUtcNow() });
        db.Users.Add(user);
        Record(by, "STAFF_ACCOUNT_CREATED", user.Id, null, new { userName, personReference = reference, role = name });
        await db.SaveChangesAsync(ct);
        return password;
    }

    /// <summary>Stops the account signing in and ends every session it has.</summary>
    public async Task DisableAsync(string userName, string by, CancellationToken ct)
    {
        var user = await FindAsync(userName, ct);
        if (!user.IsActive) throw new StaffProvisioningException($"{user.UserName} is already disabled.");
        if (user.UserRoles.Any(r => r.Role.Name == Roles.Administrator)
            && !await db.Users.AnyAsync(u => u.Id != user.Id && u.IsActive && u.UserRoles.Any(r => r.Role.Name == Roles.Administrator), ct))
            throw new StaffProvisioningException("This is the only active administrator. Create another one first.");
        user.IsActive = false;
        user.SecurityStamp = AuthService.NewStamp();
        Record(by, "STAFF_ACCOUNT_DISABLED", user.Id, new { active = true }, new { active = false, user.UserName });
        await db.SaveChangesAsync(ct);
    }

    public async Task EnableAsync(string userName, string by, CancellationToken ct)
    {
        var user = await FindAsync(userName, ct);
        if (user.IsActive) throw new StaffProvisioningException($"{user.UserName} is already active.");
        user.IsActive = true;
        user.FailedLoginCount = 0;
        user.LockoutEndsAt = null;
        Record(by, "STAFF_ACCOUNT_ENABLED", user.Id, new { active = false }, new { active = true, user.UserName });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>A new generated password; every session and any lockout ends. The password is not stored.</summary>
    public async Task<string> ResetPasswordAsync(string userName, string by, CancellationToken ct)
    {
        var user = await FindAsync(userName, ct);
        var password = NewPassword();
        user.PasswordHash = hasher.HashPassword(user, password);
        user.SecurityStamp = AuthService.NewStamp();
        user.FailedLoginCount = 0;
        user.LockoutEndsAt = null;
        Record(by, "STAFF_PASSWORD_RESET", user.Id, null, new { user.UserName });
        await db.SaveChangesAsync(ct);
        return password;
    }

    private static string NewPassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";
        return "Kyc-" + new string(RandomNumberGenerator.GetItems<char>(alphabet, 18));
    }

    /// <summary>Records who an account belongs to. Once recorded it cannot be changed.</summary>
    public async Task SetPersonAsync(string userName, string personReference, string by, CancellationToken ct)
    {
        var user = await FindAsync(userName, ct);
        var reference = Normalise(personReference);
        if (user.PersonReference is { } current)
            throw new StaffProvisioningException(current == reference
                ? $"{user.UserName} already carries that staff reference."
                : $"{user.UserName} already carries a staff reference, which cannot be changed.");
        user.PersonReference = reference;
        Record(by, "STAFF_PERSON_REFERENCE_SET", user.Id, null, new { user.UserName, personReference = reference });
        await db.SaveChangesAsync(ct);
    }

    public async Task GrantAsync(string userName, string by, CancellationToken ct)
    {
        var user = await FindAsync(userName, ct);
        if (!user.IsActive) throw new StaffProvisioningException($"{user.UserName} is disabled.");
        if (user.PersonReference is null)
            throw new StaffProvisioningException($"Record the staff reference of {user.UserName} first (set-person).");
        // Decision D4: an operator cannot override a failed check, so the two authorities are never held by one account.
        if (user.UserRoles.Any(r => r.Role.Name == Roles.KycOperator))
            throw new StaffProvisioningException("A KYC operator account cannot hold second-approval authority.");
        if (user.UserRoles.Any(r => r.Role.Name == Roles.IndependentApprover))
            throw new StaffProvisioningException($"{user.UserName} already holds second-approval authority.");
        user.UserRoles.Add(new UserRole { User = user, Role = await ApproverRoleAsync(ct), AssignedAt = clock.GetUtcNow() });
        user.SecurityStamp = AuthService.NewStamp(); // the next sign-in carries the new role
        Record(by, "APPROVER_AUTHORITY_GRANTED", user.Id, new { approver = false }, new { approver = true, user.UserName });
        await db.SaveChangesAsync(ct);
    }

    public async Task RevokeAsync(string userName, string by, CancellationToken ct)
    {
        var user = await FindAsync(userName, ct);
        var held = user.UserRoles.FirstOrDefault(r => r.Role.Name == Roles.IndependentApprover)
            ?? throw new StaffProvisioningException($"{user.UserName} does not hold second-approval authority.");
        db.UserRoles.Remove(held);
        user.SecurityStamp = AuthService.NewStamp(); // ends every session of the account
        Record(by, "APPROVER_AUTHORITY_REVOKED", user.Id, new { approver = true }, new { approver = false, user.UserName });
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) =>
        (await db.Users.AsNoTracking().Include(u => u.UserRoles).ThenInclude(r => r.Role).OrderBy(u => u.UserName).ToListAsync(ct))
        .Select(u => $"{u.UserName,-24} {(u.IsActive ? "active" : "disabled"),-9} staff reference: {u.PersonReference ?? "(not recorded)",-24} roles: {string.Join(", ", u.UserRoles.Select(r => r.Role.Name).Order())}")
        .ToList();

    private static string Normalise(string reference)
    {
        var value = (reference ?? "").Trim().ToUpperInvariant();
        return Reference().IsMatch(value) ? value
            : throw new StaffProvisioningException("A staff reference is 3 to 64 letters, digits, spaces, dots, slashes or hyphens.");
    }

    private async Task<User> FindAsync(string userName, CancellationToken ct)
    {
        var normalized = userName.Trim().ToUpperInvariant();
        return await db.Users.Include(u => u.UserRoles).ThenInclude(r => r.Role)
                   .FirstOrDefaultAsync(u => u.NormalizedUserName == normalized, ct)
               ?? throw new StaffProvisioningException($"No account named {userName}.");
    }

    private async Task<Role> ApproverRoleAsync(CancellationToken ct) =>
        await db.Roles.FirstOrDefaultAsync(r => r.Name == Roles.IndependentApprover, ct)
        ?? db.Roles.Add(new Role
        {
            Id = Guid.NewGuid(), Name = Roles.IndependentApprover,
            Description = "Approves or refuses another person's exceptional approval request.",
        }).Entity;

    private void Record(string by, string action, Guid userId, object? before, object after) =>
        db.AdminAuditLogs.Add(new AdminAuditLog
        {
            UserName = by.Length > 64 ? by[..64] : by, Action = action, EntityType = "User", EntityId = userId.ToString(),
            PreviousValue = before is null ? null : JsonSerializer.Serialize(before), NewValue = JsonSerializer.Serialize(after),
            Timestamp = clock.GetUtcNow(),
        });
}

/// <summary>
/// <c>dotnet Kyc.API.dll staff ...</c>: run by someone who already controls the host and its database. It starts no web
/// server, applies no migration and changes only staff accounts, their roles and the audit log.
/// </summary>
public static class StaffCommand
{
    public const string Usage = """
        Staff accounts and second-approval authority.
          staff list
          staff set-person <user> <staff reference>
          staff create-user <user> <reviewer|operator> <staff reference> <display name>
          staff create-approver <user> <staff reference> <display name>
          staff disable <user>
          staff enable <user>
          staff reset-password <user>
          staff grant-approver <user>
          staff revoke-approver <user>
        """;

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, TextWriter output, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var staff = ActivatorUtilities.CreateInstance<StaffProvisioning>(scope.ServiceProvider);
        var by = $"host:{Environment.UserName}";
        try
        {
            if (args.Length == 0) { await output.WriteLineAsync(Usage); return 2; }
            if ((await db.Database.GetPendingMigrationsAsync(ct)).Any())
                throw new StaffProvisioningException("The database schema is not current. Start the application once before managing staff.");
            switch (args)
            {
                case ["list"]:
                    foreach (var line in await staff.ListAsync(ct)) await output.WriteLineAsync(line);
                    return 0;
                case ["set-person", var user, var reference]:
                    await staff.SetPersonAsync(user, reference, by, ct);
                    break;
                case ["create-approver", var user, var reference, var displayName]:
                    var password = await staff.CreateApproverAsync(user, displayName, reference, by, ct);
                    await output.WriteLineAsync($"Created {user}. Password (shown once, not stored): {password}");
                    return 0;
                case ["create-user", var user, var role, var reference, var displayName]:
                    var issued = await staff.CreateStaffAsync(user, role, displayName, reference, by, ct);
                    await output.WriteLineAsync($"Created {user}. Password (shown once, not stored): {issued}");
                    return 0;
                case ["reset-password", var user]:
                    var fresh = await staff.ResetPasswordAsync(user, by, ct);
                    await output.WriteLineAsync($"New password for {user} (shown once, not stored): {fresh}");
                    return 0;
                case ["disable", var user]:
                    await staff.DisableAsync(user, by, ct);
                    break;
                case ["enable", var user]:
                    await staff.EnableAsync(user, by, ct);
                    break;
                case ["grant-approver", var user]:
                    await staff.GrantAsync(user, by, ct);
                    break;
                case ["revoke-approver", var user]:
                    await staff.RevokeAsync(user, by, ct);
                    break;
                default:
                    await output.WriteLineAsync(Usage);
                    return 2;
            }
            await output.WriteLineAsync("Done. Recorded in the audit log.");
            return 0;
        }
        catch (StaffProvisioningException e)
        {
            await output.WriteLineAsync(e.Message);
            return 1;
        }
    }
}
