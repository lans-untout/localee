using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;

namespace Localee.Store;

public sealed class EncryptedBundlePortabilityService : IPortabilityService
{
    private const int BundleSchemaVersion = 1;
    private const int Pbkdf2Iterations = 600_000;
    private static readonly byte[] BundleAad = Encoding.UTF8.GetBytes("localee-bundle-v1");

    private readonly IWorkspaceStore _workspaceStore;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ISecretVault _vault;

    public EncryptedBundlePortabilityService(
        IWorkspaceStore workspaceStore,
        IAppSettingsStore settingsStore,
        ISecretVault vault)
    {
        _workspaceStore = workspaceStore;
        _settingsStore = settingsStore;
        _vault = vault;
    }

    public async Task ExportEncryptedBundleAsync(string outputFilePath, string passphrase, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(passphrase))
        {
            throw new ArgumentException("Export passphrase is required.", nameof(passphrase));
        }

        if (!_vault.IsUnlocked)
        {
            throw new InvalidOperationException("Vault must be unlocked before exporting a portable bundle.");
        }

        var workspace = await _workspaceStore.LoadAsync(ct).ConfigureAwait(false);
        var settings = await _settingsStore.LoadAsync(ct).ConfigureAwait(false);
        var secrets = await _vault.ExportAllPlaintextAsync(ct).ConfigureAwait(false);
        var meta = await _vault.ListMetadataAsync(ct).ConfigureAwait(false);

        var payload = new BundlePayload
        {
            ExportedAtUtc = DateTimeOffset.UtcNow,
            SourceHost = Environment.MachineName,
            Workspace = workspace,
            Settings = settings,
            Secrets = new Dictionary<string, string>(secrets, StringComparer.OrdinalIgnoreCase),
            SecretMetadata = [.. meta]
        };

        var salt = RandomNumberGenerator.GetBytes(16);
        var key = EncryptedSecretVault.DeriveKek(passphrase, salt, Pbkdf2Iterations);
        var plaintext = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, StoreJson.Indented));
        EncryptedSecretVault.AesGcmBox box;
        try
        {
            box = EncryptedSecretVault.EncryptBox(key, plaintext, BundleAad);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }

        var envelope = new BundleEnvelope
        {
            SchemaVersion = BundleSchemaVersion,
            Kdf = new EncryptedSecretVault.KdfParams
            {
                Algorithm = "PBKDF2-SHA512",
                Iterations = Pbkdf2Iterations,
                Salt = Convert.ToBase64String(salt)
            },
            Payload = box
        };

        var json = JsonSerializer.Serialize(envelope, StoreJson.Indented);
        await AtomicFileStore.WriteAllTextAtomicAsync(outputFilePath, json, ct).ConfigureAwait(false);
    }

    public async Task ImportEncryptedBundleAsync(string bundleFilePath, string passphrase, bool overwriteExisting, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(passphrase))
        {
            throw new ArgumentException("Import passphrase is required.", nameof(passphrase));
        }

        if (!_vault.IsUnlocked)
        {
            throw new InvalidOperationException("Vault must be unlocked before importing a portable bundle.");
        }

        var json = await File.ReadAllTextAsync(bundleFilePath, ct).ConfigureAwait(false);
        var envelope = JsonSerializer.Deserialize<BundleEnvelope>(json, StoreJson.Indented)
            ?? throw new InvalidOperationException("Bundle file is empty or invalid.");

        if (envelope.SchemaVersion > BundleSchemaVersion)
        {
            throw new InvalidOperationException($"Unsupported bundle schema version {envelope.SchemaVersion}.");
        }

        var salt = Convert.FromBase64String(envelope.Kdf.Salt);
        var key = EncryptedSecretVault.DeriveKek(passphrase, salt, envelope.Kdf.Iterations);
        byte[] plaintext;
        try
        {
            plaintext = EncryptedSecretVault.DecryptBox(key, envelope.Payload, BundleAad);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        BundlePayload payload;
        try
        {
            payload = JsonSerializer.Deserialize<BundlePayload>(plaintext, StoreJson.Indented)
                ?? throw new InvalidOperationException("Decrypted bundle payload is empty.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        if (overwriteExisting)
        {
            await _workspaceStore.SaveAsync(payload.Workspace ?? new Workspace(), null, ct).ConfigureAwait(false);
            if (payload.Settings is not null)
            {
                await _settingsStore.SaveAsync(payload.Settings, ct).ConfigureAwait(false);
            }
        }
        else
        {
            var current = await _workspaceStore.LoadAsync(ct).ConfigureAwait(false);
            if (payload.Workspace is not null)
            {
                foreach (var s in payload.Workspace.Servers)
                {
                    if (current.FindServer(s.Id) is null)
                    {
                        current.Servers.Add(s);
                    }
                }

                foreach (var a in payload.Workspace.Apps)
                {
                    if (current.FindApp(a.Id) is null)
                    {
                        current.Apps.Add(a);
                    }
                }

                foreach (var e in payload.Workspace.Environments)
                {
                    if (current.FindEnvironment(e.Id) is null)
                    {
                        current.Environments.Add(e);
                    }
                }
            }

            await _workspaceStore.SaveAsync(current, null, ct).ConfigureAwait(false);
        }

        var metaById = (payload.SecretMetadata ?? []).ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, val) in payload.Secrets ?? [])
        {
            if (!overwriteExisting && await _vault.ExistsAsync(id, ct).ConfigureAwait(false))
            {
                continue;
            }

            metaById.TryGetValue(id, out var meta);
            await _vault.SetSecretAsync(id, val, meta, "imported from bundle", ct).ConfigureAwait(false);
        }
    }

    private sealed class BundleEnvelope
    {
        public int SchemaVersion { get; set; } = BundleSchemaVersion;
        public EncryptedSecretVault.KdfParams Kdf { get; set; } = new();
        public EncryptedSecretVault.AesGcmBox Payload { get; set; } = new();
    }

    private sealed class BundlePayload
    {
        public DateTimeOffset ExportedAtUtc { get; set; }
        public string SourceHost { get; set; } = string.Empty;
        public Workspace Workspace { get; set; } = new();
        public AppSettings Settings { get; set; } = new();
        public Dictionary<string, string> Secrets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<SecretMetadata> SecretMetadata { get; set; } = [];
    }
}

public sealed class SelfBackupService : ISelfBackupService
{
    private readonly LocaleePaths _paths;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IPortabilityService _portability;
    private readonly IRunStore _runStore;

    public SelfBackupService(
        LocaleePaths paths,
        IAppSettingsStore settingsStore,
        IPortabilityService portability,
        IRunStore runStore = null)
    {
        _paths = paths;
        _settingsStore = settingsStore;
        _portability = portability;
        _runStore = runStore;
    }

    public async Task<string> RunSelfBackupAsync(string passphrase, CancellationToken ct = default)
    {
        var settings = await _settingsStore.LoadAsync(ct).ConfigureAwait(false);
        var destDir = !string.IsNullOrWhiteSpace(settings.SelfBackup.DestinationDirectory)
            ? settings.SelfBackup.DestinationDirectory
            : _paths.SelfBackupsDirectory;

        Directory.CreateDirectory(destDir);
        var ts = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
        var outputFile = Path.Combine(destDir, $"localee-selfbackup-{ts}.localee-bundle");

        await _portability.ExportEncryptedBundleAsync(outputFile, passphrase, ct).ConfigureAwait(false);

        var keep = Math.Max(1, settings.SelfBackup.KeepSnapshots);
        var existing = Directory.GetFiles(destDir, "localee-selfbackup-*.localee-bundle")
            .OrderByDescending(File.GetCreationTimeUtc)
            .Skip(keep)
            .ToList();

        foreach (var old in existing)
        {
            try
            {
                File.Delete(old);
            }
            catch
            {
                // Best-effort pruning
            }
        }

        settings.SelfBackup.LastBackupAtUtc = DateTimeOffset.UtcNow;
        await _settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);

        if (_runStore is not null)
        {
            await _runStore.AppendAuditAsync(new AuditEntry
            {
                Action = "SelfBackup",
                Success = true,
                Details = $"Encrypted self-backup saved to {outputFile} (pruned {existing.Count} old snapshots)."
            }, ct).ConfigureAwait(false);
        }

        return outputFile;
    }
}

public sealed class InMemoryNotificationService : INotificationService
{
    private const int MaxHistory = 200;
    private readonly Lock _lock = new();
    private readonly List<NotificationItem> _history = [];

    public IReadOnlyList<NotificationItem> History
    {
        get
        {
            lock (_lock)
            {
                return [.. _history];
            }
        }
    }

    public event EventHandler<NotificationItem> NotificationAdded;

    public void Notify(NotificationSeverity severity, string title, string message, string environmentId = null, bool showToast = true)
    {
        var item = new NotificationItem
        {
            Severity = severity,
            Title = title,
            Message = message,
            EnvironmentId = environmentId
        };

        lock (_lock)
        {
            _history.Insert(0, item);
            if (_history.Count > MaxHistory)
            {
                _history.RemoveAt(_history.Count - 1);
            }
        }

        NotificationAdded?.Invoke(this, item);
    }

    public void MarkAllRead()
    {
        lock (_lock)
        {
            foreach (var item in _history)
            {
                item.IsRead = true;
            }
        }
    }
}
