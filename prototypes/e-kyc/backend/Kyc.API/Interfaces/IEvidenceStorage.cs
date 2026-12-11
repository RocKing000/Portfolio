using Kyc.API.Models;

namespace Kyc.API.Interfaces;

/// <summary>
/// Protected evidence store. Content is encrypted at rest; callers only ever see opaque storage keys and
/// decrypted bytes, never file-system paths.
/// </summary>
public interface IEvidenceStorage
{
    /// <summary>Encrypts and persists content; returns an opaque relative storage key.</summary>
    Task<string> SaveAsync(Guid sessionId, EvidenceType type, byte[] content, string extension, CancellationToken ct = default);

    /// <summary>Reads and decrypts. Throws <see cref="EvidenceUnavailableException"/> when the file is missing,
    /// unencrypted or fails authentication (tampered / wrong key).</summary>
    Task<byte[]> ReadAsync(string storageKey, CancellationToken ct = default);

    /// <summary>Destroys the stored file. Returns false if it did not exist.</summary>
    Task<bool> DeleteAsync(string storageKey, CancellationToken ct = default);

    /// <summary>The keys of every file still stored for a session, whether or not the database knows about it.</summary>
    Task<IReadOnlyList<string>> ListSessionKeysAsync(Guid sessionId, CancellationToken ct = default);

    /// <summary>Encrypts a legacy (Phase 1, plaintext) file in place. Returns true if it was converted.</summary>
    Task<bool> EnsureEncryptedAsync(string storageKey, CancellationToken ct = default);
}

/// <summary>The evidence cannot be served (missing, not encrypted, or failed integrity check).</summary>
public sealed class EvidenceUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The evidence was deleted by retention or controlled deletion (HTTP 410).</summary>
public sealed class EvidenceDeletedException(string message) : Exception(message);
