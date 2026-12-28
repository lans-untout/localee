using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Security;

namespace Localee.Store;

public sealed class JsonWorkspaceStore : IWorkspaceStore
{
    public const int CurrentSchemaVersion = 1;
    private readonly LocaleePaths _paths;

    public JsonWorkspaceStore(LocaleePaths paths)
    {
        _paths = paths;
    }

    public async Task<Workspace> LoadAsync(CancellationToken ct = default)
    {
        _paths.EnsureDirectories();
        using var _ = CrossProcessLock.Acquire(_paths.RootDirectory, "workspace");

        if (!File.Exists(_paths.WorkspacePath))
        {
            return new Workspace { SchemaVersion = CurrentSchemaVersion };
        }

        var json = await File.ReadAllTextAsync(_paths.WorkspacePath, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Workspace { SchemaVersion = CurrentSchemaVersion };
        }

        var workspace = JsonSerializer.Deserialize<Workspace>(json, StoreJson.Indented)
            ?? new Workspace { SchemaVersion = CurrentSchemaVersion };

        if (workspace.SchemaVersion > CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Workspace schema version {workspace.SchemaVersion} is newer than supported version {CurrentSchemaVersion}. Please upgrade Localee.");
        }

        if (workspace.SchemaVersion < CurrentSchemaVersion)
        {
            workspace.SchemaVersion = CurrentSchemaVersion;
        }

        return workspace;
    }

    public async Task SaveAsync(Workspace workspace, IRedactor leakGuardRedactor = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _paths.EnsureDirectories();
        workspace.SchemaVersion = CurrentSchemaVersion;

        var json = JsonSerializer.Serialize(workspace, StoreJson.Indented);
        if (leakGuardRedactor is not null && leakGuardRedactor.ContainsAnySecret(json))
        {
            throw new InvalidOperationException(
                "Refused to save workspace.json because a plaintext secret value was detected. Use ${secret:...} references instead.");
        }

        using var _ = CrossProcessLock.Acquire(_paths.RootDirectory, "workspace");
        await AtomicFileStore.WriteAllTextAtomicAsync(_paths.WorkspacePath, json, ct).ConfigureAwait(false);
    }
}

public sealed class JsonAppSettingsStore : IAppSettingsStore
{
    public const int CurrentSchemaVersion = 1;
    private readonly LocaleePaths _paths;

    public JsonAppSettingsStore(LocaleePaths paths)
    {
        _paths = paths;
    }

    public async Task<AppSettings> LoadAsync(CancellationToken ct = default)
    {
        _paths.EnsureDirectories();
        using var _ = CrossProcessLock.Acquire(_paths.RootDirectory, "settings");

        if (!File.Exists(_paths.SettingsPath))
        {
            return new AppSettings { SchemaVersion = CurrentSchemaVersion };
        }

        var json = await File.ReadAllTextAsync(_paths.SettingsPath, ct).ConfigureAwait(false);
        var settings = JsonSerializer.Deserialize<AppSettings>(json, StoreJson.Indented)
            ?? new AppSettings { SchemaVersion = CurrentSchemaVersion };

        if (settings.SchemaVersion > CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Settings schema version {settings.SchemaVersion} is newer than supported version {CurrentSchemaVersion}.");
        }

        return settings;
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _paths.EnsureDirectories();
        settings.SchemaVersion = CurrentSchemaVersion;
        var json = JsonSerializer.Serialize(settings, StoreJson.Indented);

        using var _ = CrossProcessLock.Acquire(_paths.RootDirectory, "settings");
        await AtomicFileStore.WriteAllTextAtomicAsync(_paths.SettingsPath, json, ct).ConfigureAwait(false);
    }
}
