using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Kyc.API.Configuration;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Kyc.API.Services.Auth;

public interface IAuthService
{
    Task<LoginResponse> LoginAsync(LoginRequest request, string? ip, CancellationToken ct);
    Task LogoutAsync(Guid userId, CancellationToken ct);
    Task<UserDto?> GetUserAsync(Guid userId, CancellationToken ct);
    Task<bool> IsSecurityStampValidAsync(Guid userId, string stamp, CancellationToken ct);
}

public sealed class AuthenticationFailedException(string message) : Exception(message);

public sealed class AuthService(
    IUserRepository users,
    IPasswordHasher<User> hasher,
    JwtSigningKeyProvider keys,
    IOptions<JwtOptions> jwtOptions,
    TimeProvider clock,
    ILogger<AuthService> logger) : IAuthService
{
    public const string StampClaim = "ekyc:stamp";
    private const int MaxFailedAttempts = 5;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(5);
    private static readonly Lazy<string> DummyHash = new(() => new PasswordHasher<User>().HashPassword(
        new User { UserName = "x", NormalizedUserName = "X", DisplayName = "x", PasswordHash = "", SecurityStamp = "" },
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16))));

    public async Task<LoginResponse> LoginAsync(LoginRequest request, string? ip, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var user = await users.FindByUserNameAsync(request.UserName, ct);
        if (user is null || !user.IsActive)
        {
            // Burn comparable time so user enumeration via timing is harder.
            var dummy = new User { UserName = "x", NormalizedUserName = "X", DisplayName = "x", PasswordHash = "", SecurityStamp = "" };
            hasher.VerifyHashedPassword(dummy, DummyHash.Value, request.Password);
            logger.LogWarning("Failed login for unknown or inactive user from {Ip}", ip);
            throw new AuthenticationFailedException("Invalid user name or password.");
        }

        if (user.LockoutEndsAt is { } until && until > now)
            throw new AuthenticationFailedException("Account temporarily locked after repeated failed attempts. Try again later.");

        var verification = hasher.VerifyHashedPassword(user, user.PasswordHash, request.Password);
        if (verification == PasswordVerificationResult.Failed)
        {
            user.FailedLoginCount++;
            if (user.FailedLoginCount >= MaxFailedAttempts)
            {
                user.LockoutEndsAt = now.Add(LockoutDuration);
                user.FailedLoginCount = 0;
            }
            await users.SaveChangesAsync(ct);
            logger.LogWarning("Failed login for {UserName} from {Ip}", user.UserName, ip);
            throw new AuthenticationFailedException("Invalid user name or password.");
        }

        if (verification == PasswordVerificationResult.SuccessRehashNeeded)
            user.PasswordHash = hasher.HashPassword(user, request.Password);
        user.FailedLoginCount = 0;
        user.LockoutEndsAt = null;
        user.LastLoginAt = now;
        await users.SaveChangesAsync(ct);

        var roles = user.UserRoles.Select(r => r.Role.Name).ToList();
        var expires = now.AddMinutes(jwtOptions.Value.ExpiryMinutes);
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.UniqueName, user.UserName),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new(StampClaim, user.SecurityStamp),
        };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));

        var token = new JwtSecurityToken(
            issuer: jwtOptions.Value.Issuer,
            audience: jwtOptions.Value.Audience,
            claims: claims,
            notBefore: now.UtcDateTime,
            expires: expires.UtcDateTime,
            signingCredentials: new SigningCredentials(keys.Key, SecurityAlgorithms.HmacSha256));

        logger.LogInformation("User {UserName} signed in", user.UserName);
        return new LoginResponse(new JwtSecurityTokenHandler().WriteToken(token), expires, ToDto(user));
    }

    public async Task LogoutAsync(Guid userId, CancellationToken ct)
    {
        var user = await users.GetAsync(userId, ct);
        if (user is null) return;
        user.SecurityStamp = NewStamp(); // invalidates every token issued so far
        await users.SaveChangesAsync(ct);
    }

    public async Task<UserDto?> GetUserAsync(Guid userId, CancellationToken ct)
    {
        var user = await users.GetAsync(userId, ct);
        return user is null ? null : ToDto(user);
    }

    public async Task<bool> IsSecurityStampValidAsync(Guid userId, string stamp, CancellationToken ct)
    {
        var user = await users.GetAsync(userId, ct);
        return user is { IsActive: true } && user.SecurityStamp == stamp;
    }

    public static string NewStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private static UserDto ToDto(User u) => new(u.Id, u.UserName, u.DisplayName, u.UserRoles.Select(r => r.Role.Name).ToList());
}

/// <summary>
/// Supplies the JWT signing key. Uses Jwt:SigningKey when configured; otherwise (Development only)
/// generates a random key once and keeps it in a git-ignored local file. No key is hard-coded.
/// </summary>
public sealed class JwtSigningKeyProvider
{
    public SymmetricSecurityKey Key { get; }

    public JwtSigningKeyProvider(IOptions<JwtOptions> options, IWebHostEnvironment env)
    {
        var configured = options.Value.SigningKey;
        byte[] bytes;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            bytes = Convert.FromBase64String(configured);
        }
        else
        {
            if (!env.IsDevelopment() && !env.IsEnvironment("Testing"))
                throw new InvalidOperationException("Jwt:SigningKey must be configured outside Development.");
            var file = PathResolver.Resolve(env.ContentRootPath, options.Value.KeyFile);
            if (File.Exists(file))
            {
                bytes = Convert.FromBase64String(File.ReadAllText(file).Trim());
            }
            else
            {
                bytes = RandomNumberGenerator.GetBytes(64);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, Convert.ToBase64String(bytes));
            }
        }
        if (bytes.Length < 32) throw new InvalidOperationException("JWT signing key must be at least 256 bits.");
        Key = new SymmetricSecurityKey(bytes);
    }
}
