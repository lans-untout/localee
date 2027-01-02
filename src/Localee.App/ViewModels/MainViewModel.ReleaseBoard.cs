using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Localee.App.Services;
using Localee.Core.Diff;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Executors.Ops;

namespace Localee.App.ViewModels;

public sealed class ReleaseEnvSummary
{
    public string EnvId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ServerId { get; set; } = string.Empty;
    public string DeployedTag { get; set; } = "(not deployed)";
    public string DigestText { get; set; } = string.Empty;
    public string DeployedAtText { get; set; } = string.Empty;
    public string PreviousTag { get; set; } = string.Empty;
    public bool CanRollback { get; set; }
    public string RollbackText { get; set; } = string.Empty;
    public string MaintenanceText { get; set; } = string.Empty;
    public bool IsSelected { get; set; }
    public string SiteUrl { get; set; } = string.Empty;
    public ObservableCollection<ReleaseStatusChip> Chips { get; } = [];
}

public sealed class ReleaseStatusChip
{
    public string Text { get; set; } = string.Empty;
    public string Severity { get; set; } = "neutral";
}

public sealed class ReleaseCertRow
{
    public string Domain { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public int DaysLeft { get; set; }
    public string State { get; set; } = string.Empty;
    public string Issuer { get; set; } = string.Empty;
    public string Severity { get; set; } = "neutral";
}

public sealed class InfrastructureMachine
{
    public string ServerId { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;
    public string StatusSeverity { get; set; } = "neutral";
    public string CpuText { get; set; } = string.Empty;
    public string MemoryText { get; set; } = string.Empty;
    public string DiskText { get; set; } = string.Empty;
    public string Uptime { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
    public string HetznerServerId { get; set; } = string.Empty;
    public string ProviderText { get; set; } = string.Empty;
}

public sealed class ReleaseTagCacheEntry
{
    public string Tag { get; set; } = string.Empty;
    public string Digest { get; set; } = string.Empty;
    public string PrimaryRepo { get; set; } = string.Empty;
    public int RepoCount { get; set; }
    public int TotalRepos { get; set; }
    public bool IsPinned { get; set; }
    public DateTimeOffset? CreatedAtUtc { get; set; }
}

public sealed class ReleaseAppCache
{
    public List<ReleaseTagCacheEntry> AvailableVersions { get; set; } = [];
    public DateTimeOffset? VersionsLoadedAtUtc { get; set; }
    public Dictionary<string, List<ReleaseStatusChip>> EnvChips { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> LiveTags { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ReleaseCertRow> CertRows { get; set; } = [];
    public string StatusSummary { get; set; } = string.Empty;
    public DateTimeOffset? StatusCheckedAtUtc { get; set; }
    public DateTimeOffset SavedAtUtc { get; set; }
}

public sealed class ServerDetailCacheEntry
{
    public ServerDetail Detail { get; set; } = new();
    public DateTimeOffset CollectedAtUtc { get; set; }
}

public sealed class ReleaseBoardCacheFile
{
    public Dictionary<string, ReleaseAppCache> Apps { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<InfrastructureMachine> Infrastructure { get; set; } = [];
    public DateTimeOffset? InfrastructureCheckedAtUtc { get; set; }
    public Dictionary<string, ServerDetailCacheEntry> ServerDetails { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ReleaseMatrixCell
{
    public string EnvId { get; set; } = string.Empty;
    public string EnvName { get; set; } = string.Empty;
    public string Tag { get; set; } = string.Empty;
    public bool IsDeployed { get; set; }
    public string Tooltip { get; set; } = string.Empty;
    public string ActionText => IsDeployed ? "Redeploy" : "Deploy";
}

public sealed class ReleaseVersionRow
{
    public string Tag { get; set; } = string.Empty;
    public string DigestText { get; set; } = string.Empty;
    public string MetaText { get; set; } = string.Empty;
    public bool IsLatest { get; set; }
    public bool IsCurrentAnywhere { get; set; }
    public ObservableCollection<ReleaseMatrixCell> Cells { get; } = [];
}

public sealed partial class MainViewModel
{
    private const int MaxAvailableReleaseVersions = 25;
    private const int InitialVisibleReleaseVersions = 6;
    private const string GlobalGitHubTokenSecretId = "global/GITHUB_TOKEN";
    private const string GlobalHetznerTokenSecretId = "global/HETZNER_TOKEN";

    private int _visibleVersionLimit = InitialVisibleReleaseVersions;

    [ObservableProperty]
    private bool _hasMoreVersions;

    [ObservableProperty]
    private string _loadMoreVersionsText = string.Empty;

    private sealed class ReleaseTagEntry
    {
        public string Tag { get; set; } = string.Empty;
        public string Digest { get; set; } = string.Empty;
        public string PrimaryRepo { get; set; } = string.Empty;
        public int RepoCount { get; set; }
        public int TotalRepos { get; set; }
        public bool IsPinned { get; set; }
        public DateTimeOffset? CreatedAtUtc { get; set; }
    }

    private static readonly HashSet<string> MutableReleaseAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "latest", "production", "prod", "staging", "stage", "main", "master", "dev", "develop", "canary", "nightly", "edge"
    };

    private static readonly JsonSerializerOptions ReleaseCacheJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly List<ReleaseTagEntry> _availableReleaseTags = [];
    private readonly Dictionary<string, List<ReleaseStatusChip>> _envStatusChips = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _liveTagByEnv = new(StringComparer.OrdinalIgnoreCase);
    private string _releaseTagsAppId = string.Empty;
    private DateTimeOffset? _releaseVersionsLoadedAtUtc;
    private ReleaseBoardCacheFile _releaseCache;
    private bool _releaseCacheLoaded;
    private DateTimeOffset? _infrastructureCheckedAtUtc;
    private readonly HashSet<string> _refreshingMachines = new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty]
    private bool _isMachineSettingsOpen;

    [ObservableProperty]
    private string _machineSettingsTitle = "Machine settings";

    [ObservableProperty]
    private string _machineSettingsServerId = string.Empty;

    [ObservableProperty]
    private string _machineSettingsAlias = string.Empty;

    [ObservableProperty]
    private string _machineSettingsHost = string.Empty;

    [ObservableProperty]
    private string _machineSettingsHetznerId = string.Empty;

    [ObservableProperty]
    private string _machineSettingsPort = "22";

    [ObservableProperty]
    private string _machineSettingsUsername = "root";

    [ObservableProperty]
    private string _machineSettingsKeyPath = string.Empty;

    [ObservableProperty]
    private string _machineSettingsPassphrase = string.Empty;

    [ObservableProperty]
    private string _machineSettingsJumpHostId = string.Empty;

    [ObservableProperty]
    private string _machineSettingsHostKeyFingerprint = string.Empty;

    [ObservableProperty]
    private bool _machineSettingsPrivilegeSudo;

    [ObservableProperty]
    private bool _machineSettingsUseSshAgent;

    private string ReleaseBoardCachePath => Path.Combine(_runtime.Paths.RootDirectory, "release-board-cache.json");

    public bool AutoScanEnabled { get; set; }

    public Task AutoRefreshSelectedAppAsync()
    {
        return RefreshSelectedAppDataAsync(true);
    }

    public async Task RefreshSelectedAppDataAsync(bool syncApps)
    {
        if (!AutoScanEnabled || IsLocked || !IsVaultUnlocked || SelectedApp is null)
        {
            return;
        }

        if (syncApps)
        {
            await SyncGitHubAppsAsync().ConfigureAwait(true);
        }

        await RefreshReleaseVersionsAsync().ConfigureAwait(true);
        if (!IsLocked && SelectedApp is not null)
        {
            await RefreshAppStatusAsync().ConfigureAwait(true);
        }
    }

    public async Task SyncGitHubAppsAsync()
    {
        if (!IsVaultUnlocked)
        {
            return;
        }

        try
        {
            var ct = CancellationToken.None;
            await RefreshVaultFromDiskIfPossibleAsync(ct).ConfigureAwait(true);
            var token = await ResolveSecretRefAsync(GlobalGitHubTokenSecretId, ct).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(token))
            {
                return;
            }

            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var owner = ws.Apps
                .Select(a => a.GitHubRepo)
                .Where(r => !string.IsNullOrWhiteSpace(r) && r.Contains('/', StringComparison.Ordinal))
                .Select(r => r.Trim().Trim('/').Split('/')[0])
                .FirstOrDefault();
            if (string.IsNullOrWhiteSpace(owner))
            {
                return;
            }

            var repos = await _runtime.GitHubRepositoryClient.ListRepositoriesAsync(owner, token, ct).ConfigureAwait(true);
            var localRoot = ws.Apps
                .Where(a => !string.IsNullOrWhiteSpace(a.LocalRepoPath))
                .Select(a => Path.GetDirectoryName(a.LocalRepoPath))
                .FirstOrDefault(dir => !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir));
            var added = new List<AppDefinition>();
            var changed = false;
            foreach (var repo in repos)
            {
                if (repo.Archived || repo.Fork || string.IsNullOrWhiteSpace(repo.FullName))
                {
                    continue;
                }

                var candidatePath = !string.IsNullOrWhiteSpace(localRoot)
                    ? Path.Combine(localRoot, repo.Name)
                    : null;
                if (candidatePath is not null && !Directory.Exists(candidatePath))
                {
                    candidatePath = null;
                }

                var existing = ws.Apps.FirstOrDefault(a => string.Equals(a.GitHubRepo, repo.FullName, StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                {
                    if (string.IsNullOrWhiteSpace(existing.LocalRepoPath) && candidatePath is not null)
                    {
                        existing.LocalRepoPath = candidatePath;
                        changed = true;
                    }

                    continue;
                }

                var app = new AppDefinition
                {
                    Id = repo.Name,
                    Name = repo.Name,
                    GitHubRepo = repo.FullName,
                    LocalRepoPath = candidatePath
                };
                ws.Apps.Add(app);
                added.Add(app);
                changed = true;
            }

            if (!changed)
            {
                return;
            }

            await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, ct).ConfigureAwait(true);
            foreach (var app in added)
            {
                Apps.Add(app);
            }

            foreach (var app in Apps)
            {
                var updated = ws.Apps.FirstOrDefault(a => string.Equals(a.Id, app.Id, StringComparison.OrdinalIgnoreCase));
                if (updated is not null && string.IsNullOrWhiteSpace(app.LocalRepoPath) && !string.IsNullOrWhiteSpace(updated.LocalRepoPath))
                {
                    app.LocalRepoPath = updated.LocalRepoPath;
                }
            }

            if (SelectedApp is null && Apps.Count > 0)
            {
                SelectedApp = Apps[0];
            }

            var names = string.Join(", ", added.Select(a => a.Id));
            StatusMessage = $"Synced apps from GitHub ({owner}): added {names}.";
            AppendLog($"Synced apps from GitHub ({owner}): added {names}.");
        }
        catch (Exception ex)
        {
            AppendLog("GitHub apps sync note: " + _runtime.Redactor.Redact(ex.Message));
        }
    }

    [ObservableProperty]
    private PageViewModelBase _currentOverlayPage;

    [ObservableProperty]
    private string _overlayTitle = string.Empty;

    [ObservableProperty]
    private bool _isOverlayOpen;

    [ObservableProperty]
    private double _overlayOriginX = 1.0;

    [ObservableProperty]
    private double _overlayOriginY = 0.0;

    [ObservableProperty]
    private bool _isNotificationsOpen;

    [ObservableProperty]
    private int _unreadAlertCount;

    [ObservableProperty]
    private string _unreadAlertBadgeText = string.Empty;

    [ObservableProperty]
    private bool _hasUnreadAlerts;

    [ObservableProperty]
    private string _appStatusTitle = "Status & certificates";

    [ObservableProperty]
    private string _appStatusSummaryText = "Status not scanned yet.";

    public ObservableCollection<ReleaseCertRow> AppCertRows { get; } = [];
    public ObservableCollection<InfrastructureMachine> InfrastructureMachines { get; } = [];

    [ObservableProperty]
    private string _releaseAppTitle = "Releases";

    [ObservableProperty]
    private string _releaseBoardStatus = "Click Refresh versions to load available GHCR tags.";

    [ObservableProperty]
    private string _versionsUrl = string.Empty;

    [ObservableProperty]
    private string _versionSearchText = string.Empty;

    partial void OnVersionSearchTextChanged(string value)
    {
        UpdateVisibleReleaseVersions();
    }

    [ObservableProperty]
    private bool _hasReleaseEnvironments;

    [ObservableProperty]
    private bool _isBuildPanelOpen;

    [ObservableProperty]
    private bool _isAppSettingsOpen;

    [ObservableProperty]
    private string _appSettingsTitle = "API tokens (all apps)";

    [ObservableProperty]
    private string _appCredentialsStatus = "Paste tokens below; they are stored encrypted in the local vault.";

    [ObservableProperty]
    private bool _isDeploySheetVisible;

    [ObservableProperty]
    private string _sheetEnvId = string.Empty;

    [ObservableProperty]
    private string _sheetEnvName = string.Empty;

    [ObservableProperty]
    private string _sheetTargetTag = string.Empty;

    [ObservableProperty]
    private string _sheetCurrentTag = string.Empty;

    [ObservableProperty]
    private string _sheetFlowText = string.Empty;

    [ObservableProperty]
    private string _sheetMetaText = string.Empty;

    [ObservableProperty]
    private string _sheetDeployButtonText = "Deploy";

    [ObservableProperty]
    private bool _sheetIsRedeploy;

    [ObservableProperty]
    private string _sheetRedeployNote = string.Empty;

    [ObservableProperty]
    private bool _sheetUpdateCompose = true;

    [ObservableProperty]
    private string _sheetPreflightSummary = string.Empty;

    [ObservableProperty]
    private string _sheetReleaseNotesText = string.Empty;

    [ObservableProperty]
    private string _sheetConfigDiffLabel = string.Empty;

    [ObservableProperty]
    private bool _isSheetPreflightVisible;

    [ObservableProperty]
    private bool _isSheetReleaseNotesVisible;

    [ObservableProperty]
    private bool _isSheetConfigDiffAvailable;

    [ObservableProperty]
    private bool _isSheetConfigDiffVisible;

    [ObservableProperty]
    private string _sheetPromotionSourceEnvId = string.Empty;

    public ObservableCollection<ReleaseEnvSummary> ReleaseEnvironments { get; } = [];
    public ObservableCollection<ReleaseVersionRow> ReleaseVersionRows { get; } = [];
    public ObservableCollection<ReleaseVersionRow> VisibleReleaseVersions { get; } = [];

    private void RebuildReleaseBoard()
    {
        EnsureReleaseBoardCacheLoaded();
        var app = SelectedApp;
        var appId = app?.Id ?? string.Empty;
        if (!string.Equals(_releaseTagsAppId, appId, StringComparison.OrdinalIgnoreCase))
        {
            _releaseTagsAppId = appId;
            _availableReleaseTags.Clear();
            _releaseVersionsLoadedAtUtc = null;
            _envStatusChips.Clear();
            _liveTagByEnv.Clear();
            AppCertRows.Clear();
            AppStatusSummaryText = "Status not scanned yet.";
            _visibleVersionLimit = InitialVisibleReleaseVersions;
            VersionSearchText = string.Empty;
            ApplyCachedApp(appId);
        }

        var appDisplay = app is null ? string.Empty : (string.IsNullOrWhiteSpace(app.Id) ? app.Name : app.Id);
        ReleaseAppTitle = app is null ? "Releases" : appDisplay + " · Releases";
        AppStatusTitle = "Status & certificates — " + (string.IsNullOrWhiteSpace(appDisplay) ? "App" : appDisplay);
        var repoSlug = app?.GitHubRepo?.Trim().Trim('/') ?? string.Empty;
        var slash = repoSlug.IndexOf('/');
        VersionsUrl = slash > 0
            ? $"https://github.com/{Uri.EscapeDataString(repoSlug[..slash])}?tab=packages&repo_name={Uri.EscapeDataString(repoSlug[(slash + 1)..])}"
            : string.Empty;

        var envs = FilteredEnvironments.ToList();
        HasReleaseEnvironments = envs.Count > 0;

        ReleaseEnvironments.Clear();
        foreach (var env in envs)
        {
            var current = env.CurrentRelease;
            var digests = current?.Digests?.Values
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .ToList() ?? [];
            var firstDigest = digests.FirstOrDefault();
            var previousRecord = env.ReleaseHistory.FirstOrDefault(r => !string.Equals(r.Tag, current?.Tag, StringComparison.OrdinalIgnoreCase))
                ?? env.ReleaseHistory.FirstOrDefault();
            var previousTag = previousRecord?.Tag ?? string.Empty;
            var canRollback = !string.IsNullOrWhiteSpace(previousTag);

            var liveTag = _liveTagByEnv.TryGetValue(env.Id, out var detectedTag) ? detectedTag : string.Empty;
            var effectiveTag = !string.IsNullOrWhiteSpace(liveTag) ? liveTag : current?.Tag;
            var summary = new ReleaseEnvSummary
            {
                EnvId = env.Id,
                Name = env.Name,
                ServerId = env.ServerId,
                DeployedTag = string.IsNullOrWhiteSpace(effectiveTag) ? "(not deployed)" : effectiveTag,
                DigestText = current is null
                    ? (string.IsNullOrWhiteSpace(liveTag) ? "No release recorded" : "Detected from running containers")
                    : (string.IsNullOrWhiteSpace(firstDigest)
                        ? "No digest recorded"
                        : ShortDigest(firstDigest) + (digests.Count > 1 ? $" · {digests.Count} images" : string.Empty)),
                DeployedAtText = current is null
                    ? (string.IsNullOrWhiteSpace(liveTag) ? "Never deployed" : "Detected from running containers")
                    : "Deployed " + LocalTime.Format(current.DeployedAtUtc, "yyyy-MM-dd HH:mm"),
                PreviousTag = previousTag,
                CanRollback = canRollback,
                RollbackText = canRollback ? "Rollback to " + previousTag : string.Empty,
                MaintenanceText = env.Maintenance.Enabled ? "Maintenance 503 is ON" : string.Empty,
                IsSelected = string.Equals(env.Id, SelectedEnvironment?.Id, StringComparison.OrdinalIgnoreCase),
                SiteUrl = ResolveSiteUrl(env)
            };
            if (_envStatusChips.TryGetValue(env.Id, out var chips))
            {
                foreach (var chip in chips)
                {
                    summary.Chips.Add(new ReleaseStatusChip { Text = chip.Text, Severity = chip.Severity });
                }
            }
            else
            {
                summary.Chips.Add(new ReleaseStatusChip { Text = "Status not scanned", Severity = "neutral" });
            }

            ReleaseEnvironments.Add(summary);
        }

        ReleaseVersionRows.Clear();
        var entries = new List<ReleaseTagEntry>(_availableReleaseTags);
        foreach (var env in envs)
        {
            var candidateTags = new List<string>();
            if (_liveTagByEnv.TryGetValue(env.Id, out var liveTag) && !string.IsNullOrWhiteSpace(liveTag))
            {
                candidateTags.Add(liveTag);
            }

            if (!string.IsNullOrWhiteSpace(env.CurrentRelease?.Tag) &&
                !candidateTags.Contains(env.CurrentRelease.Tag, StringComparer.OrdinalIgnoreCase))
            {
                candidateTags.Add(env.CurrentRelease.Tag);
            }

            foreach (var tag in candidateTags)
            {
                if (string.IsNullOrWhiteSpace(tag) ||
                    entries.Any(e => string.Equals(e.Tag, tag, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                entries.Add(new ReleaseTagEntry
                {
                    Tag = tag,
                    Digest = string.Equals(env.CurrentRelease?.Tag, tag, StringComparison.OrdinalIgnoreCase)
                        ? env.CurrentRelease?.Digests?.Values.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d)) ?? string.Empty
                        : string.Empty,
                    IsPinned = true
                });
            }
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var deployedOn = envs
                .Where(e => IsTagDeployedOnEnv(e, entry.Tag))
                .Select(e => e.Name)
                .ToList();
            var metaParts = new List<string>();
            if (entry.CreatedAtUtc.HasValue)
            {
                metaParts.Add(LocalTime.Format(entry.CreatedAtUtc.Value, "yyyy-MM-dd"));
            }

            if (entry.TotalRepos > 0)
            {
                metaParts.Add($"{entry.RepoCount}/{entry.TotalRepos} image repos");
            }

            metaParts.Add(deployedOn.Count > 0 ? "Deployed on " + string.Join(", ", deployedOn) : "Not deployed");
            if (entry.IsPinned)
            {
                metaParts.Add("not in registry list");
            }

            var row = new ReleaseVersionRow
            {
                Tag = entry.Tag,
                DigestText = string.IsNullOrWhiteSpace(entry.Digest) ? "Digest unavailable" : ShortDigest(entry.Digest),
                MetaText = string.Join(" · ", metaParts),
                IsLatest = i == 0 && !entry.IsPinned && entry.TotalRepos > 0,
                IsCurrentAnywhere = deployedOn.Count > 0
            };

            foreach (var env in envs)
            {
                var isDeployed = IsTagDeployedOnEnv(env, entry.Tag);
                row.Cells.Add(new ReleaseMatrixCell
                {
                    EnvId = env.Id,
                    EnvName = env.Name,
                    Tag = entry.Tag,
                    IsDeployed = isDeployed,
                    Tooltip = isDeployed
                        ? $"{entry.Tag} is already deployed on {env.Name}. Click to re-deploy (confirmation required)."
                        : $"Deploy {entry.Tag} to {env.Name}"
                });
            }

            ReleaseVersionRows.Add(row);
        }

        UpdateVisibleReleaseVersions();

        if (envs.Count == 0)
        {
            ReleaseBoardStatus = "No environments configured for this app. Add environments in Operations → Bootstrap & Fleet.";
        }
        else if (_availableReleaseTags.Count == 0)
        {
            ReleaseBoardStatus = $"{envs.Count} environment(s) · showing deployed versions · click Refresh versions to load available GHCR tags.";
        }
        else
        {
            var updated = _releaseVersionsLoadedAtUtc.HasValue
                ? " · updated " + LocalTime.Format(_releaseVersionsLoadedAtUtc.Value, "HH:mm:ss")
                : string.Empty;
            ReleaseBoardStatus = $"{envs.Count} environment(s) · {_availableReleaseTags.Count} available version(s){updated}";
        }
    }

    [RelayCommand]
    private async Task RefreshReleaseVersionsAsync()
    {
        var targetAppId = SelectedApp?.Id ?? string.Empty;
        if (string.IsNullOrWhiteSpace(targetAppId))
        {
            StatusMessage = "Select an app first.";
            return;
        }

        var envIds = FilteredEnvironments.Select(e => e.Id).ToList();
        await RunRefreshAsync("Refresh available versions", async ct =>
        {
            await RefreshVaultFromDiskIfPossibleAsync(ct).ConfigureAwait(true);
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var envs = ws.Environments
                .Where(e => envIds.Any(id => string.Equals(id, e.Id, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            var repos = envs
                .SelectMany(e => e.Images.Values)
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(r => r.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (repos.Count == 0)
            {
                var app = ws.FindApp(targetAppId) ?? SelectedApp;
                var repoSlug = app?.GitHubRepo?.Trim().Trim('/') ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(repoSlug) && repoSlug.Contains('/', StringComparison.Ordinal))
                {
                    repos.Add("ghcr.io/" + repoSlug);
                }
            }

            if (repos.Count == 0)
            {
                _availableReleaseTags.Clear();
                _releaseVersionsLoadedAtUtc = null;
                RebuildReleaseBoard();
                PersistReleaseBoardCache(targetAppId);
                return "No image repositories configured for this app.";
            }

            var token = await ResolveGhcrTokenAsync(envs, ct).ConfigureAwait(true);
            var tagMap = new Dictionary<string, ReleaseTagEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var repo in repos)
            {
                var tags = await _runtime.RegistryClient.ListTagsAsync(repo, token, ct).ConfigureAwait(true);
                foreach (var tagInfo in tags)
                {
                    var tag = tagInfo.Tag?.Trim();
                    if (string.IsNullOrWhiteSpace(tag) || MutableReleaseAliases.Contains(tag))
                    {
                        continue;
                    }

                    if (!tagMap.TryGetValue(tag, out var entry))
                    {
                        entry = new ReleaseTagEntry { Tag = tag, PrimaryRepo = repo };
                        tagMap[tag] = entry;
                    }

                    entry.RepoCount++;
                }
            }

            var candidates = SortReleaseTags(tagMap.Keys).Take(MaxAvailableReleaseVersions * 2).ToList();
            foreach (var tag in candidates)
            {
                var entry = tagMap[tag];
                entry.TotalRepos = repos.Count;
                if (string.IsNullOrWhiteSpace(entry.PrimaryRepo))
                {
                    continue;
                }

                try
                {
                    var metadata = await _runtime.RegistryClient.ResolveTagMetadataAsync(entry.PrimaryRepo, entry.Tag, token, ct).ConfigureAwait(true);
                    entry.Digest = metadata.Digest ?? string.Empty;
                    entry.CreatedAtUtc = metadata.CreatedAtUtc;
                }
                catch (Exception ex)
                {
                    AppendLog($"Version metadata lookup failed for {entry.Tag}: {_runtime.Redactor.Redact(ex.Message)}");
                }
            }

            candidates.Sort((a, b) =>
            {
                var dateA = tagMap[a].CreatedAtUtc;
                var dateB = tagMap[b].CreatedAtUtc;
                if (dateA.HasValue && dateB.HasValue && dateA.Value != dateB.Value)
                {
                    return dateB.Value.CompareTo(dateA.Value);
                }

                if (dateA.HasValue != dateB.HasValue)
                {
                    return dateA.HasValue ? -1 : 1;
                }

                return CompareReleaseTagsDesc(a, b);
            });
            var sortedTags = candidates.Take(MaxAvailableReleaseVersions).ToList();

            _availableReleaseTags.Clear();
            foreach (var tag in sortedTags)
            {
                _availableReleaseTags.Add(tagMap[tag]);
            }

            if (!string.Equals(SelectedApp?.Id, targetAppId, StringComparison.OrdinalIgnoreCase))
            {
                return "App changed while loading versions; refresh skipped.";
            }

            _releaseVersionsLoadedAtUtc = DateTimeOffset.UtcNow;
            _visibleVersionLimit = InitialVisibleReleaseVersions;
            RebuildReleaseBoard();
            PersistReleaseBoardCache(targetAppId);
            return $"Loaded {_availableReleaseTags.Count} available version(s) from {repos.Count} image repositor{(repos.Count == 1 ? "y" : "ies")}.";
        }).ConfigureAwait(true);
    }

    private async Task<string> ResolveGhcrTokenAsync(List<EnvironmentDefinition> envs, CancellationToken ct)
    {
        if (!IsVaultUnlocked)
        {
            return null;
        }

        var globalToken = await ResolveSecretRefAsync(GlobalGitHubTokenSecretId, ct).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(globalToken))
        {
            return globalToken;
        }

        var app = (envs.Count > 0
            ? Apps.FirstOrDefault(a => string.Equals(a.Id, envs[0].AppId, StringComparison.OrdinalIgnoreCase))
            : null) ?? SelectedApp;
        if (app is not null)
        {
            var appToken = await ResolveSecretRefAsync(app.GhcrTokenSecretRef, ct).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(appToken))
            {
                return appToken;
            }

            appToken = await ResolveSecretRefAsync(app.GitHubTokenSecretRef, ct).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(appToken))
            {
                return appToken;
            }
        }

        foreach (var env in envs)
        {
            var token = await ResolveSecretRefAsync(env.GhcrTokenSecretRef, ct).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(token))
            {
                return token;
            }

            token = await ResolveSecretRefAsync(env.GitHubTokenSecretRef, ct).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(token))
            {
                return token;
            }
        }

        foreach (var fallbackId in new[] { "global/GHCR_PAT" })
        {
            var token = await ResolveSecretRefAsync(fallbackId, ct).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(token))
            {
                return token;
            }
        }

        return null;
    }

    private void EnsureReleaseBoardCacheLoaded()
    {
        if (_releaseCacheLoaded)
        {
            return;
        }

        _releaseCacheLoaded = true;
        _releaseCache = new ReleaseBoardCacheFile();
        try
        {
            if (!File.Exists(ReleaseBoardCachePath))
            {
                return;
            }

            var json = File.ReadAllText(ReleaseBoardCachePath);
            var loaded = JsonSerializer.Deserialize<ReleaseBoardCacheFile>(json, ReleaseCacheJson);
            if (loaded is null)
            {
                return;
            }

            _releaseCache.Apps = new Dictionary<string, ReleaseAppCache>(loaded.Apps ?? [], StringComparer.OrdinalIgnoreCase);
            _releaseCache.Infrastructure = loaded.Infrastructure ?? [];
            _releaseCache.InfrastructureCheckedAtUtc = loaded.InfrastructureCheckedAtUtc;
            _releaseCache.ServerDetails = new Dictionary<string, ServerDetailCacheEntry>(loaded.ServerDetails ?? [], StringComparer.OrdinalIgnoreCase);
            _infrastructureCheckedAtUtc = loaded.InfrastructureCheckedAtUtc;
            if (_releaseCache.Infrastructure.Count > 0 && InfrastructureMachines.Count == 0)
            {
                foreach (var machine in _releaseCache.Infrastructure)
                {
                    InfrastructureMachines.Add(new InfrastructureMachine
                    {
                        ServerId = machine.ServerId,
                        Alias = machine.Alias,
                        Host = machine.Host,
                        StatusText = machine.StatusText,
                        StatusSeverity = machine.StatusSeverity,
                        CpuText = machine.CpuText,
                        MemoryText = machine.MemoryText,
                        DiskText = machine.DiskText,
                        Uptime = machine.Uptime,
                        Error = machine.Error,
                        HetznerServerId = machine.HetznerServerId,
                        ProviderText = machine.ProviderText
                    });
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or NotSupportedException)
        {
            _releaseCache = new ReleaseBoardCacheFile();
        }
    }

    private void ApplyCachedApp(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId) ||
            _releaseCache is null ||
            !_releaseCache.Apps.TryGetValue(appId, out var cached) ||
            cached is null)
        {
            return;
        }

        _availableReleaseTags.Clear();
        foreach (var entry in cached.AvailableVersions ?? [])
        {
            _availableReleaseTags.Add(new ReleaseTagEntry
            {
                Tag = entry.Tag,
                Digest = entry.Digest,
                PrimaryRepo = entry.PrimaryRepo,
                RepoCount = entry.RepoCount,
                TotalRepos = entry.TotalRepos,
                IsPinned = entry.IsPinned,
                CreatedAtUtc = entry.CreatedAtUtc
            });
        }

        _releaseVersionsLoadedAtUtc = cached.VersionsLoadedAtUtc;

        _envStatusChips.Clear();
        foreach (var pair in cached.EnvChips ?? [])
        {
            _envStatusChips[pair.Key] = [.. (pair.Value ?? []).Select(c => new ReleaseStatusChip { Text = c.Text, Severity = c.Severity })];
        }

        _liveTagByEnv.Clear();
        foreach (var pair in cached.LiveTags ?? [])
        {
            if (!string.IsNullOrWhiteSpace(pair.Value))
            {
                _liveTagByEnv[pair.Key] = pair.Value;
            }
        }

        AppCertRows.Clear();
        foreach (var row in cached.CertRows ?? [])
        {
            AppCertRows.Add(new ReleaseCertRow
            {
                Domain = row.Domain,
                Environment = row.Environment,
                DaysLeft = row.DaysLeft,
                State = row.State,
                Issuer = row.Issuer,
                Severity = row.Severity
            });
        }

        if (!string.IsNullOrWhiteSpace(cached.StatusSummary))
        {
            AppStatusSummaryText = cached.StatusSummary;
        }
    }

    private void PersistReleaseBoardCache(string appIdOverride = null)
    {
        try
        {
            EnsureReleaseBoardCacheLoaded();
            var appId = appIdOverride ?? SelectedApp?.Id ?? _releaseTagsAppId;
            if (!string.IsNullOrWhiteSpace(appId))
            {
                _releaseCache.Apps[appId] = new ReleaseAppCache
                {
                    AvailableVersions = [.. _availableReleaseTags.Select(e => new ReleaseTagCacheEntry
                    {
                        Tag = e.Tag,
                        Digest = e.Digest,
                        PrimaryRepo = e.PrimaryRepo,
                        RepoCount = e.RepoCount,
                        TotalRepos = e.TotalRepos,
                        IsPinned = e.IsPinned,
                        CreatedAtUtc = e.CreatedAtUtc
                    })],
                    VersionsLoadedAtUtc = _releaseVersionsLoadedAtUtc,
                    EnvChips = _envStatusChips.ToDictionary(
                        pair => pair.Key,
                        pair => pair.Value.Select(c => new ReleaseStatusChip { Text = c.Text, Severity = c.Severity }).ToList(),
                        StringComparer.OrdinalIgnoreCase),
                    LiveTags = new Dictionary<string, string>(_liveTagByEnv, StringComparer.OrdinalIgnoreCase),
                    CertRows = [.. AppCertRows.Select(r => new ReleaseCertRow
                    {
                        Domain = r.Domain,
                        Environment = r.Environment,
                        DaysLeft = r.DaysLeft,
                        State = r.State,
                        Issuer = r.Issuer,
                        Severity = r.Severity
                    })],
                    StatusSummary = AppStatusSummaryText,
                    StatusCheckedAtUtc = DateTimeOffset.UtcNow,
                    SavedAtUtc = DateTimeOffset.UtcNow
                };
            }

            _releaseCache.Infrastructure = [.. InfrastructureMachines.Select(m => new InfrastructureMachine
            {
                ServerId = m.ServerId,
                Alias = m.Alias,
                Host = m.Host,
                StatusText = m.StatusText,
                StatusSeverity = m.StatusSeverity,
                CpuText = m.CpuText,
                MemoryText = m.MemoryText,
                DiskText = m.DiskText,
                Uptime = m.Uptime,
                Error = m.Error,
                HetznerServerId = m.HetznerServerId,
                ProviderText = m.ProviderText
            })];

            _releaseCache.InfrastructureCheckedAtUtc = _infrastructureCheckedAtUtc;
            var json = JsonSerializer.Serialize(_releaseCache, ReleaseCacheJson);
            File.WriteAllText(ReleaseBoardCachePath, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            AppendLog("Release board cache note: " + _runtime.Redactor.Redact(ex.Message));
        }
    }

    private void UpdateVisibleReleaseVersions()
    {
        VisibleReleaseVersions.Clear();
        var query = VersionSearchText?.Trim() ?? string.Empty;
        var matches = ReleaseVersionRows.Where(row =>
            string.IsNullOrWhiteSpace(query) ||
            row.Tag.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            row.DigestText.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            row.MetaText.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        var limit = Math.Max(InitialVisibleReleaseVersions, _visibleVersionLimit);
        foreach (var row in matches.Take(limit))
        {
            VisibleReleaseVersions.Add(row);
        }

        var remaining = matches.Count - VisibleReleaseVersions.Count;
        HasMoreVersions = remaining > 0;
        LoadMoreVersionsText = remaining > 0 ? $"Load more ({remaining} remaining)" : string.Empty;
    }

    [RelayCommand]
    private void LoadMoreVersions()
    {
        _visibleVersionLimit += InitialVisibleReleaseVersions;
        UpdateVisibleReleaseVersions();
    }

    [RelayCommand]
    private void OpenOverlay(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || !_pages.TryGetValue(key, out var page))
        {
            return;
        }

        var title = key switch
        {
            "status" => AppStatusTitle,
            "parameters" => "Parameters & .env",
            "logs" => "Logs & control",
            "secrets" => "Secrets & vault",
            "audit" => "History & audit",
            "operations" => "Operations",
            "settings" => "Settings",
            _ => key
        };
        if (string.Equals(key, "operations", StringComparison.OrdinalIgnoreCase))
        {
            PrepareNewEnvironmentForm();
        }

        ShowOverlay(page, title);
    }

    private void PrepareNewEnvironmentForm()
    {
        if (string.IsNullOrWhiteSpace(NewEnvAppId) && SelectedApp is not null)
        {
            NewEnvAppId = SelectedApp.Id;
        }
        else if (string.IsNullOrWhiteSpace(NewEnvId) && string.IsNullOrWhiteSpace(NewEnvDeployPath))
        {
            var appId = string.IsNullOrWhiteSpace(NewEnvAppId) ? SelectedApp?.Id : NewEnvAppId;
            if (!string.IsNullOrWhiteSpace(appId))
            {
                LoadNewEnvRequiredVars(appId);
            }
        }
    }

    [RelayCommand]
    private void CloseOverlay()
    {
        IsOverlayOpen = false;
    }

    private void ShowOverlay(PageViewModelBase page, string title, double originX = 1.0, double originY = 0.0)
    {
        if (page is null)
        {
            return;
        }

        OverlayOriginX = originX;
        OverlayOriginY = originY;
        CurrentOverlayPage = page;
        OverlayTitle = title;
        IsOverlayOpen = true;
    }

    private void OpenEnvTool(ReleaseEnvSummary envCard, string key, string toolTitle)
    {
        if (envCard is null)
        {
            return;
        }

        var env = FindReleaseEnv(envCard.EnvId);
        if (env is not null)
        {
            SelectedEnvironment = env;
        }

        if (!_pages.TryGetValue(key, out var page))
        {
            return;
        }

        if (string.Equals(key, "operations", StringComparison.OrdinalIgnoreCase))
        {
            PrepareNewEnvironmentForm();
        }

        ShowOverlay(page, $"{toolTitle} — {envCard.Name}");
    }

    [RelayCommand]
    private void OpenEnvStatus(ReleaseEnvSummary envCard)
    {
        if (envCard is null)
        {
            return;
        }

        var env = FindReleaseEnv(envCard.EnvId);
        if (env is not null)
        {
            SelectedEnvironment = env;
        }

        ShowOverlay(_pages["status"], AppStatusTitle);
        if (_envStatusChips.Count == 0 && !IsBusy)
        {
            _ = RefreshAppStatusAsync();
        }
    }

    [RelayCommand]
    private void OpenEnvLogs(ReleaseEnvSummary envCard)
    {
        OpenEnvTool(envCard, "logs", "Logs & control");
    }

    [RelayCommand]
    private void OpenEnvParameters(ReleaseEnvSummary envCard)
    {
        OpenEnvTool(envCard, "parameters", "Parameters & .env");
    }

    [RelayCommand]
    private void OpenEnvOperations(ReleaseEnvSummary envCard)
    {
        OpenEnvTool(envCard, "operations", "Operations");
    }

    [RelayCommand]
    private async Task RefreshAppStatusAsync()
    {
        var app = SelectedApp;
        if (app is null)
        {
            AppStatusSummaryText = "No app selected.";
            return;
        }

        var targetAppId = app.Id;
        var appEnvIds = FilteredEnvironments.Select(e => e.Id).ToList();
        if (appEnvIds.Count == 0)
        {
            AppStatusSummaryText = "No environments configured for this app.";
            AppCertRows.Clear();
            _envStatusChips.Clear();
            RebuildReleaseBoard();
            return;
        }

        await RunRefreshAsync("Scan status & certificates", async ct =>
        {
            await RefreshVaultFromDiskIfPossibleAsync(ct).ConfigureAwait(true);
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var appEnvs = ws.Environments
                .Where(e => appEnvIds.Any(id => string.Equals(id, e.Id, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            var scopedWs = new Workspace
            {
                Servers = ws.Servers,
                Apps = ws.Apps,
                Environments = appEnvs,
                CustomTemplates = ws.CustomTemplates
            };

            var certs = new List<CertStatus>();
            foreach (var env in appEnvs)
            {
                var primaryDomain = ResolvePrimaryDomain(env);
                if (string.IsNullOrWhiteSpace(primaryDomain))
                {
                    continue;
                }

                try
                {
                    var status = await _runtime.TlsProbe.ProbeAsync(primaryDomain, 443, AppSettings.CertWarnDays, AppSettings.CertCriticalDays, ct).ConfigureAwait(true);
                    status.EnvironmentId = env.Id;
                    certs.Add(status);
                }
                catch (Exception ex)
                {
                    certs.Add(new CertStatus
                    {
                        Domain = primaryDomain,
                        EnvironmentId = env.Id,
                        State = CertThresholdState.Error,
                        DaysLeft = 0,
                        Error = _runtime.Redactor.Redact(ex.Message)
                    });
                }
            }

            if (!string.Equals(SelectedApp?.Id, targetAppId, StringComparison.OrdinalIgnoreCase))
            {
                return "App changed while scanning status; scan result skipped.";
            }

            AppCertRows.Clear();
            foreach (var cert in certs)
            {
                var envName = appEnvs.FirstOrDefault(e => string.Equals(e.Id, cert.EnvironmentId, StringComparison.OrdinalIgnoreCase))?.Name
                    ?? cert.EnvironmentId;
                AppCertRows.Add(new ReleaseCertRow
                {
                    Domain = cert.Domain,
                    Environment = envName,
                    DaysLeft = cert.DaysLeft,
                    State = cert.State.ToString(),
                    Issuer = cert.Issuer,
                    Severity = CertSeverity(cert.State)
                });
            }

            _envStatusChips.Clear();
            foreach (var env in appEnvs)
            {
                var chips = new List<ReleaseStatusChip>();

                var health = new List<HttpProbeResult>();
                var siteUrl = ResolveSiteUrl(env);
                if (!string.IsNullOrWhiteSpace(siteUrl))
                {
                    var probeUrl = siteUrl.EndsWith('/') ? siteUrl : siteUrl + "/";
                    try
                    {
                        health.Add(await _runtime.HttpProbe.ProbeAsync(probeUrl, 200, null, null, ct).ConfigureAwait(true));
                    }
                    catch (Exception ex)
                    {
                        AppendLog($"Health probe note ({env.Name}): {_runtime.Redactor.Redact(ex.Message)}");
                    }
                }

                if (health.Count == 0)
                {
                    chips.Add(new ReleaseStatusChip { Text = "Health n/a", Severity = "neutral" });
                }
                else
                {
                    var okCount = health.Count(h => h.Success);
                    chips.Add(okCount == health.Count
                        ? new ReleaseStatusChip { Text = "Healthy", Severity = "ok" }
                        : new ReleaseStatusChip { Text = $"{health.Count - okCount} unhealthy", Severity = "error" });
                }

                var envCerts = certs.Where(c => string.Equals(c.EnvironmentId, env.Id, StringComparison.OrdinalIgnoreCase)).ToList();
                if (envCerts.Count == 0)
                {
                    chips.Add(new ReleaseStatusChip { Text = "No certs", Severity = "neutral" });
                }
                else
                {
                    var minDays = envCerts.Min(c => c.DaysLeft);
                    var certSeverity = envCerts.Any(c => c.State is CertThresholdState.Expired or CertThresholdState.Error or CertThresholdState.Critical)
                        ? "error"
                        : envCerts.Any(c => c.State == CertThresholdState.Warning) ? "warn" : "ok";
                    chips.Add(new ReleaseStatusChip
                    {
                        Text = minDays <= 0 ? "Cert expired" : $"Certs {minDays}d",
                        Severity = certSeverity
                    });
                }

                _envStatusChips[env.Id] = chips;
            }

            if (!string.Equals(SelectedApp?.Id, targetAppId, StringComparison.OrdinalIgnoreCase))
            {
                return "App changed while scanning status; scan result skipped.";
            }

            var criticalCerts = certs.Count(c => c.State is CertThresholdState.Critical or CertThresholdState.Expired or CertThresholdState.Error);
            AppStatusSummaryText = $"Checked {LocalTime.Format(DateTimeOffset.UtcNow, "HH:mm:ss")} · {appEnvs.Count} env(s) · {certs.Count} cert(s) · {criticalCerts} critical · {InfrastructureMachines.Count} machine(s)";
            RebuildReleaseBoard();
            PersistReleaseBoardCache(targetAppId);
            if (criticalCerts > 0)
            {
                _runtime.Notifications.Notify(NotificationSeverity.Warning, "TLS certificates need attention", $"{AppStatusTitle}: {criticalCerts} critical/expired.");
            }

            return AppStatusSummaryText;
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RefreshEnvLiveTagAsync(ReleaseEnvSummary envCard)
    {
        if (envCard is null)
        {
            return;
        }

        var targetAppId = SelectedApp?.Id ?? string.Empty;
        await RunRefreshAsync($"Detect deployed tag via SSH ({envCard.Name})", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var env = ws.FindEnvironment(envCard.EnvId);
            if (env is null)
            {
                return "Environment not found.";
            }

            await DetectLiveDeployedTagAsync(ws, env, ct).ConfigureAwait(true);
            if (string.Equals(SelectedApp?.Id, targetAppId, StringComparison.OrdinalIgnoreCase))
            {
                RebuildReleaseBoard();
                PersistReleaseBoardCache(targetAppId);
            }

            return _liveTagByEnv.TryGetValue(env.Id, out var tag) && !string.IsNullOrWhiteSpace(tag)
                ? $"Detected deployed tag '{tag}' on {env.Name} via SSH."
                : $"No running container image tag detected on {env.Name}.";
        }).ConfigureAwait(true);
    }

    private async Task DetectLiveDeployedTagAsync(Workspace ws, EnvironmentDefinition env, CancellationToken ct)
    {
        try
        {
            var srv = ws.FindServer(env.ServerId);
            if (srv is null)
            {
                _liveTagByEnv.Remove(env.Id);
                return;
            }

            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var containers = await _runtime.ComposeExecutor.GetStatusAsync(session, env, ct).ConfigureAwait(true);
            var tags = containers
                .Where(c => string.Equals(c.State, "running", StringComparison.OrdinalIgnoreCase))
                .Select(c => ExtractImageTag(c.Image))
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();
            if (tags.Count == 0)
            {
                _liveTagByEnv.Remove(env.Id);
                return;
            }

            _liveTagByEnv[env.Id] = tags
                .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .First();
        }
        catch (Exception ex)
        {
            AppendLog($"Live tag detection note ({env.Name}): {_runtime.Redactor.Redact(ex.Message)}");
        }
    }

    private bool IsTagDeployedOnEnv(EnvironmentDefinition env, string tag)
    {
        return string.Equals(ResolveDeployedTag(env), tag, StringComparison.OrdinalIgnoreCase);
    }

    private string ResolveDeployedTag(EnvironmentDefinition env)
    {
        if (_liveTagByEnv.TryGetValue(env.Id, out var live) && !string.IsNullOrWhiteSpace(live))
        {
            return live;
        }

        return env.CurrentRelease?.Tag;
    }

    private bool IsSameAsDeployed(EnvironmentDefinition env, string tag)
    {
        return string.Equals(ResolveDeployedTag(env)?.Trim(), tag?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractImageTag(string image)
    {
        if (string.IsNullOrWhiteSpace(image))
        {
            return string.Empty;
        }

        var value = image.Trim();
        var at = value.IndexOf('@');
        if (at >= 0)
        {
            value = value[..at];
        }

        if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var lastSlash = value.LastIndexOf('/');
        var lastColon = value.LastIndexOf(':');
        if (lastColon > lastSlash && lastColon < value.Length - 1)
        {
            return value[(lastColon + 1)..];
        }

        return string.Empty;
    }

    private static string ResolvePrimaryDomain(EnvironmentDefinition env)
    {
        var declared = env.Domains.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d));
        if (!string.IsNullOrWhiteSpace(declared))
        {
            var value = declared.Trim();
            var candidate = value.Contains("://", StringComparison.Ordinal) ? value : "https://" + value;
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                return uri.Host;
            }

            return value.Trim('/');
        }

        var healthUrl = env.HealthUrls.FirstOrDefault(u =>
            Uri.TryCreate(u, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            !string.IsNullOrWhiteSpace(uri.Host));
        return healthUrl is null ? string.Empty : new Uri(healthUrl).Host;
    }

    private static string ResolveSiteUrl(EnvironmentDefinition env)
    {
        var domain = env.Domains.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d));
        if (!string.IsNullOrWhiteSpace(domain))
        {
            var value = domain.Trim();
            if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }

            return "https://" + value.Trim('/');
        }

        return env.HealthUrls.FirstOrDefault(u =>
            Uri.TryCreate(u, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)) ?? string.Empty;
    }

    private static string CertSeverity(CertThresholdState state)
    {
        return state switch
        {
            CertThresholdState.Healthy => "ok",
            CertThresholdState.Warning => "warn",
            CertThresholdState.Critical => "error",
            CertThresholdState.Expired => "error",
            CertThresholdState.Error => "error",
            _ => "neutral"
        };
    }

    [RelayCommand]
    private void OpenNotifications()
    {
        UpdateUnreadAlerts();
        IsNotificationsOpen = true;
    }

    [RelayCommand]
    private void CloseNotifications()
    {
        IsNotificationsOpen = false;
    }

    [RelayCommand]
    private void MarkAllNotificationsRead()
    {
        _runtime.Notifications.MarkAllRead();
        foreach (var item in NotificationHistory)
        {
            item.IsRead = true;
        }

        UpdateUnreadAlerts();
    }

    [RelayCommand]
    private void OpenNotification(NotificationItem item)
    {
        if (item is null)
        {
            return;
        }

        item.IsRead = true;
        UpdateUnreadAlerts();
        IsNotificationsOpen = false;

        var env = Environments.FirstOrDefault(e =>
            !string.IsNullOrWhiteSpace(item.EnvironmentId) &&
            string.Equals(e.Id, item.EnvironmentId, StringComparison.OrdinalIgnoreCase));
        if (env is not null)
        {
            var app = Apps.FirstOrDefault(a => string.Equals(a.Id, env.AppId, StringComparison.OrdinalIgnoreCase));
            if (app is not null && !ReferenceEquals(SelectedApp, app))
            {
                SelectedApp = app;
            }

            SelectedEnvironment = env;
        }

        ShowOverlay(_pages["status"], AppStatusTitle);
    }

    public void UpdateUnreadAlerts()
    {
        var count = NotificationHistory.Count(n => !n.IsRead && n.Severity is NotificationSeverity.Warning or NotificationSeverity.Error);
        UnreadAlertCount = count;
        UnreadAlertBadgeText = count > 9 ? "9+" : count.ToString(CultureInfo.InvariantCulture);
        HasUnreadAlerts = count > 0;
    }

    [RelayCommand]
    private void SelectReleaseEnvironment(ReleaseEnvSummary envCard)
    {
        if (envCard is null)
        {
            return;
        }

        var env = FindReleaseEnv(envCard.EnvId);
        if (env is not null && !ReferenceEquals(SelectedEnvironment, env))
        {
            SelectedEnvironment = env;
        }
    }

    [RelayCommand]
    private void ToggleBuildPanel()
    {
        IsBuildPanelOpen = !IsBuildPanelOpen;
    }

    [RelayCommand]
    private async Task OpenAppSettingsAsync()
    {
        IsAppSettingsOpen = true;
        AppCredentialsStatus = await BuildGlobalTokenStatusAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void CloseAppSettings()
    {
        IsAppSettingsOpen = false;
    }

    public Task<bool> SaveGitHubTokenAsync(string token)
    {
        return SaveApiTokensAsync(token, null);
    }

    public async Task<bool> SaveApiTokensAsync(string githubToken, string hetznerToken)
    {
        var github = (githubToken ?? string.Empty).Trim();
        var hetzner = (hetznerToken ?? string.Empty).Trim();
        if (github.Length == 0 && hetzner.Length == 0)
        {
            AppCredentialsStatus = "Enter at least one token.";
            return false;
        }

        if (!IsVaultUnlocked)
        {
            AppCredentialsStatus = "Vault is locked.";
            return false;
        }

        try
        {
            var ct = CancellationToken.None;
            var saved = new List<string>();
            if (github.Length > 0)
            {
                await _runtime.Vault.SetSecretAsync(
                    GlobalGitHubTokenSecretId,
                    github,
                    new SecretMetadata
                    {
                        Id = GlobalGitHubTokenSecretId,
                        Scope = "global",
                        Description = "GitHub classic PAT for Localee (repo + read:packages)"
                    },
                    "saved from Releases settings",
                    ct).ConfigureAwait(true);
                saved.Add("GitHub token");
            }

            if (hetzner.Length > 0)
            {
                await _runtime.Vault.SetSecretAsync(
                    GlobalHetznerTokenSecretId,
                    hetzner,
                    new SecretMetadata
                    {
                        Id = GlobalHetznerTokenSecretId,
                        Scope = "global",
                        Description = "Hetzner Cloud API token for Localee"
                    },
                    "saved from Releases settings",
                    ct).ConfigureAwait(true);
                saved.Add("Hetzner token");
            }

            await _runtime.Vault.PopulateRedactorAsync(_runtime.Redactor, ct).ConfigureAwait(true);
            await RefreshSecretsAsync().ConfigureAwait(true);

            AppCredentialsStatus = "Saved: " + string.Join(", ", saved) + ". " + await BuildGlobalTokenStatusAsync().ConfigureAwait(true);
            StatusMessage = "Saved API tokens (" + string.Join(", ", saved) + ").";
            AppendLog("Saved API tokens: " + string.Join(", ", saved) + ".");
            if (hetzner.Length > 0)
            {
                _infrastructureCheckedAtUtc = null;
                await RefreshInfrastructureCoreAsync().ConfigureAwait(true);
            }

            return true;
        }
        catch (Exception ex)
        {
            var safe = _runtime.Redactor.Redact(ex.Message);
            AppCredentialsStatus = "Save failed: " + safe;
            StatusMessage = "Save token failed: " + safe;
            return false;
        }
    }

    public async Task<(string GitHubToken, string HetznerToken)> GetStoredTokensAsync()
    {
        try
        {
            await RefreshVaultFromDiskIfPossibleAsync(CancellationToken.None).ConfigureAwait(true);
            var github = await ResolveSecretRefAsync(GlobalGitHubTokenSecretId, CancellationToken.None).ConfigureAwait(true) ?? string.Empty;
            var hetzner = await ResolveSecretRefAsync(GlobalHetznerTokenSecretId, CancellationToken.None).ConfigureAwait(true) ?? string.Empty;
            return (github, hetzner);
        }
        catch (Exception ex)
        {
            AppendLog("Read stored tokens note: " + _runtime.Redactor.Redact(ex.Message));
            return (string.Empty, string.Empty);
        }
    }

    private async Task<string> BuildGlobalTokenStatusAsync()
    {
        try
        {
            await RefreshVaultFromDiskIfPossibleAsync(CancellationToken.None).ConfigureAwait(true);
            var github = await ResolveSecretRefAsync(GlobalGitHubTokenSecretId, CancellationToken.None).ConfigureAwait(true);
            var hetzner = await ResolveSecretRefAsync(GlobalHetznerTokenSecretId, CancellationToken.None).ConfigureAwait(true);
            var githubText = string.IsNullOrWhiteSpace(github)
                ? $"GitHub token: not configured ({GlobalGitHubTokenSecretId})"
                : $"GitHub token: configured ({GlobalGitHubTokenSecretId})";
            var hetznerText = string.IsNullOrWhiteSpace(hetzner)
                ? $"Hetzner token: not configured ({GlobalHetznerTokenSecretId})"
                : $"Hetzner token: configured ({GlobalHetznerTokenSecretId})";
            return githubText + " · " + hetznerText + ".";
        }
        catch (Exception ex)
        {
            return "Token status unavailable: " + _runtime.Redactor.Redact(ex.Message);
        }
    }

    public async Task RefreshInfrastructureIfDueAsync()
    {
        if (IsLocked || !IsVaultUnlocked)
        {
            return;
        }

        if (_infrastructureCheckedAtUtc.HasValue &&
            DateTimeOffset.UtcNow - _infrastructureCheckedAtUtc.Value < TimeSpan.FromMinutes(5))
        {
            return;
        }

        await RefreshInfrastructureCoreAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RefreshInfrastructureNowAsync()
    {
        await RefreshInfrastructureCoreAsync().ConfigureAwait(true);
    }

    private async Task RefreshInfrastructureCoreAsync()
    {
        if (IsLocked || !IsVaultUnlocked)
        {
            return;
        }

        try
        {
            var ct = CancellationToken.None;
            await RefreshVaultFromDiskIfPossibleAsync(ct).ConfigureAwait(true);
            var hetznerToken = await ResolveSecretRefAsync(GlobalHetznerTokenSecretId, ct).ConfigureAwait(true);
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var machines = await Task.WhenAll(ws.Servers.Select(srv => QueryInfrastructureMachineAsync(ws, srv, hetznerToken, ct))).ConfigureAwait(true);

            InfrastructureMachines.Clear();
            foreach (var machine in machines)
            {
                InfrastructureMachines.Add(machine);
            }

            _infrastructureCheckedAtUtc = DateTimeOffset.UtcNow;
            PersistReleaseBoardCache();
        }
        catch (Exception ex)
        {
            AppendLog("Infrastructure refresh note: " + _runtime.Redactor.Redact(ex.Message));
        }
    }

    [RelayCommand]
    private async Task RefreshMachineAsync(InfrastructureMachine machine)
    {
        if (machine is null || IsLocked || !_refreshingMachines.Add(machine.ServerId))
        {
            return;
        }

        try
        {
            StatusMessage = $"Refreshing {machine.ServerId}...";
            var ct = CancellationToken.None;
            await RefreshVaultFromDiskIfPossibleAsync(ct).ConfigureAwait(true);
            var hetznerToken = await ResolveSecretRefAsync(GlobalHetznerTokenSecretId, ct).ConfigureAwait(true);
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(machine.ServerId);
            if (srv is null)
            {
                StatusMessage = "Server not found in workspace.";
                return;
            }

            var updated = await QueryInfrastructureMachineAsync(ws, srv, hetznerToken, ct).ConfigureAwait(true);
            var index = -1;
            for (var i = 0; i < InfrastructureMachines.Count; i++)
            {
                if (string.Equals(InfrastructureMachines[i].ServerId, machine.ServerId, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }

            if (index >= 0)
            {
                InfrastructureMachines[index] = updated;
            }
            else
            {
                InfrastructureMachines.Add(updated);
            }

            PersistReleaseBoardCache();
            StatusMessage = $"Refreshed {machine.ServerId}.";
        }
        catch (Exception ex)
        {
            StatusMessage = "Machine refresh note: " + _runtime.Redactor.Redact(ex.Message);
        }
        finally
        {
            _refreshingMachines.Remove(machine.ServerId);
        }
    }

    private async Task<InfrastructureMachine> QueryInfrastructureMachineAsync(
        Workspace ws,
        ServerDefinition srv,
        string hetznerToken,
        CancellationToken ct)
    {
        var info = new InfrastructureMachine
        {
            ServerId = srv.Id,
            Alias = srv.Alias,
            Host = srv.Host,
            HetznerServerId = srv.HetznerServerId ?? string.Empty
        };

        if (!string.IsNullOrWhiteSpace(srv.HetznerServerId))
        {
            info.ProviderText = $"Hetzner Cloud #{srv.HetznerServerId}";
            if (string.IsNullOrWhiteSpace(hetznerToken))
            {
                info.StatusText = "Token missing";
                info.StatusSeverity = "warn";
                info.CpuText = "-";
                info.MemoryText = "-";
                info.DiskText = "-";
                info.Uptime = "-";
                info.Error = "Hetzner API token is not configured. Set it in Settings → API tokens.";
                return info;
            }

            try
            {
                var hz = await _runtime.HetznerCloudClient.GetServerAsync(srv.HetznerServerId, hetznerToken, ct).ConfigureAwait(true);
                if (string.IsNullOrWhiteSpace(info.Alias))
                {
                    info.Alias = hz.Name;
                }

                if (string.IsNullOrWhiteSpace(info.Host) && !string.IsNullOrWhiteSpace(hz.PublicIpv4))
                {
                    info.Host = hz.PublicIpv4;
                }

                var running = string.Equals(hz.Status, "running", StringComparison.OrdinalIgnoreCase);
                info.StatusText = running ? "Online" : hz.Status;
                info.StatusSeverity = running ? "ok" : "error";
                info.CpuText = hz.Cores > 0 ? $"{hz.Cores} vCPU" : "-";
                info.MemoryText = hz.MemoryGb > 0 ? $"{hz.MemoryGb} GB RAM" : "-";
                info.DiskText = hz.DiskGb > 0 ? $"{hz.DiskGb} GB disk" : "-";
                var typeAndLocation = string.Join(" · ", new[] { hz.ServerTypeName, hz.Location }.Where(v => !string.IsNullOrWhiteSpace(v)));
                info.Uptime = string.IsNullOrWhiteSpace(typeAndLocation) ? "-" : typeAndLocation;
            }
            catch (Exception ex)
            {
                info.StatusText = "Unreachable";
                info.StatusSeverity = "error";
                info.CpuText = "-";
                info.MemoryText = "-";
                info.DiskText = "-";
                info.Uptime = "-";
                info.Error = _runtime.Redactor.Redact(ex.Message);
            }

            return info;
        }

        info.ProviderText = "Hetzner Cloud";
        info.StatusText = "Not configured";
        info.StatusSeverity = "neutral";
        info.CpuText = "-";
        info.MemoryText = "-";
        info.DiskText = "-";
        info.Uptime = "-";
        info.Error = "Set the Hetzner Cloud server ID in the machine settings (tools icon).";
        return info;
    }

    [RelayCommand]
    private async Task OpenMachineSettingsAsync(InfrastructureMachine machine)
    {
        if (machine is null)
        {
            return;
        }

        MachineSettingsServerId = machine.ServerId;
        MachineSettingsTitle = "Machine settings — " + machine.ServerId;
        MachineSettingsAlias = machine.Alias;
        MachineSettingsHost = machine.Host;
        MachineSettingsHetznerId = machine.HetznerServerId;
        var srv = Servers.FirstOrDefault(s => string.Equals(s.Id, machine.ServerId, StringComparison.OrdinalIgnoreCase));
        MachineSettingsPort = (srv?.Port ?? 22).ToString(CultureInfo.InvariantCulture);
        MachineSettingsUsername = string.IsNullOrWhiteSpace(srv?.Username) ? "root" : srv.Username;
        MachineSettingsKeyPath = srv?.KeyPath ?? string.Empty;
        MachineSettingsJumpHostId = srv?.JumpHostId ?? string.Empty;
        MachineSettingsHostKeyFingerprint = srv?.HostKeyFingerprintSha256 ?? string.Empty;
        MachineSettingsPrivilegeSudo = srv?.PrivilegeMode == PrivilegeMode.Sudo;
        MachineSettingsUseSshAgent = srv?.UseSshAgent ?? false;
        try
        {
            MachineSettingsPassphrase = await ResolveSecretRefAsync(srv?.PassphraseSecretRef, CancellationToken.None).ConfigureAwait(true) ?? string.Empty;
        }
        catch (Exception ex)
        {
            AppendLog("Read SSH passphrase note: " + _runtime.Redactor.Redact(ex.Message));
            MachineSettingsPassphrase = string.Empty;
        }

        IsMachineSettingsOpen = true;
    }

    [RelayCommand]
    private async Task TestMachineSshAsync()
    {
        var serverId = MachineSettingsServerId;
        if (string.IsNullOrWhiteSpace(serverId))
        {
            return;
        }

        await RunOperationAsync("Test SSH & pin host key", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindServer(serverId);
            if (target is null)
            {
                return "Server not found in workspace.";
            }

            await _runtime.SshExecutor.InvalidatePoolAsync(target.Id).ConfigureAwait(true);
            var (ok, message, observedFingerprint, algorithm) = await _runtime.SshExecutor.TestConnectionAsync(ws, target, ct).ConfigureAwait(true);
            if (!ok && !string.IsNullOrWhiteSpace(observedFingerprint) && string.IsNullOrWhiteSpace(target.HostKeyFingerprintSha256))
            {
                if (!DialogService.ConfirmHostKeyPin(target.Host, algorithm ?? "ssh", observedFingerprint))
                {
                    return "Host key was not pinned by operator.";
                }

                target.HostKeyFingerprintSha256 = observedFingerprint;
                target.HostKeyAlgorithm = algorithm;
                await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, ct).ConfigureAwait(true);
                MachineSettingsHostKeyFingerprint = observedFingerprint;
                var inMemory = Servers.FirstOrDefault(s => string.Equals(s.Id, target.Id, StringComparison.OrdinalIgnoreCase));
                if (inMemory is not null)
                {
                    inMemory.HostKeyFingerprintSha256 = observedFingerprint;
                    inMemory.HostKeyAlgorithm = algorithm;
                }

                var verify = await _runtime.SshExecutor.TestConnectionAsync(ws, target, ct).ConfigureAwait(true);
                return verify.Ok ? $"Host key pinned and SSH verified: {verify.Message}" : $"Pinned host key but verification failed: {verify.Message}";
            }

            return ok ? $"SSH OK: {message}" : $"SSH failed: {message}";
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private void CloseMachineSettings()
    {
        IsMachineSettingsOpen = false;
    }

    [RelayCommand]
    private async Task SaveMachineSettingsAsync()
    {
        try
        {
            var ct = CancellationToken.None;
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(MachineSettingsServerId);
            if (srv is null)
            {
                StatusMessage = "Server not found in workspace.";
                return;
            }

            srv.Alias = MachineSettingsAlias?.Trim() ?? string.Empty;
            srv.Host = MachineSettingsHost?.Trim() ?? string.Empty;
            srv.HetznerServerId = string.IsNullOrWhiteSpace(MachineSettingsHetznerId) ? null : MachineSettingsHetznerId.Trim();
            srv.Port = int.TryParse(MachineSettingsPort?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port > 0 ? port : 22;
            srv.Username = string.IsNullOrWhiteSpace(MachineSettingsUsername) ? "root" : MachineSettingsUsername.Trim();
            srv.KeyPath = string.IsNullOrWhiteSpace(MachineSettingsKeyPath) ? null : MachineSettingsKeyPath.Trim();
            var passphrase = (MachineSettingsPassphrase ?? string.Empty).Trim();
            if (passphrase.Length > 0)
            {
                if (!IsVaultUnlocked)
                {
                    StatusMessage = "Vault is locked; unlock it to store the SSH passphrase.";
                    return;
                }

                var segment = new string(srv.Id.Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-' ? c : '-').ToArray());
                var secretId = string.IsNullOrWhiteSpace(segment) ? "server/ssh-passphrase" : $"server/{segment}/SSH_PASSPHRASE";
                await _runtime.Vault.SetSecretAsync(
                    secretId,
                    passphrase,
                    new SecretMetadata
                    {
                        Id = secretId,
                        Scope = $"server:{srv.Id}",
                        Description = $"SSH key passphrase for {srv.Id}"
                    },
                    "saved from machine settings",
                    ct).ConfigureAwait(true);
                await _runtime.Vault.PopulateRedactorAsync(_runtime.Redactor, ct).ConfigureAwait(true);
                srv.PassphraseSecretRef = SecretReferences.Format(secretId);
            }
            else if (!string.IsNullOrWhiteSpace(srv.PassphraseSecretRef))
            {
                srv.PassphraseSecretRef = null;
            }

            srv.JumpHostId = string.IsNullOrWhiteSpace(MachineSettingsJumpHostId) ? null : MachineSettingsJumpHostId.Trim();
            srv.HostKeyFingerprintSha256 = string.IsNullOrWhiteSpace(MachineSettingsHostKeyFingerprint) ? null : MachineSettingsHostKeyFingerprint.Trim();
            srv.PrivilegeMode = MachineSettingsPrivilegeSudo ? PrivilegeMode.Sudo : PrivilegeMode.Root;
            srv.UseSshAgent = MachineSettingsUseSshAgent;
            await _runtime.WorkspaceStore.SaveAsync(ws, _runtime.Redactor, ct).ConfigureAwait(true);

            var inMemory = Servers.FirstOrDefault(s => string.Equals(s.Id, srv.Id, StringComparison.OrdinalIgnoreCase));
            if (inMemory is not null)
            {
                inMemory.Alias = srv.Alias;
                inMemory.Host = srv.Host;
                inMemory.HetznerServerId = srv.HetznerServerId;
                inMemory.Port = srv.Port;
                inMemory.Username = srv.Username;
                inMemory.KeyPath = srv.KeyPath;
                inMemory.PassphraseSecretRef = srv.PassphraseSecretRef;
                inMemory.JumpHostId = srv.JumpHostId;
                inMemory.HostKeyFingerprintSha256 = srv.HostKeyFingerprintSha256;
                inMemory.PrivilegeMode = srv.PrivilegeMode;
                inMemory.UseSshAgent = srv.UseSshAgent;
            }

            for (var i = 0; i < InfrastructureMachines.Count; i++)
            {
                if (string.Equals(InfrastructureMachines[i].ServerId, srv.Id, StringComparison.OrdinalIgnoreCase))
                {
                    InfrastructureMachines[i] = new InfrastructureMachine
                    {
                        ServerId = srv.Id,
                        Alias = srv.Alias,
                        Host = srv.Host,
                        HetznerServerId = srv.HetznerServerId ?? string.Empty,
                        ProviderText = string.IsNullOrWhiteSpace(srv.HetznerServerId) ? "SSH" : $"Hetzner Cloud #{srv.HetznerServerId}",
                        StatusText = "Click to refresh",
                        StatusSeverity = "neutral",
                        CpuText = "-",
                        MemoryText = "-",
                        DiskText = "-",
                        Uptime = "-"
                    };
                    break;
                }
            }

            PersistReleaseBoardCache();
            StatusMessage = $"Saved machine settings for {srv.Id}.";
        }
        catch (Exception ex)
        {
            StatusMessage = "Save machine settings failed: " + _runtime.Redactor.Redact(ex.Message);
        }
    }

    [RelayCommand]
    private void SelectDeployCell(ReleaseMatrixCell cell)
    {
        if (cell is null)
        {
            return;
        }

        var env = FindReleaseEnv(cell.EnvId);
        if (env is null)
        {
            return;
        }

        OpenDeploySheet(env, cell.Tag);
    }

    private void OpenDeploySheet(EnvironmentDefinition env, string tag)
    {
        var entry = _availableReleaseTags.FirstOrDefault(e => string.Equals(e.Tag, tag, StringComparison.OrdinalIgnoreCase));
        var digest = entry?.Digest;
        if (string.IsNullOrWhiteSpace(digest))
        {
            digest = env.CurrentRelease?.Digests?.Values.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d));
        }

        var currentTag = ResolveDeployedTag(env) ?? "(none)";
        var isRedeploy = IsSameAsDeployed(env, tag);
        SheetEnvId = env.Id;
        SheetEnvName = env.Name;
        SheetTargetTag = tag;
        SheetCurrentTag = currentTag;
        SheetIsRedeploy = isRedeploy;
        SheetRedeployNote = isRedeploy
            ? $"Version '{tag}' is already deployed on {env.Name}. Deploying again will re-run the deployment and replace containers with the same image; confirmation is required."
            : string.Empty;
        SheetFlowText = isRedeploy
            ? $"{env.Name}: {tag}  →  {tag} (re-deploy)"
            : $"{env.Name}: {currentTag}  →  {tag}";
        SheetDeployButtonText = isRedeploy ? $"Re-deploy to {env.Name}" : $"Deploy to {env.Name}";

        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(digest))
        {
            metaParts.Add(ShortDigest(digest));
        }

        if (entry is not null && entry.TotalRepos > 0)
        {
            metaParts.Add($"{entry.RepoCount}/{entry.TotalRepos} image repos");
        }

        SheetMetaText = metaParts.Count == 0 ? "Digest will be resolved during deploy." : string.Join(" · ", metaParts);

        PreflightChecks.Clear();
        IsSheetPreflightVisible = false;
        SheetPreflightSummary = "Preflight not run yet — Deploy runs it automatically.";

        SheetReleaseNotesText = string.Empty;
        IsSheetReleaseNotesVisible = false;

        CrossEnvDiffItems.Clear();
        IsSheetConfigDiffVisible = false;
        var source = FilteredEnvironments.FirstOrDefault(e =>
            !string.Equals(e.Id, env.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.CurrentRelease?.Tag, tag, StringComparison.OrdinalIgnoreCase));
        SheetPromotionSourceEnvId = source?.Id ?? string.Empty;
        IsSheetConfigDiffAvailable = source is not null;
        SheetConfigDiffLabel = source is not null ? $"Compare config with {source.Name}" : string.Empty;

        IsDeploySheetVisible = true;
    }

    private EnvironmentDefinition FindReleaseEnv(string envId)
    {
        if (string.IsNullOrWhiteSpace(envId))
        {
            return null;
        }

        return FilteredEnvironments.FirstOrDefault(e => string.Equals(e.Id, envId, StringComparison.OrdinalIgnoreCase))
            ?? Environments.FirstOrDefault(e => string.Equals(e.Id, envId, StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand]
    private void CloseDeploySheet()
    {
        IsDeploySheetVisible = false;
    }

    [RelayCommand]
    private async Task RunSheetPreflightAsync()
    {
        var env = FindReleaseEnv(SheetEnvId);
        if (env is null)
        {
            return;
        }

        await RunRefreshAsync("Preflight checks", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var report = await _runtime.DeployExecutor.RunPreflightAsync(ws, target, ct).ConfigureAwait(true);
            PreflightChecks.Clear();
            foreach (var chk in report.Checks)
            {
                PreflightChecks.Add(chk);
            }

            IsSheetPreflightVisible = PreflightChecks.Count > 0;
            SheetPreflightSummary = report.HasHardFailures
                ? $"Preflight: {report.Checks.Count(c => c.Status == PreflightStatus.Fail)} blocking failure(s)."
                : $"Preflight passed: {report.Checks.Count} check(s), warnings={(report.HasWarnings ? "yes" : "no")}.";
            return SheetPreflightSummary;
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task LoadSheetReleaseNotesAsync()
    {
        var env = FindReleaseEnv(SheetEnvId);
        if (env is null)
        {
            return;
        }

        await RunRefreshAsync("Load release notes", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var app = ws.FindApp(env.AppId);
            var repo = (app?.GitHubRepo ?? string.Empty).Trim().Trim('/');
            if (string.IsNullOrWhiteSpace(repo))
            {
                throw new InvalidOperationException("No GitHub repository configured for this app.");
            }

            var current = env.CurrentRelease?.Tag;
            if (string.IsNullOrWhiteSpace(current))
            {
                throw new InvalidOperationException("This environment has no recorded release to compare against.");
            }

            await RefreshVaultFromDiskIfPossibleAsync(ct).ConfigureAwait(true);
            var token = await ResolveGitHubTokenAsync(env, ct).ConfigureAwait(true);
            var diff = await _runtime.ReleaseNotesClient.CompareAsync(repo, current, SheetTargetTag, token, ct).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(diff.Error))
            {
                SheetReleaseNotesText = diff.Error;
                IsSheetReleaseNotesVisible = true;
                return diff.Error;
            }

            var lines = new List<string>
            {
                $"{current} → {SheetTargetTag}: {diff.AheadBy} commit(s) ahead, {diff.BehindBy} behind."
            };
            foreach (var commit in diff.Commits)
            {
                lines.Add($"{commit.ShortSha}  {commit.Author}: {commit.Message}");
            }

            if (diff.Commits.Count == 0)
            {
                lines.Add("No commits between these versions.");
            }

            SheetReleaseNotesText = string.Join(Environment.NewLine, lines);
            IsSheetReleaseNotesVisible = true;
            return $"Loaded {diff.Commits.Count} commit(s) for release notes.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private void LoadSheetConfigDiff()
    {
        var target = FindReleaseEnv(SheetEnvId);
        var source = FindReleaseEnv(SheetPromotionSourceEnvId);
        if (target is null || source is null)
        {
            StatusMessage = "No other environment runs this version.";
            return;
        }

        var report = CrossEnvDiffAnalyzer.Compare(source, target);
        CrossEnvDiffItems.Clear();
        foreach (var item in report.Items)
        {
            CrossEnvDiffItems.Add(item);
        }

        IsSheetConfigDiffVisible = true;
        StatusMessage = $"Config diff {source.Name} -> {target.Name}: {CrossEnvDiffItems.Count(i => i.Status != "Same")} difference(s).";
    }

    [RelayCommand]
    private async Task DryRunSheetDeployAsync()
    {
        await DeploySheetInternalAsync(true).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ExecuteSheetDeployAsync()
    {
        await DeploySheetInternalAsync(false).ConfigureAwait(true);
    }

    private async Task DeploySheetInternalAsync(bool dryRun)
    {
        var env = FindReleaseEnv(SheetEnvId);
        var tag = SheetTargetTag?.Trim();
        if (env is null || string.IsNullOrWhiteSpace(tag))
        {
            IsDeploySheetVisible = false;
            return;
        }

        var mode = dryRun ? ExecutionMode.DryRun : ExecutionMode.Execute;
        var isRedeploy = IsSameAsDeployed(env, tag);
        var details = isRedeploy
            ? $"Re-deploy the same version '{tag}' to {env.Name} on server '{env.ServerId}'.\nMode: {mode}.\nThe same image tag is already deployed; containers will be replaced with the same image.\nContinue with re-deploy?"
            : $"Deploy '{tag}' to {env.Name} on server '{env.ServerId}'.\nMode: {mode}.\nCurrent release: {env.CurrentRelease?.Tag ?? "(none)"}";
        await RunOperationAsync(dryRun ? "Deploy dry-run" : (isRedeploy ? "Re-deploy same version" : "Deploy"), async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var result = await _runtime.DeployExecutor.DeployAsync(ws, target, tag, mode, false, SheetUpdateCompose, CreateLiveSink(), ct).ConfigureAwait(true);
            ApplyEnvironmentUpdate(target);
            return result.Run.Summary ?? (result.Succeeded ? "Deploy succeeded." : "Deploy failed.");
        }, confirm: !dryRun && isRedeploy, confirmDetails: details).ConfigureAwait(true);

        IsDeploySheetVisible = false;
        RebuildReleaseBoard();
    }

    [RelayCommand]
    private async Task RestartEnvAppAsync(ReleaseEnvSummary envCard)
    {
        if (envCard is null)
        {
            return;
        }

        var env = FindReleaseEnv(envCard.EnvId);
        if (env is null)
        {
            return;
        }

        await RunOperationAsync($"Restart app ({env.Name})", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var srv = ws.FindServer(target.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var res = await _runtime.ComposeExecutor.RestartServiceAsync(session, target, null, ct).ConfigureAwait(true);
            return res.Succeeded
                ? $"Restarted app containers for {target.Name}."
                : $"Restart failed: {_runtime.Redactor.Redact(res.StdErr)}";
        }, confirm: true, confirmDetails: $"Restart the app containers for {env.Name} on server '{env.ServerId}'?").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RollbackEnvironmentAsync(ReleaseEnvSummary envCard)
    {
        if (envCard is null || string.IsNullOrWhiteSpace(envCard.PreviousTag))
        {
            return;
        }

        var env = FindReleaseEnv(envCard.EnvId);
        if (env is null)
        {
            return;
        }

        var targetTag = envCard.PreviousTag;
        await RunOperationAsync("Rollback", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var result = await _runtime.DeployExecutor.RollbackAsync(ws, target, targetTag, null, ExecutionMode.Execute, CreateLiveSink(), ct).ConfigureAwait(true);
            ApplyEnvironmentUpdate(target);
            return result.Run.Summary ?? (result.Succeeded ? "Rollback succeeded." : "Rollback failed.");
        }, confirm: true, confirmDetails: $"Rollback {env.Name} from '{env.CurrentRelease?.Tag ?? "(none)"}' to '{targetTag}' on server '{env.ServerId}'?").ConfigureAwait(true);
    }

    [RelayCommand]
    private void OpenEnvironmentHistory(ReleaseEnvSummary envCard)
    {
        if (envCard is null)
        {
            return;
        }

        var env = FindReleaseEnv(envCard.EnvId);
        if (env is not null)
        {
            SelectedEnvironment = env;
        }

        ShowOverlay(_pages["audit"], $"History & audit — {envCard.Name}");
    }

    private static List<string> SortReleaseTags(IEnumerable<string> tags)
    {
        var list = tags.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        list.Sort(CompareReleaseTagsDesc);
        return list;
    }

    private static int CompareReleaseTagsDesc(string a, string b)
    {
        var va = ParseTagVersion(a);
        var vb = ParseTagVersion(b);
        if (va.Parsed && vb.Parsed)
        {
            var major = vb.Major.CompareTo(va.Major);
            if (major != 0)
            {
                return major;
            }

            var minor = vb.Minor.CompareTo(va.Minor);
            if (minor != 0)
            {
                return minor;
            }

            var patch = vb.Patch.CompareTo(va.Patch);
            if (patch != 0)
            {
                return patch;
            }

            if (va.Prerelease != vb.Prerelease)
            {
                return va.Prerelease ? 1 : -1;
            }
        }
        else if (va.Parsed != vb.Parsed)
        {
            return va.Parsed ? -1 : 1;
        }

        return string.CompareOrdinal(b, a);
    }

    private static (bool Parsed, int Major, int Minor, int Patch, bool Prerelease) ParseTagVersion(string tag)
    {
        var text = (tag ?? string.Empty).Trim();
        var prerelease = text.Contains('-');
        if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            text = text[1..];
        }

        var parts = text.Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major))
        {
            return (false, 0, 0, 0, prerelease);
        }

        var minor = 0;
        var patch = 0;
        if (parts.Length > 1)
        {
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minor);
        }

        if (parts.Length > 2)
        {
            int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch);
        }

        return (true, major, minor, patch, prerelease);
    }

    private static string ShortDigest(string digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return string.Empty;
        }

        var value = digest.Trim();
        var prefix = value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? "sha256:" : string.Empty;
        var hex = prefix.Length > 0 ? value[prefix.Length..] : value;
        if (hex.Length <= 12)
        {
            return value;
        }

        return $"{prefix}{hex[..6]}…{hex[^4..]}";
    }
}
