using System.Security.Cryptography;
using System.Text;
using Kyc.API.Configuration;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services.Storage;

/// <summary>
/// Supplies the AES-256 evidence encryption key. Uses Storage:EncryptionKey when configured; otherwise
/// (Development/Testing only) generates a random key once into a git-ignored local file. No key is hard-coded.
/// </summary>
public sealed class EvidenceKeyProvider
{
    public byte[] Key { get; }
    /// <summary>Short fingerprint written into every file so a wrong key is reported clearly.</summary>
    public byte[] KeyId { get; }

    public EvidenceKeyProvider(IOptions<StorageOptions> options, IWebHostEnvironment env)
    {
        var configured = options.Value.EncryptionKey;
        byte[] key;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            key = Convert.FromBase64String(configured);
        }
        else
        {
            if (!env.IsDevelopment() && !env.IsEnvironment("Testing"))
                throw new InvalidOperationException("Storage:EncryptionKey must be configured outside Development.");
            var file = PathResolver.Resolve(env.ContentRootPath, options.Value.EncryptionKeyFile);
            if (File.Exists(file))
            {
                key = Convert.FromBase64String(File.ReadAllText(file).Trim());
            }
            else
            {
                key = RandomNumberGenerator.GetBytes(32);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, Convert.ToBase64String(key));
            }
        }
        if (key.Length != 32) throw new InvalidOperationException("Storage:EncryptionKey must be a base64-encoded 256-bit key.");
        Key = key;
        KeyId = SHA256.HashData(key)[..8];
    }
}

/// <summary>
/// Stores evidence on the local file system, encrypted with AES-256-GCM. Server-generated names only
/// (no client file names); keys are relative to the storage root and resolved defensively so they can
/// never escape it.
///
/// File format: "EKYCENC1" (8) | key id (8) | nonce (12) | tag (16) | ciphertext.
/// The storage key is bound as associated data, so a file copied to another key fails to decrypt.
/// </summary>
public sealed class FileEvidenceStorage : IEvidenceStorage
{
    private static readonly byte[] Magic = "EKYCENC1"u8.ToArray();
    private const int KeyIdSize = 8, NonceSize = 12, TagSize = 16;
    private static readonly int HeaderSize = Magic.Length + KeyIdSize + NonceSize + TagSize;

    private readonly string _root;
    private readonly EvidenceKeyProvider _keys;

    private readonly EvidencePreservation _preservation;

    public FileEvidenceStorage(IOptions<StorageOptions> options, IWebHostEnvironment env, EvidenceKeyProvider keys,
        EvidencePreservation preservation)
    {
        _preservation = preservation;
        _root = PathResolver.Resolve(env.ContentRootPath, options.Value.RootPath);
        _keys = keys;
        Directory.CreateDirectory(_root);
    }

    public async Task<string> SaveAsync(Guid sessionId, EvidenceType type, byte[] content, string extension, CancellationToken ct = default)
    {
        if (extension is not ("jpg" or "png")) throw new ArgumentException("Unsupported extension", nameof(extension));
        var folder = type == EvidenceType.SELFIE ? "selfies" : "documents";
        // ".enc": the original format is recorded in the database, not visible on disk.
        var key = $"{folder}/{sessionId:N}/{type.ToString().ToLowerInvariant()}_{Guid.NewGuid():N}.enc";
        var path = ResolveKey(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await fs.WriteAsync(Encrypt(content, key), ct);
        return key;
    }

    public async Task<byte[]> ReadAsync(string storageKey, CancellationToken ct = default)
    {
        var path = ResolveKey(storageKey);
        if (!File.Exists(path)) throw new EvidenceUnavailableException("The evidence file is missing.");
        var data = await File.ReadAllBytesAsync(path, ct);
        if (!IsEncrypted(data)) throw new EvidenceUnavailableException("The evidence file is not encrypted and will not be served.");
        return Decrypt(data, storageKey);
    }

    public Task<bool> DeleteAsync(string storageKey, CancellationToken ct = default)
    {
        var path = ResolveKey(storageKey);
        if (!File.Exists(path)) return Task.FromResult(false);
        // The one place a stored file is removed: preservation stops every caller here, whatever it checked itself.
        _preservation.ThrowIfActive();
        File.Delete(path);
        var dir = Path.GetDirectoryName(path)!;
        try
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch (IOException) { /* another file arrived concurrently; leave the folder */ }
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<string>> ListSessionKeysAsync(Guid sessionId, CancellationToken ct = default)
    {
        var keys = new List<string>();
        foreach (var folder in new[] { "documents", "selfies" })
        {
            var prefix = $"{folder}/{sessionId:N}";
            var dir = ResolveKey(prefix);
            if (!Directory.Exists(dir)) continue;
            // An unreadable folder throws: "could not look" must never read as "nothing there".
            keys.AddRange(Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Select(f => $"{prefix}/{Path.GetRelativePath(dir, f).Replace('\\', '/')}"));
        }
        return Task.FromResult<IReadOnlyList<string>>(keys);
    }

    public async Task<bool> EnsureEncryptedAsync(string storageKey, CancellationToken ct = default)
    {
        var path = ResolveKey(storageKey);
        if (!File.Exists(path)) return false;
        var data = await File.ReadAllBytesAsync(path, ct);
        if (IsEncrypted(data)) return false;
        _preservation.ThrowIfActive();
        // Write the encrypted copy next to the original, then atomically replace it.
        var tmp = path + ".tmp";
        await File.WriteAllBytesAsync(tmp, Encrypt(data, storageKey), ct);
        File.Move(tmp, path, overwrite: true);
        return true;
    }

    private byte[] Encrypt(byte[] plaintext, string storageKey)
    {
        var output = new byte[HeaderSize + plaintext.Length];
        var span = output.AsSpan();
        Magic.CopyTo(span);
        _keys.KeyId.CopyTo(span[Magic.Length..]);
        var nonce = span.Slice(Magic.Length + KeyIdSize, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        var tag = span.Slice(Magic.Length + KeyIdSize + NonceSize, TagSize);
        using var aes = new AesGcm(_keys.Key, TagSize);
        aes.Encrypt(nonce, plaintext, span[HeaderSize..], tag, Encoding.UTF8.GetBytes(storageKey));
        return output;
    }

    private byte[] Decrypt(byte[] data, string storageKey)
    {
        var span = data.AsSpan();
        if (!span.Slice(Magic.Length, KeyIdSize).SequenceEqual(_keys.KeyId))
            throw new EvidenceUnavailableException("The evidence was encrypted with a different key.");
        var nonce = span.Slice(Magic.Length + KeyIdSize, NonceSize);
        var tag = span.Slice(Magic.Length + KeyIdSize + NonceSize, TagSize);
        var plaintext = new byte[data.Length - HeaderSize];
        try
        {
            using var aes = new AesGcm(_keys.Key, TagSize);
            aes.Decrypt(nonce, span[HeaderSize..], tag, plaintext, Encoding.UTF8.GetBytes(storageKey));
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw new EvidenceUnavailableException("The evidence failed its integrity check.", ex);
        }
        return plaintext;
    }

    private static bool IsEncrypted(byte[] data) => data.Length >= HeaderSize && data.AsSpan(0, Magic.Length).SequenceEqual(Magic);

    private string ResolveKey(string key)
    {
        var full = Path.GetFullPath(Path.Combine(_root, key));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Storage key resolves outside the storage root.");
        return full;
    }
}
