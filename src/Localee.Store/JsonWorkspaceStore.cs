using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Security;
using Localee.Core.Text;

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

        RepairWorkspaceText(workspace);
        return workspace;
    }

    public async Task SaveAsync(Workspace workspace, IRedactor leakGuardRedactor = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _paths.EnsureDirectories();
        workspace.SchemaVersion = CurrentSchemaVersion;

        var json = JsonSerializer.Serialize(workspace, StoreJson.Indented);
        if (leakGuardRedactor is not null)
        {
            var previous = LoadPreviousLeakGuardEntries();
            foreach (var (key, value) in BuildLeakGuardEntries(workspace))
            {
                if (string.IsNullOrWhiteSpace(value) || !leakGuardRedactor.ContainsAnySecret(value))
                {
                    continue;
                }

                if (previous.TryGetValue(key, out var previousValue)
                    && string.Equals(previousValue, value, StringComparison.Ordinal))
                {
                    continue;
                }

                throw new InvalidOperationException(
                    "Refused to save workspace.json because a plaintext secret value was detected. Use ${secret:...} references instead.");
            }
        }

        using var _ = CrossProcessLock.Acquire(_paths.RootDirectory, "workspace");
        await AtomicFileStore.WriteAllTextAtomicAsync(_paths.WorkspacePath, json, ct).ConfigureAwait(false);
    }

    private static void RepairWorkspaceText(Workspace workspace)
    {
        foreach (var app in workspace.Apps)
        {
            app.Name = TextRepair.RepairMojibake(app.Name);
            foreach (var runbook in app.Runbooks)
            {
                runbook.Title = TextRepair.RepairMojibake(runbook.Title);
                runbook.MarkdownNotes = TextRepair.RepairMojibake(runbook.MarkdownNotes);
                for (var i = 0; i < runbook.Items.Count; i++)
                {
                    runbook.Items[i] = TextRepair.RepairMojibake(runbook.Items[i]);
                }
            }
        }

        foreach (var env in workspace.Environments)
        {
            env.Name = TextRepair.RepairMojibake(env.Name);
        }

        foreach (var server in workspace.Servers)
        {
            server.Alias = TextRepair.RepairMojibake(server.Alias);
            server.Notes = TextRepair.RepairMojibake(server.Notes);
        }
    }

    private Dictionary<string, string> LoadPreviousLeakGuardEntries()
    {
        try
        {
            if (!File.Exists(_paths.WorkspacePath))
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            var previousJson = File.ReadAllText(_paths.WorkspacePath);
            if (string.IsNullOrWhiteSpace(previousJson))
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            var previousWorkspace = JsonSerializer.Deserialize<Workspace>(previousJson, StoreJson.Indented);
            if (previousWorkspace is null)
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in BuildLeakGuardEntries(previousWorkspace))
            {
                map[key] = value;
            }

            return map;
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static List<(string Key, string Value)> BuildLeakGuardEntries(Workspace workspace)
    {
        // Only check fields that can legitimately carry credential material; checking the
        // whole JSON causes false positives when a weak secret value equals a public app
        // id/domain/repo name (e.g. password "syntropy" vs app id "syntropy").
        static string StripRefs(string value) =>
            SecretReferences.ReferenceRegex().Replace(value ?? string.Empty, string.Empty);

        var entries = new List<(string Key, string Value)>();
        foreach (var srv in workspace.Servers)
        {
            entries.Add(($"server:{srv.Id}:passphrase", StripRefs(srv.PassphraseSecretRef)));
        }

        foreach (var env in workspace.Environments)
        {
            entries.Add(($"env:{env.Id}:ghcr", StripRefs(env.GhcrTokenSecretRef)));
            entries.Add(($"env:{env.Id}:github", StripRefs(env.GitHubTokenSecretRef)));
            foreach (var (key, value) in env.Settings.EnvVars)
            {
                entries.Add(($"env:{env.Id}:var:{key}", StripRefs(value)));
            }

            foreach (var (key, value) in env.Settings.TemplateVariables)
            {
                entries.Add(($"env:{env.Id}:tpl:{key}", StripRefs(value)));
            }
        }

        foreach (var app in workspace.Apps)
        {
            entries.Add(($"app:{app.Id}:ghcr", StripRefs(app.GhcrTokenSecretRef)));
            entries.Add(($"app:{app.Id}:github", StripRefs(app.GitHubTokenSecretRef)));
            for (var i = 0; i < app.CustomSteps.Count; i++)
            {
                var step = app.CustomSteps[i];
                var stepKey = string.IsNullOrWhiteSpace(step.Id) ? i.ToString(System.Globalization.CultureInfo.InvariantCulture) : step.Id;
                entries.Add(($"app:{app.Id}:step:{stepKey}", StripRefs(step.Command)));
            }

            foreach (var runbook in app.Runbooks)
            {
                entries.Add(($"app:{app.Id}:runbook:{runbook.Id}", StripRefs(runbook.MarkdownNotes)));
            }
        }

        return entries;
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
