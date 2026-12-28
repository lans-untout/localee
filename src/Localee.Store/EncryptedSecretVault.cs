using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Security;

namespace Localee.Store;

public sealed class EncryptedSecretVault : ISecretVault, IDisposable
{
    private const int CurrentSchemaVersion = 1;
    private const int Pbkdf2Iterations = 600_000;
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    private static readonly byte[] VaultAad = Encoding.UTF8.GetBytes("localee-vault-v1");
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("Localee.Vault.DPAPI.v1");

    private readonly LocaleePaths _paths;
    private readonly IRunStore _auditStore;
    private readonly Lock _sync = new();

    private byte[] _dek;
    private VaultPayload _payload;
    private VaultMode _mode = VaultMode.DpapiOnly;
    private bool _disposed;

    public EncryptedSecretVault(LocaleePaths paths, IRunStore auditStore = null)
    {
        _paths = paths;
        _auditStore = auditStore;
    }

    public bool IsUnlocked
    {
        get
        {
            lock (_sync)
            {
                return _dek is not null && _payload is not null;
            }
        }
    }

    public VaultMode Mode
    {
        get
        {
            lock (_sync)
            {
                return _mode;
            }
        }
    }

    public bool VaultFileExists => File.Exists(_paths.VaultPath);

    public async Task InitializeAsync(VaultMode mode, string masterPassword = null, CancellationToken ct = default)
    {
        if (mode == VaultMode.DpapiAndMasterPassword && string.IsNullOrEmpty(masterPassword))
        {
            throw new ArgumentException("Master password is required for DpapiAndMasterPassword mode.", nameof(masterPassword));
        }

        _paths.EnsureDirectories();

        var dek = RandomNumberGenerator.GetBytes(KeyBytes);
        var payload = new VaultPayload();

        byte[] localBind = null;
        string dpapiBlob;
        KdfParams kdf = null;
        AesGcmBox passwordWrappedDek = null;

        if (mode == VaultMode.DpapiOnly)
        {
            dpapiBlob = Convert.ToBase64String(ProtectLocalKey(dek));
        }
        else
        {
            localBind = RandomNumberGenerator.GetBytes(KeyBytes);
            dpapiBlob = Convert.ToBase64String(ProtectLocalKey(localBind));
            var salt = RandomNumberGenerator.GetBytes(16);
            kdf = new KdfParams
            {
                Algorithm = "PBKDF2-SHA512",
                Iterations = Pbkdf2Iterations,
                Salt = Convert.ToBase64String(salt)
            };

            var kek = DeriveKek(masterPassword, salt, Pbkdf2Iterations, localBind);
            try
            {
                passwordWrappedDek = EncryptBox(kek, dek, VaultAad);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(kek);
                CryptographicOperations.ZeroMemory(localBind);
            }
        }

        var envelope = new VaultEnvelope
        {
            SchemaVersion = CurrentSchemaVersion,
            Mode = mode.ToString(),
            Kdf = kdf,
            WrappedDek = new WrappedDekBlock
            {
                DpapiBlob = dpapiBlob,
                PasswordWrappedDek = passwordWrappedDek
            },
            Payload = EncryptPayload(dek, payload)
        };

        using (CrossProcessLock.Acquire(_paths.RootDirectory, "vault"))
        {
            var json = JsonSerializer.Serialize(envelope, StoreJson.Indented);
            await AtomicFileStore.WriteAllTextAtomicAsync(_paths.VaultPath, json, ct).ConfigureAwait(false);
        }

        lock (_sync)
        {
            ZeroExistingKeyLocked();
            _dek = dek;
            _payload = payload;
            _mode = mode;
        }
    }

    public async Task<bool> UnlockAsync(string masterPassword = null, CancellationToken ct = default)
    {
        _paths.EnsureDirectories();
        if (!File.Exists(_paths.VaultPath))
        {
            await InitializeAsync(
                string.IsNullOrEmpty(masterPassword) ? VaultMode.DpapiOnly : VaultMode.DpapiAndMasterPassword,
                masterPassword,
                ct).ConfigureAwait(false);
            return true;
        }

        string json;
        using (CrossProcessLock.Acquire(_paths.RootDirectory, "vault"))
        {
            json = await File.ReadAllTextAsync(_paths.VaultPath, ct).ConfigureAwait(false);
        }

        var envelope = JsonSerializer.Deserialize<VaultEnvelope>(json, StoreJson.Indented)
            ?? throw new InvalidOperationException("Vault file is empty or corrupted.");

        if (envelope.SchemaVersion > CurrentSchemaVersion)
        {
            throw new InvalidOperationException($"Unsupported vault schema version {envelope.SchemaVersion}.");
        }

        var mode = Enum.Parse<VaultMode>(envelope.Mode, ignoreCase: true);
        byte[] dek;

        try
        {
            if (mode == VaultMode.DpapiOnly)
            {
                dek = UnprotectLocalKey(Convert.FromBase64String(envelope.WrappedDek.DpapiBlob));
            }
            else
            {
                if (string.IsNullOrEmpty(masterPassword))
                {
                    return false;
                }

                var localBind = UnprotectLocalKey(Convert.FromBase64String(envelope.WrappedDek.DpapiBlob));
                var salt = Convert.FromBase64String(envelope.Kdf.Salt);
                var kek = DeriveKek(masterPassword, salt, envelope.Kdf.Iterations, localBind);
                try
                {
                    dek = DecryptBox(kek, envelope.WrappedDek.PasswordWrappedDek, VaultAad);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(kek);
                    CryptographicOperations.ZeroMemory(localBind);
                }
            }

            var payloadBytes = DecryptBox(dek, envelope.Payload, VaultAad);
            var payload = JsonSerializer.Deserialize<VaultPayload>(payloadBytes, StoreJson.Indented) ?? new VaultPayload();
            CryptographicOperations.ZeroMemory(payloadBytes);

            lock (_sync)
            {
                ZeroExistingKeyLocked();
                _dek = dek;
                _payload = payload;
                _mode = mode;
            }

            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public void Lock()
    {
        lock (_sync)
        {
            ZeroExistingKeyLocked();
            _payload = null;
        }
    }

    public async Task SetSecretAsync(
        string secretId,
        string plaintext,
        SecretMetadata metadata = null,
        string versionNote = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(secretId))
        {
            throw new ArgumentException("Secret ID is required.", nameof(secretId));
        }

        EnsureUnlocked();
        var now = DateTimeOffset.UtcNow;

        lock (_sync)
        {
            _payload.Values[secretId] = plaintext ?? string.Empty;
            if (!_payload.Metadata.TryGetValue(secretId, out var meta))
            {
                meta = metadata ?? new SecretMetadata { Id = secretId, CreatedAtUtc = now };
                meta.Id = secretId;
                _payload.Metadata[secretId] = meta;
            }
            else if (metadata is not null)
            {
                meta.Scope = metadata.Scope;
                meta.Description = metadata.Description;
                meta.ExpiresAtUtc = metadata.ExpiresAtUtc;
            }

            meta.UpdatedAtUtc = now;
            var nextVersion = meta.Versions.Count == 0 ? 1 : meta.Versions.Max(v => v.Version) + 1;
            meta.Versions.Add(new SecretVersionMeta
            {
                Version = nextVersion,
                CreatedAtUtc = now,
                Note = versionNote ?? (nextVersion == 1 ? "created" : "updated")
            });
        }

        await PersistPayloadAsync(ct).ConfigureAwait(false);
    }

    public async Task<string> GetSecretAsync(string secretId, bool recordRevealAudit = false, CancellationToken ct = default)
    {
        EnsureUnlocked();
        string value;
        lock (_sync)
        {
            _payload.Values.TryGetValue(secretId, out value);
        }

        if (recordRevealAudit && value is not null && _auditStore is not null)
        {
            await _auditStore.AppendAuditAsync(new AuditEntry
            {
                Action = "SecretRevealed",
                Success = true,
                Details = $"Operator revealed secret '{secretId}'."
            }, ct).ConfigureAwait(false);
        }

        return value;
    }

    public async Task<bool> DeleteSecretAsync(string secretId, CancellationToken ct = default)
    {
        EnsureUnlocked();
        bool removed;
        lock (_sync)
        {
            removed = _payload.Values.Remove(secretId);
            _payload.Metadata.Remove(secretId);
        }

        if (removed)
        {
            await PersistPayloadAsync(ct).ConfigureAwait(false);
        }

        return removed;
    }

    public Task<bool> ExistsAsync(string secretId, CancellationToken ct = default)
    {
        EnsureUnlocked();
        lock (_sync)
        {
            return Task.FromResult(_payload.Values.ContainsKey(secretId));
        }
    }

    public Task<IReadOnlyList<SecretMetadata>> ListMetadataAsync(CancellationToken ct = default)
    {
        EnsureUnlocked();
        lock (_sync)
        {
            IReadOnlyList<SecretMetadata> list = [.. _payload.Metadata.Values.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase)];
            return Task.FromResult(list);
        }
    }

    public Task<IReadOnlyDictionary<string, string>> ExportAllPlaintextAsync(CancellationToken ct = default)
    {
        EnsureUnlocked();
        lock (_sync)
        {
            IReadOnlyDictionary<string, string> copy = new Dictionary<string, string>(_payload.Values, StringComparer.OrdinalIgnoreCase);
            return Task.FromResult(copy);
        }
    }

    public async Task ChangeMasterPasswordAsync(string currentPassword, string newPassword, CancellationToken ct = default)
    {
        if (!IsUnlocked)
        {
            var unlocked = await UnlockAsync(currentPassword, ct).ConfigureAwait(false);
            if (!unlocked)
            {
                throw new UnauthorizedAccessException("Current master password is incorrect.");
            }
        }
        else if (_mode == VaultMode.DpapiAndMasterPassword)
        {
            var verified = await VerifyCurrentPasswordAsync(currentPassword, ct).ConfigureAwait(false);
            if (!verified)
            {
                throw new UnauthorizedAccessException("Current master password is incorrect.");
            }
        }

        byte[] dekCopy;
        VaultPayload payloadSnapshot;
        lock (_sync)
        {
            dekCopy = (byte[])_dek.Clone();
            payloadSnapshot = _payload;
        }

        try
        {
            var newMode = string.IsNullOrEmpty(newPassword) ? VaultMode.DpapiOnly : VaultMode.DpapiAndMasterPassword;
            string dpapiBlob;
            KdfParams kdf = null;
            AesGcmBox passwordWrappedDek = null;

            if (newMode == VaultMode.DpapiOnly)
            {
                dpapiBlob = Convert.ToBase64String(ProtectLocalKey(dekCopy));
            }
            else
            {
                var localBind = RandomNumberGenerator.GetBytes(KeyBytes);
                dpapiBlob = Convert.ToBase64String(ProtectLocalKey(localBind));
                var salt = RandomNumberGenerator.GetBytes(16);
                kdf = new KdfParams
                {
                    Algorithm = "PBKDF2-SHA512",
                    Iterations = Pbkdf2Iterations,
                    Salt = Convert.ToBase64String(salt)
                };

                var kek = DeriveKek(newPassword, salt, Pbkdf2Iterations, localBind);
                try
                {
                    passwordWrappedDek = EncryptBox(kek, dekCopy, VaultAad);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(kek);
                    CryptographicOperations.ZeroMemory(localBind);
                }
            }

            var envelope = new VaultEnvelope
            {
                SchemaVersion = CurrentSchemaVersion,
                Mode = newMode.ToString(),
                Kdf = kdf,
                WrappedDek = new WrappedDekBlock
                {
                    DpapiBlob = dpapiBlob,
                    PasswordWrappedDek = passwordWrappedDek
                },
                Payload = EncryptPayload(dekCopy, payloadSnapshot)
            };

            using (CrossProcessLock.Acquire(_paths.RootDirectory, "vault"))
            {
                var json = JsonSerializer.Serialize(envelope, StoreJson.Indented);
                await AtomicFileStore.WriteAllTextAtomicAsync(_paths.VaultPath, json, ct).ConfigureAwait(false);
            }

            lock (_sync)
            {
                _mode = newMode;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dekCopy);
        }
    }

    public Task PopulateRedactorAsync(IRedactor redactor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(redactor);
        if (!IsUnlocked)
        {
            return Task.CompletedTask;
        }

        lock (_sync)
        {
            redactor.RegisterSecrets(_payload.Values);
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Lock();
    }

    private async Task<bool> VerifyCurrentPasswordAsync(string currentPassword, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(currentPassword) || !File.Exists(_paths.VaultPath))
        {
            return false;
        }

        string json;
        using (CrossProcessLock.Acquire(_paths.RootDirectory, "vault"))
        {
            json = await File.ReadAllTextAsync(_paths.VaultPath, ct).ConfigureAwait(false);
        }

        var envelope = JsonSerializer.Deserialize<VaultEnvelope>(json, StoreJson.Indented);
        if (envelope is null || envelope.Kdf is null || envelope.WrappedDek.PasswordWrappedDek is null)
        {
            return false;
        }

        try
        {
            var localBind = UnprotectLocalKey(Convert.FromBase64String(envelope.WrappedDek.DpapiBlob));
            var salt = Convert.FromBase64String(envelope.Kdf.Salt);
            var kek = DeriveKek(currentPassword, salt, envelope.Kdf.Iterations, localBind);
            try
            {
                var testDek = DecryptBox(kek, envelope.WrappedDek.PasswordWrappedDek, VaultAad);
                CryptographicOperations.ZeroMemory(testDek);
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(kek);
                CryptographicOperations.ZeroMemory(localBind);
            }
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private async Task PersistPayloadAsync(CancellationToken ct)
    {
        using (CrossProcessLock.Acquire(_paths.RootDirectory, "vault"))
        {
            var existingJson = await File.ReadAllTextAsync(_paths.VaultPath, ct).ConfigureAwait(false);
            var envelope = JsonSerializer.Deserialize<VaultEnvelope>(existingJson, StoreJson.Indented)
                ?? throw new InvalidOperationException("Vault envelope missing.");

            lock (_sync)
            {
                envelope.Payload = EncryptPayload(_dek, _payload);
            }

            var updatedJson = JsonSerializer.Serialize(envelope, StoreJson.Indented);
            await AtomicFileStore.WriteAllTextAtomicAsync(_paths.VaultPath, updatedJson, ct).ConfigureAwait(false);
        }
    }

    private void EnsureUnlocked()
    {
        if (!IsUnlocked)
        {
            throw new InvalidOperationException("Secret vault is locked. Unlock the vault first.");
        }
    }

    private void ZeroExistingKeyLocked()
    {
        if (_dek is not null)
        {
            CryptographicOperations.ZeroMemory(_dek);
            _dek = null;
        }
    }

    private byte[] ProtectLocalKey(byte[] plaintext)
    {
        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Protect(plaintext, DpapiEntropy, DataProtectionScope.CurrentUser);
        }

        // Non-Windows fallback (used only in Linux CI/Docker test harnesses)
        var localKey = GetOrCreateFallbackMachineKey();
        var box = EncryptBox(localKey, plaintext, DpapiEntropy);
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(box, StoreJson.Compact));
    }

    private byte[] UnprotectLocalKey(byte[] blob)
    {
        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Unprotect(blob, DpapiEntropy, DataProtectionScope.CurrentUser);
        }

        var localKey = GetOrCreateFallbackMachineKey();
        var box = JsonSerializer.Deserialize<AesGcmBox>(Encoding.UTF8.GetString(blob), StoreJson.Compact)
            ?? throw new CryptographicException("Corrupted local key wrapper.");
        return DecryptBox(localKey, box, DpapiEntropy);
    }

    private byte[] GetOrCreateFallbackMachineKey()
    {
        var keyFile = Path.Combine(_paths.RootDirectory, ".local-wrap.key");
        if (File.Exists(keyFile))
        {
            return Convert.FromBase64String(File.ReadAllText(keyFile).Trim());
        }

        var bytes = RandomNumberGenerator.GetBytes(KeyBytes);
        File.WriteAllText(keyFile, Convert.ToBase64String(bytes));
        return bytes;
    }

    internal static byte[] DeriveKek(string password, byte[] salt, int iterations, byte[] localBind = null)
    {
        var pwBytes = Encoding.UTF8.GetBytes(password);
        byte[] derived;
        try
        {
            derived = Rfc2898DeriveBytes.Pbkdf2(pwBytes, salt, iterations, HashAlgorithmName.SHA512, KeyBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pwBytes);
        }

        if (localBind is null)
        {
            return derived;
        }

        try
        {
            return HMACSHA256.HashData(localBind, derived);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    internal static AesGcmBox EncryptBox(byte[] key, byte[] plaintext, byte[] aad)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagBytes];

        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);

        return new AesGcmBox
        {
            Nonce = Convert.ToBase64String(nonce),
            Ciphertext = Convert.ToBase64String(ciphertext),
            Tag = Convert.ToBase64String(tag)
        };
    }

    internal static byte[] DecryptBox(byte[] key, AesGcmBox box, byte[] aad)
    {
        var nonce = Convert.FromBase64String(box.Nonce);
        var ciphertext = Convert.FromBase64String(box.Ciphertext);
        var tag = Convert.FromBase64String(box.Tag);
        var plaintext = new byte[ciphertext.Length];

        using var aes = new AesGcm(key, TagBytes);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        return plaintext;
    }

    private static AesGcmBox EncryptPayload(byte[] dek, VaultPayload payload)
    {
        var plaintext = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, StoreJson.Indented));
        try
        {
            return EncryptBox(dek, plaintext, VaultAad);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    internal sealed class VaultEnvelope
    {
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public string Mode { get; set; } = nameof(VaultMode.DpapiOnly);
        public KdfParams Kdf { get; set; }
        public WrappedDekBlock WrappedDek { get; set; } = new();
        public AesGcmBox Payload { get; set; } = new();
    }

    internal sealed class KdfParams
    {
        public string Algorithm { get; set; } = "PBKDF2-SHA512";
        public int Iterations { get; set; } = Pbkdf2Iterations;
        public string Salt { get; set; } = string.Empty;
    }

    internal sealed class WrappedDekBlock
    {
        public string DpapiBlob { get; set; } = string.Empty;
        public AesGcmBox PasswordWrappedDek { get; set; }
    }

    internal sealed class AesGcmBox
    {
        public string Nonce { get; set; } = string.Empty;
        public string Ciphertext { get; set; } = string.Empty;
        public string Tag { get; set; } = string.Empty;
    }

    internal sealed class VaultPayload
    {
        public Dictionary<string, string> Values { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, SecretMetadata> Metadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
