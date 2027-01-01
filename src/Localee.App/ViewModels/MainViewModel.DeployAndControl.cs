using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Localee.App.Services;
using Localee.Core.Abstractions;
using Localee.Core.Diff;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Core.Shell;
using Localee.Core.Templates;
using Localee.Executors.Ops;

namespace Localee.App.ViewModels;

public sealed partial class MainViewModel
{
    [ObservableProperty]
    private string _deployTag = "latest";

    [ObservableProperty]
    private string _rollbackTagInput = string.Empty;

    [ObservableProperty]
    private EnvironmentDefinition _promoteSourceEnvironment;

    [ObservableProperty]
    private GhcrTagInfo _selectedGhcrTag;

    [ObservableProperty]
    private string _buildRef = "main";

    [ObservableProperty]
    private GitHubWorkflowInfo _selectedWorkflow;

    [ObservableProperty]
    private string _gitHubRepoText = "No GitHub repository configured for this app.";

    [ObservableProperty]
    private string _gitHubActionsStatus = "Load actions to see workflows and recent runs.";

    public ObservableCollection<GitHubWorkflowInfo> Workflows { get; } = [];
    public ObservableCollection<GitHubWorkflowRunInfo> WorkflowRuns { get; } = [];

    [ObservableProperty]
    private ContainerStatus _selectedContainer;

    [ObservableProperty]
    private TunnelInfo _selectedTunnel;

    [ObservableProperty]
    private string _tunnelRemoteHost = "127.0.0.1";

    [ObservableProperty]
    private string _tunnelRemotePort = "5432";

    [ObservableProperty]
    private string _tunnelLocalPort = "0";

    [ObservableProperty]
    private string _tunnelLabel = "Postgres";

    [ObservableProperty]
    private bool _followLogs;

    [ObservableProperty]
    private string _logTailLines = "150";

    [ObservableProperty]
    private string _logServiceName = string.Empty;

    [ObservableProperty]
    private string _newConfigFilePath = string.Empty;

    [ObservableProperty]
    private string _configFileContent = string.Empty;

    [ObservableProperty]
    private string _configDiffText = string.Empty;

    [ObservableProperty]
    private string _nginxSiteConfigText = string.Empty;

    [ObservableProperty]
    private bool _maintenanceEnabled;

    [ObservableProperty]
    private string _maintenanceAllowIpsText = string.Empty;

    [ObservableProperty]
    private string _diagnosticsOutputPath = string.Empty;

    [ObservableProperty]
    private string _maintenanceCommandInput = string.Empty;

    partial void OnSelectedEnvironmentChanged(EnvironmentDefinition value)
    {
        if (value is null)
        {
            DeployTag = "latest";
            RollbackTagInput = string.Empty;
            NewConfigFilePath = string.Empty;
            MaintenanceEnabled = false;
            MaintenanceAllowIpsText = string.Empty;
            EnvHealthProbes.Clear();
            EnvHealthSummary = "No health checks run yet.";
            LoadEnvironmentIntoParameterForms(null);
            RefreshRunbooks();
            RebuildReleaseBoard();
            ResetGitHubActionsForApp(SelectedApp);
            return;
        }

        DeployTag = value.CurrentRelease?.Tag ?? "latest";
        RollbackTagInput = value.ReleaseHistory.FirstOrDefault()?.Tag ?? string.Empty;
        ResetGitHubActionsForApp(Apps.FirstOrDefault(a => string.Equals(a.Id, value.AppId, StringComparison.OrdinalIgnoreCase)));
        NewConfigFilePath = PosixShell.CombineUnixPath(value.DeployPath, value.EnvFile);
        MaintenanceEnabled = value.Maintenance.Enabled;
        MaintenanceAllowIpsText = string.Join(", ", value.Maintenance.AllowIps);
        NginxSiteConfigText = string.Empty;
        ConfigDiffText = string.Empty;
        EnvHealthProbes.Clear();
        EnvHealthSummary = "No health checks run yet.";
        LoadEnvironmentIntoParameterForms(value);
        if (PromoteSourceEnvironment is null
            || string.Equals(PromoteSourceEnvironment.Id, value.Id, StringComparison.OrdinalIgnoreCase)
            || !FilteredEnvironments.Contains(PromoteSourceEnvironment))
        {
            PromoteSourceEnvironment = FilteredEnvironments.FirstOrDefault(e => !string.Equals(e.Id, value.Id, StringComparison.OrdinalIgnoreCase));
        }

        RefreshRunbooks();
        RebuildReleaseBoard();
        if (_uiReady)
        {
            _ = AutoPullEnvFromServerAsync(value);
        }
    }

    [RelayCommand]
    private async Task RefreshPreflightAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("Preflight checks", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var report = await _runtime.DeployExecutor.RunPreflightAsync(ws, env, ct).ConfigureAwait(true);
            PreflightChecks.Clear();
            foreach (var chk in report.Checks)
            {
                PreflightChecks.Add(chk);
                AppendLog($"[{chk.Status}] {chk.Name}: {chk.Message}");
            }

            return report.HasHardFailures
                ? $"Preflight found {report.Checks.Count(c => c.Status == PreflightStatus.Fail)} blocking failure(s)."
                : $"Preflight passed ({report.Checks.Count} checks, warnings={(report.HasWarnings ? "yes" : "no")}).";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RefreshGhcrTagsAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("List GHCR tags", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var token = await ResolveSecretRefAsync(env.GhcrTokenSecretRef, ct).ConfigureAwait(true);
            var repo = env.Images.Values.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(repo))
            {
                return "No image repository configured in environment.Images.";
            }

            var tags = await _runtime.RegistryClient.ListTagsAsync(repo, token, ct).ConfigureAwait(true);
            GhcrTags.Clear();
            foreach (var t in tags)
            {
                var digest = await _runtime.RegistryClient.ResolveDigestAsync(repo, t.Tag, token, ct).ConfigureAwait(true);
                t.Digest = digest ?? string.Empty;
                GhcrTags.Add(t);
            }

            return $"Found {GhcrTags.Count} tag(s) for {repo}.";
        }).ConfigureAwait(true);
    }

    private void ResetGitHubActionsForApp(AppDefinition app)
    {
        Workflows.Clear();
        WorkflowRuns.Clear();
        SelectedWorkflow = null;
        var repo = app?.GitHubRepo;
        GitHubRepoText = string.IsNullOrWhiteSpace(repo)
            ? "No GitHub repository configured for this app."
            : repo.Trim().Trim('/');
        GitHubActionsStatus = string.IsNullOrWhiteSpace(repo)
            ? "Set GitHubRepo on the app to load GitHub Actions."
            : "Load actions to see workflows and recent runs. Configure tokens from Settings on this page.";
    }

    [RelayCommand]
    private async Task RefreshGitHubActionsAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("Load GitHub Actions", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var app = ws.FindApp(env.AppId);
            var repo = (app?.GitHubRepo ?? string.Empty).Trim().Trim('/');
            if (string.IsNullOrWhiteSpace(repo))
            {
                throw new InvalidOperationException("No GitHub repository configured for this app.");
            }

            await RefreshVaultFromDiskIfPossibleAsync(ct).ConfigureAwait(true);
            var token = await ResolveGitHubTokenAsync(env, ct).ConfigureAwait(true);
            var workflows = await _runtime.GitHubActionsClient.ListWorkflowsAsync(repo, token, ct).ConfigureAwait(true);
            Workflows.Clear();
            foreach (var workflow in workflows)
            {
                Workflows.Add(workflow);
            }

            SelectedWorkflow = PickDefaultWorkflow(Workflows);
            var runs = await _runtime.GitHubActionsClient.ListRunsAsync(repo, token, 20, ct).ConfigureAwait(true);
            WorkflowRuns.Clear();
            foreach (var run in runs)
            {
                WorkflowRuns.Add(run);
            }

            GitHubRepoText = repo;
            GitHubActionsStatus = $"{repo}: {Workflows.Count} workflow(s), {WorkflowRuns.Count} recent run(s).";
            return GitHubActionsStatus;
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task TriggerBuildAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("Build (GitHub Actions)", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var app = ws.FindApp(env.AppId);
            var repo = (app?.GitHubRepo ?? string.Empty).Trim().Trim('/');
            if (string.IsNullOrWhiteSpace(repo))
            {
                throw new InvalidOperationException("No GitHub repository configured for this app.");
            }

            await RefreshVaultFromDiskIfPossibleAsync(ct).ConfigureAwait(true);
            var token = await ResolveGitHubTokenAsync(env, ct).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException("No GitHub token found. Open Settings on the Releases page and save a GitHub token (Actions write), or store global/GITHUB_TOKEN from the CLI.");
            }

            if (Workflows.Count == 0)
            {
                var loadedWorkflows = await _runtime.GitHubActionsClient.ListWorkflowsAsync(repo, token, ct).ConfigureAwait(true);
                Workflows.Clear();
                foreach (var workflow in loadedWorkflows)
                {
                    Workflows.Add(workflow);
                }

                SelectedWorkflow = PickDefaultWorkflow(Workflows);
            }

            var selected = SelectedWorkflow ?? PickDefaultWorkflow(Workflows);
            if (selected is null)
            {
                throw new InvalidOperationException("No GitHub Actions workflow found for this repository.");
            }

            SelectedWorkflow = selected;
            var gitRef = string.IsNullOrWhiteSpace(BuildRef) ? "main" : BuildRef.Trim();
            var workflowRef = selected.Id > 0
                ? selected.Id.ToString(CultureInfo.InvariantCulture)
                : selected.Path;
            await _runtime.GitHubActionsClient.TriggerWorkflowAsync(repo, workflowRef, gitRef, token, ct).ConfigureAwait(true);

            try
            {
                var runs = await _runtime.GitHubActionsClient.ListRunsAsync(repo, token, 20, ct).ConfigureAwait(true);
                WorkflowRuns.Clear();
                foreach (var run in runs)
                {
                    WorkflowRuns.Add(run);
                }
            }
            catch (Exception ex)
            {
                AppendLog("GitHub Actions refresh after build failed: " + _runtime.Redactor.Redact(ex.Message));
            }

            GitHubRepoText = repo;
            GitHubActionsStatus = $"Triggered '{selected.DisplayName}' on {gitRef} ({repo}).";
            return GitHubActionsStatus;
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            StatusMessage = "No valid link to open.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusMessage = "Could not open browser: " + _runtime.Redactor.Redact(ex.Message);
        }
    }

    [RelayCommand]
    private void OpenGitHubActionsPage()
    {
        var repo = (GitHubRepoText ?? string.Empty).Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(repo) || !repo.Contains('/', StringComparison.Ordinal))
        {
            StatusMessage = "No GitHub repository configured for this app.";
            return;
        }

        OpenUrl($"https://github.com/{repo}/actions");
    }

    private static GitHubWorkflowInfo PickDefaultWorkflow(IEnumerable<GitHubWorkflowInfo> workflows)
    {
        var list = workflows?.ToList() ?? [];
        return list.FirstOrDefault(w =>
                   w.DisplayName.Contains("build", StringComparison.OrdinalIgnoreCase) ||
                   w.Path.Contains("build", StringComparison.OrdinalIgnoreCase))
               ?? list.FirstOrDefault(w =>
                   w.DisplayName.Contains("deploy", StringComparison.OrdinalIgnoreCase) ||
                   w.Path.Contains("deploy", StringComparison.OrdinalIgnoreCase))
               ?? list.FirstOrDefault();
    }

    [RelayCommand]
    private async Task DeployDryRunAsync()
    {
        await DeployInternalAsync(true).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DeployExecuteAsync()
    {
        await DeployInternalAsync(false).ConfigureAwait(true);
    }

    private async Task DeployInternalAsync(bool dryRun)
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        var tag = DeployTag?.Trim();
        if (string.IsNullOrWhiteSpace(tag))
        {
            StatusMessage = "Enter a target image tag.";
            return;
        }

        var mode = dryRun ? ExecutionMode.DryRun : ExecutionMode.Execute;
        var details = $"Deploy '{tag}' to {env.Name} on server '{env.ServerId}'.\nMode: {mode}.\nCurrent release: {env.CurrentRelease?.Tag ?? "(none)"}";
        await RunOperationAsync(dryRun ? "Deploy dry-run" : "Deploy", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var result = await _runtime.DeployExecutor.DeployAsync(ws, target, tag, mode, false, CreateLiveSink(), ct).ConfigureAwait(true);
            ApplyEnvironmentUpdate(target);
            return result.Run.Summary ?? (result.Succeeded ? "Deploy succeeded." : "Deploy failed.");
        }, confirm: !dryRun, confirmDetails: details).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RollbackDryRunAsync()
    {
        await RollbackInternalAsync(true).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RollbackExecuteAsync()
    {
        await RollbackInternalAsync(false).ConfigureAwait(true);
    }

    private async Task RollbackInternalAsync(bool dryRun)
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        var targetTag = RollbackTagInput?.Trim();
        var mode = dryRun ? ExecutionMode.DryRun : ExecutionMode.Execute;
        var details = $"Rollback {env.Name} to tag '{(string.IsNullOrWhiteSpace(targetTag) ? "(latest recorded previous)" : targetTag)}'.\nMode: {mode}.\nCurrent release: {env.CurrentRelease?.Tag ?? "(none)"}";
        await RunOperationAsync(dryRun ? "Rollback dry-run" : "Rollback", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var result = await _runtime.DeployExecutor.RollbackAsync(ws, target, string.IsNullOrWhiteSpace(targetTag) ? null : targetTag, null, mode, CreateLiveSink(), ct).ConfigureAwait(true);
            ApplyEnvironmentUpdate(target);
            return result.Run.Summary ?? (result.Succeeded ? "Rollback succeeded." : "Rollback failed.");
        }, confirm: !dryRun, confirmDetails: details).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task CompareEnvironmentsAsync()
    {
        var target = SelectedEnvironment;
        var source = PromoteSourceEnvironment;
        if (target is null || source is null)
        {
            StatusMessage = "Select both a source and target environment for comparison.";
            return;
        }

        CrossEnvDiffItems.Clear();
        var report = CrossEnvDiffAnalyzer.Compare(source, target);
        foreach (var item in report.Items)
        {
            CrossEnvDiffItems.Add(item);
        }

        StatusMessage = $"Cross-env diff {source.Name} -> {target.Name}: {CrossEnvDiffItems.Count(i => i.Status != "Same")} difference(s), missing in target={report.HasMissingInTarget}.";
        await Task.CompletedTask.ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task PromoteDryRunAsync()
    {
        await PromoteInternalAsync(true).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task PromoteExecuteAsync()
    {
        await PromoteInternalAsync(false).ConfigureAwait(true);
    }

    private async Task PromoteInternalAsync(bool dryRun)
    {
        var target = SelectedEnvironment;
        var source = PromoteSourceEnvironment;
        if (target is null || source is null)
        {
            StatusMessage = "Select both a source and target environment for promotion.";
            return;
        }

        var mode = dryRun ? ExecutionMode.DryRun : ExecutionMode.Execute;
        var details = $"Promote {source.Name} release '{source.CurrentRelease?.Tag ?? "(none)"}' to {target.Name}.\nMode: {mode}.";
        await RunOperationAsync(dryRun ? "Promotion dry-run" : "Promote release", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var src = ws.FindEnvironment(source.Id) ?? source;
            var tgt = ws.FindEnvironment(target.Id) ?? target;
            var (diff, notes, result) = await _runtime.DeployExecutor.PromoteAsync(ws, src, tgt, mode, CreateLiveSink(), ct).ConfigureAwait(true);

            CrossEnvDiffItems.Clear();
            foreach (var item in diff.Items)
            {
                CrossEnvDiffItems.Add(item);
            }

            ReleaseCommits.Clear();
            if (notes is not null && notes.Commits is not null)
            {
                foreach (var c in notes.Commits)
                {
                    ReleaseCommits.Add(c);
                }
            }

            ApplyEnvironmentUpdate(tgt);
            var diffSummary = diff.HasMissingInTarget ? $"WARNING: {diff.Items.Count(i => i.Status == "MissingInTarget")} key(s) missing in target." : $"Config diff: {diff.Items.Count(i => i.Status != "Same")} difference(s).";
            return $"{result.Run.Summary} {diffSummary}";
        }, confirm: !dryRun, confirmDetails: details).ConfigureAwait(true);
    }

    private void ApplyEnvironmentUpdate(EnvironmentDefinition updated)
    {
        for (var i = 0; i < Environments.Count; i++)
        {
            if (string.Equals(Environments[i].Id, updated.Id, StringComparison.OrdinalIgnoreCase))
            {
                Environments[i] = updated;
                break;
            }
        }

        for (var i = 0; i < FilteredEnvironments.Count; i++)
        {
            if (string.Equals(FilteredEnvironments[i].Id, updated.Id, StringComparison.OrdinalIgnoreCase))
            {
                FilteredEnvironments[i] = updated;
                break;
            }
        }

        SelectedEnvironment = updated;
        RebuildDashboardRows();
        RebuildReleaseBoard();
    }

    [RelayCommand]
    private async Task RefreshContainersAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("Container status", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var statuses = await _runtime.ComposeExecutor.GetStatusAsync(session, env, ct).ConfigureAwait(true);
            Containers.Clear();
            foreach (var s in statuses)
            {
                Containers.Add(s);
            }

            return statuses.Count == 0
                ? "No containers found for this compose project."
                : $"Loaded {statuses.Count} container(s); unhealthy/OOM={statuses.Count(c => c.IsExit137 || string.Equals(c.Health, "unhealthy", StringComparison.OrdinalIgnoreCase))}.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RefreshStatsAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("Container stats", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var stats = await _runtime.ComposeExecutor.GetStatsAsync(session, env, ct).ConfigureAwait(true);
            ContainerStatsList.Clear();
            foreach (var st in stats)
            {
                ContainerStatsList.Add(st);
            }

            return $"Collected stats for {stats.Count} container(s).";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RestartSelectedServiceAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        var service = SelectedContainer?.Service;
        await RunOperationAsync("Restart service", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var res = await _runtime.ComposeExecutor.RestartServiceAsync(session, env, string.IsNullOrWhiteSpace(service) ? null : service, ct).ConfigureAwait(true);
            return res.Succeeded ? $"Restarted {(string.IsNullOrWhiteSpace(service) ? "stack" : service)}." : $"Restart failed: {res.StdErr}";
        }, confirm: true, confirmDetails: $"Restart {(string.IsNullOrWhiteSpace(service) ? "all services" : "service '" + service + "'")} in {env.Name}.").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task StartStackAsync()
    {
        await StackActionAsync(start: true).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task StopStackAsync()
    {
        await StackActionAsync(start: false).ConfigureAwait(true);
    }

    private async Task StackActionAsync(bool start)
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync(start ? "Start stack" : "Stop stack", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var res = start
                ? await _runtime.ComposeExecutor.StartStackAsync(session, env, ct).ConfigureAwait(true)
                : await _runtime.ComposeExecutor.StopStackAsync(session, env, ct).ConfigureAwait(true);
            return res.Succeeded ? $"{(start ? "Started" : "Stopped")} stack {env.ComposeProject}." : $"{res.StdErr}";
        }, confirm: !start, confirmDetails: start ? null : $"Stop all containers in {env.Name}.").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task PruneImagesAsync()
    {
        await RunOperationAsync("Prune unused Docker images", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var results = await _runtime.FleetExecutor.PruneAllServersAsync(ws, ct).ConfigureAwait(true);
            return $"Pruned across {results.Count} server(s).";
        }, confirm: true, confirmDetails: "Run 'docker image prune -f' on all servers? This deletes dangling images.").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task StreamLogsAsync()
    {
        await StartLogStreamAsync(false, false).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task StreamNginxErrorLogsAsync()
    {
        await StartLogStreamAsync(true, true).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task StreamNginxAccessLogsAsync()
    {
        await StartLogStreamAsync(false, true).ConfigureAwait(true);
    }

    private async Task StartLogStreamAsync(bool errorLog, bool nginx)
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        if (_logCts is not null)
        {
            _logCts.Cancel();
        }

        _logCts?.Dispose();
        _logCts = new CancellationTokenSource();
        var ct = _logCts.Token;

        var tail = int.TryParse(LogTailLines, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTail) ? Math.Max(1, parsedTail) : 150;
        var sourceLabel = nginx ? (errorLog ? "nginx-error-log" : "nginx-access-log") : "compose-logs";
        StatusMessage = $"Streaming {sourceLabel} for {env.Name}...";
        AppendLog($">>> STREAM {sourceLabel} ({env.Name}, tail={tail}, follow={FollowLogs})");

        try
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var progress = new Progress<OutputLine>(line => AppendLog(line.Text));

            if (nginx)
            {
                await _runtime.ComposeExecutor.StreamNginxLogsAsync(session, env, errorLog, tail, FollowLogs, progress, ct).ConfigureAwait(true);
            }
            else
            {
                var service = string.IsNullOrWhiteSpace(LogServiceName) ? null : LogServiceName.Trim();
                await _runtime.ComposeExecutor.StreamLogsAsync(session, env, service, tail, FollowLogs, progress, ct).ConfigureAwait(true);
            }

            StatusMessage = $"Log stream ended ({sourceLabel}).";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = $"Log stream stopped ({sourceLabel}).";
            AppendLog("<<< STREAM STOPPED");
        }
        catch (Exception ex)
        {
            var safe = _runtime.Redactor.Redact(ex.Message);
            StatusMessage = $"Log stream error: {safe}";
            AppendLog("<<< STREAM ERROR " + safe);
        }
    }

    [RelayCommand]
    private void StopLogStream()
    {
        try
        {
            _logCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already stopped
        }
    }

    [RelayCommand]
    private void OpenSshTerminal()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        try
        {
            var ws = _runtime.WorkspaceStore.LoadAsync().GetAwaiter().GetResult();
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            _runtime.TerminalLauncher.OpenSshTerminal(ws, srv);
            StatusMessage = $"Opened Windows Terminal SSH to {srv.Alias}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Terminal launch failed: {_runtime.Redactor.Redact(ex.Message)}";
        }
    }

    [RelayCommand]
    private void OpenDockerExecTerminal()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        try
        {
            var ws = _runtime.WorkspaceStore.LoadAsync().GetAwaiter().GetResult();
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var container = SelectedContainer?.Name ?? SelectedContainer?.Service;
            if (string.IsNullOrWhiteSpace(container))
            {
                StatusMessage = "Select a container first.";
                return;
            }

            _runtime.TerminalLauncher.OpenDockerExecTerminal(ws, srv, container);
            StatusMessage = $"Opened Windows Terminal into container {container}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Terminal launch failed: {_runtime.Redactor.Redact(ex.Message)}";
        }
    }

    [RelayCommand]
    private async Task RunAllowlistedMaintenanceCommandAsync()
    {
        var env = SelectedEnvironment;
        if (env is null || string.IsNullOrWhiteSpace(MaintenanceCommandInput))
        {
            StatusMessage = "Select an environment and enter an allowlisted maintenance command.";
            return;
        }

        var command = MaintenanceCommandInput.Trim();
        await RunOperationAsync("Allowlisted maintenance command", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var res = await _runtime.ComposeExecutor.RunAllowlistedCommandAsync(session, env, command, ct).ConfigureAwait(true);
            if (!res.Succeeded)
            {
                return $"Command exited {res.ExitCode}: {res.StdErr}";
            }

            if (!string.IsNullOrWhiteSpace(res.StdOut))
            {
                AppendLog(res.StdOut.Trim());
            }

            return "Allowlisted maintenance command completed.";
        }, confirm: true, confirmDetails: $"Run allowlisted command on {env.Name}:\n{command}").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task OpenTunnelAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        if (!int.TryParse(TunnelRemotePort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var remotePort) || remotePort <= 0)
        {
            StatusMessage = "Invalid remote port.";
            return;
        }

        var localPort = int.TryParse(TunnelLocalPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lp) ? lp : 0;
        var host = string.IsNullOrWhiteSpace(TunnelRemoteHost) ? "127.0.0.1" : TunnelRemoteHost.Trim();
        var label = string.IsNullOrWhiteSpace(TunnelLabel) ? $"{host}:{remotePort}" : TunnelLabel.Trim();

        await RunOperationAsync("Open SSH tunnel", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var info = await _runtime.TunnelManager.OpenTunnelAsync(ws, srv, label, host, remotePort, localPort, env.Name, ct).ConfigureAwait(true);
            ActiveTunnels.Insert(0, info);
            return $"Tunnel active: {info.LocalEndpoint} -> {info.RemoteHost}:{info.RemotePort} ({info.Label})";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task CloseSelectedTunnelAsync()
    {
        var sel = SelectedTunnel;
        if (sel is null)
        {
            StatusMessage = "Select a tunnel first.";
            return;
        }

        await RunOperationAsync("Close SSH tunnel", async ct =>
        {
            await _runtime.TunnelManager.CloseTunnelAsync(sel.Id, ct).ConfigureAwait(true);
            ActiveTunnels.Remove(sel);
            return $"Closed tunnel {sel.Label} ({sel.LocalEndpoint}).";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task CloseAllTunnelsAsync()
    {
        await RunOperationAsync("Close all SSH tunnels", async ct =>
        {
            await _runtime.TunnelManager.CloseAllAsync(ct).ConfigureAwait(true);
            ActiveTunnels.Clear();
            return "Closed all local tunnels.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ReadRemoteConfigAsync()
    {
        var env = SelectedEnvironment;
        if (env is null || string.IsNullOrWhiteSpace(NewConfigFilePath))
        {
            StatusMessage = "Select an environment and specify a remote config path.";
            return;
        }

        await RunOperationAsync("Read remote config", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            ConfigFileContent = await _runtime.ConfigManager.ReadRemoteFileAsync(session, NewConfigFilePath, ct).ConfigureAwait(true);
            return $"Read {ConfigFileContent.Length} chars from {NewConfigFilePath}.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task PreviewConfigDiffAsync()
    {
        var env = SelectedEnvironment;
        if (env is null || string.IsNullOrWhiteSpace(NewConfigFilePath))
        {
            StatusMessage = "Select an environment and specify a remote config path.";
            return;
        }

        await RunOperationAsync("Preview config diff", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var diff = await _runtime.ConfigManager.PreviewUpdateAsync(session, NewConfigFilePath, ConfigFileContent, ct).ConfigureAwait(true);
            ConfigDiffText = diff.HasChanges ? diff.UnifiedDiff : "(no changes)";
            return diff.HasChanges ? $"Diff preview ready ({diff.OldHashSha256[..15]} -> {diff.NewHashSha256[..15]})." : "No changes detected.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ApplyRemoteConfigAsync()
    {
        var env = SelectedEnvironment;
        if (env is null || string.IsNullOrWhiteSpace(NewConfigFilePath))
        {
            StatusMessage = "Select an environment and specify a remote config path.";
            return;
        }

        var isEnvFile = NewConfigFilePath.Contains(".env", StringComparison.OrdinalIgnoreCase);
        await RunOperationAsync("Apply remote config", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var snapshot = await _runtime.ConfigManager.ApplyRemoteFileAsync(
                session,
                env,
                NewConfigFilePath,
                ConfigFileContent,
                isEnvFile ? 0x180 : 0x1A4,
                dryRun: false,
                ct).ConfigureAwait(true);
            return $"Applied {NewConfigFilePath} atomically (snapshot {snapshot.SnapshotId}).";
        }, confirm: true, confirmDetails: $"Write remote file '{NewConfigFilePath}' on server '{env.ServerId}' for {env.Name}?\nA timestamped backup snapshot will be created first.").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task TestNginxAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("nginx -t", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId) ?? throw new InvalidOperationException("Server not found.");
            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var res = await _runtime.NginxManager.TestConfigAsync(session, ct).ConfigureAwait(true);
            return res.Succeeded ? "nginx -t passed: " + res.StdErr.Trim() : $"nginx -t failed: {res.StdErr}";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private void RenderNginxTemplate()
    {
        var env = SelectedEnvironment;
        if (env is null || env.Domains.Count == 0)
        {
            StatusMessage = "Select an environment with at least one domain.";
            return;
        }

        var token = PosixShell.SanitizeUnitToken(env.Id);
        var upstream = string.IsNullOrWhiteSpace(env.NginxUpstream) ? "http://127.0.0.1:8080" : env.NginxUpstream;
        NginxSiteConfigText = BuiltInTemplates.RenderNginxSiteTemplate(
            string.Join(' ', env.Domains),
            upstream,
            token,
            env.NginxEnableMicroCache,
            env.NginxEnableGeoIpHeader);
        StatusMessage = $"Rendered Nginx site template for {string.Join(", ", env.Domains)}.";
    }

    [RelayCommand]
    private async Task ApplyNginxSiteAsync()
    {
        var env = SelectedEnvironment;
        if (env is null || string.IsNullOrWhiteSpace(NginxSiteConfigText))
        {
            StatusMessage = "Select an environment and render/edit an Nginx site config first.";
            return;
        }

        await RunOperationAsync("Apply Nginx site", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var res = await _runtime.NginxManager.ApplySiteAndReloadAsync(ws, target, NginxSiteConfigText, ExecutionMode.Execute, CreateLiveSink(), ct).ConfigureAwait(true);
            return res.Run.Summary ?? (res.Succeeded ? "Nginx site applied." : "Nginx apply failed.");
        }, confirm: true, confirmDetails: $"Write Nginx site config on '{env.ServerId}', run nginx -t, and reload nginx for {env.Name}?\nAutomatic rollback runs if nginx -t fails.").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ApplyMaintenanceModeAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        var enable = MaintenanceEnabled;
        var allowIps = (MaintenanceAllowIpsText ?? string.Empty)
            .Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        await RunOperationAsync(enable ? "Enable maintenance mode" : "Disable maintenance mode", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var res = await _runtime.NginxManager.SetMaintenanceModeAsync(ws, target, enable, allowIps.Count > 0 ? allowIps : null, ExecutionMode.Execute, CreateLiveSink(), ct).ConfigureAwait(true);
            ApplyEnvironmentUpdate(target);
            return res.Run.Summary ?? (res.Succeeded ? "Maintenance state updated." : "Maintenance update failed.");
        }, confirm: true, confirmDetails: enable
            ? $"Enable 503 maintenance mode for {env.Name}?\nAllowlisted IPs: {(allowIps.Count == 0 ? "(none)" : string.Join(", ", allowIps))}"
            : $"Disable maintenance mode and restore normal traffic for {env.Name}?").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ScanCertificatesAsync()
    {
        await RunOperationAsync("Scan TLS certificates", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var certs = await _runtime.CertificateManager.ScanAllAsync(ws, AppSettings.CertWarnDays, AppSettings.CertCriticalDays, ct).ConfigureAwait(true);
            Certificates.Clear();
            foreach (var cert in certs)
            {
                Certificates.Add(cert);
            }

            var critical = certs.Count(c => c.State is CertThresholdState.Critical or CertThresholdState.Expired or CertThresholdState.Error);
            CertSummaryText = $"Scanned {certs.Count} domain(s); critical/expired/error={critical}.";
            RefreshEnvScopedCollections();
            RebuildDashboardRows();
            if (critical > 0)
            {
                _runtime.Notifications.Notify(NotificationSeverity.Warning, "TLS Certificates Need Attention", CertSummaryText);
            }

            return CertSummaryText;
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RenewCertsDryRunAsync()
    {
        await RenewCertsInternalAsync(true).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RenewCertsExecuteAsync()
    {
        await RenewCertsInternalAsync(false).ConfigureAwait(true);
    }

    private async Task RenewCertsInternalAsync(bool dryRun)
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        var mode = dryRun ? ExecutionMode.DryRun : ExecutionMode.Execute;
        await RunOperationAsync(dryRun ? "Certbot dry-run" : "Certbot renewal", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var res = await _runtime.CertificateManager.RenewAsync(ws, target, mode, CreateLiveSink(), ct).ConfigureAwait(true);
            return res.Run.Summary ?? (res.Succeeded ? "Certificate renewal succeeded." : "Certificate renewal failed.");
        }, confirm: !dryRun, confirmDetails: $"Run real 'certbot renew' on '{env.ServerId}' and reload nginx for {env.Name}?").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task CheckDnsAsync()
    {
        var env = SelectedEnvironment;
        if (env is null || env.Domains.Count == 0)
        {
            StatusMessage = "Select an environment with configured domains.";
            return;
        }

        await RunOperationAsync("DNS & mail checks", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(env.ServerId);
            DnsResults.Clear();
            foreach (var domain in env.Domains)
            {
                var res = await _runtime.DnsProbe.CheckAsync(domain, srv?.Host, env.Settings.CheckMxSpfDkim, ct).ConfigureAwait(true);
                DnsResults.Add(res);
                AppendLog($"[DNS] {res.Summary}");
            }

            return $"Checked DNS for {DnsResults.Count} domain(s); mismatches={DnsResults.Count(d => !d.PointsToExpectedIp)}.";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task CheckDriftAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        await RunOperationAsync("Drift detection", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var report = await _runtime.DriftDetector.CheckDriftAsync(ws, target, ct).ConfigureAwait(true);
            _lastDriftByEnv[target.Id] = report;
            DriftItems.Clear();
            foreach (var item in report.Items)
            {
                DriftItems.Add(item);
            }

            DriftSummaryText = report.HasDrift ? $"{target.Name}: {report.Items.Count} drift item(s)." : $"{target.Name}: clean (no drift).";
            RebuildDashboardRows();
            if (report.HasDrift)
            {
                _runtime.Notifications.Notify(NotificationSeverity.Warning, "Configuration Drift Detected", DriftSummaryText, target.Id);
            }

            return DriftSummaryText;
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task CheckAllDriftAsync()
    {
        await RunOperationAsync("Fleet drift scan", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var drifted = 0;
            DriftItems.Clear();
            foreach (var env in ws.Environments)
            {
                var report = await _runtime.DriftDetector.CheckDriftAsync(ws, env, ct).ConfigureAwait(true);
                _lastDriftByEnv[env.Id] = report;
                foreach (var item in report.Items)
                {
                    DriftItems.Add(item);
                }

                if (report.HasDrift)
                {
                    drifted++;
                }
            }

            DriftSummaryText = $"Fleet drift scan: {drifted}/{ws.Environments.Count} environment(s) drifted.";
            RebuildDashboardRows();
            return DriftSummaryText;
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ExportDiagnosticsAsync()
    {
        var env = SelectedEnvironment;
        if (env is null)
        {
            StatusMessage = "Select an environment first.";
            return;
        }

        var path = !string.IsNullOrWhiteSpace(DiagnosticsOutputPath)
            ? DiagnosticsOutputPath.Trim()
            : DialogService.PickSaveFile("Zip archive (*.zip)|*.zip", $"localee-diagnostics-{PosixShell.SanitizeUnitToken(env.Id)}.zip");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        DiagnosticsOutputPath = path;
        await RunOperationAsync("Export redacted diagnostics", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var target = ws.FindEnvironment(env.Id) ?? env;
            var res = await _runtime.DiagnosticsCollector.ExportBundleAsync(ws, target, path, ct).ConfigureAwait(true);
            return $"Diagnostics bundle written: {res.OutputZipPath} ({res.FileCount} files, {res.RedactedMatchCount} redactions, {res.SizeBytes} bytes).";
        }).ConfigureAwait(true);
    }

    private async Task RefreshVaultFromDiskIfPossibleAsync(CancellationToken ct)
    {
        if (!IsVaultUnlocked)
        {
            return;
        }

        try
        {
            if (await _runtime.Vault.UnlockAsync(null, ct).ConfigureAwait(true))
            {
                await _runtime.Vault.PopulateRedactorAsync(_runtime.Redactor, ct).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            AppendLog("Vault refresh note: " + _runtime.Redactor.Redact(ex.Message));
        }
    }

    private async Task<string> ResolveGitHubTokenAsync(EnvironmentDefinition env, CancellationToken ct)
    {
        if (!IsVaultUnlocked)
        {
            return null;
        }

        var token = await ResolveSecretRefAsync(GlobalGitHubTokenSecretId, ct).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(token))
        {
            return token;
        }

        var app = Apps.FirstOrDefault(a => string.Equals(a.Id, env.AppId, StringComparison.OrdinalIgnoreCase));
        if (app is not null)
        {
            var appToken = await ResolveSecretRefAsync(app.GitHubTokenSecretRef, ct).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(appToken))
            {
                return appToken;
            }

            appToken = await ResolveSecretRefAsync(app.GhcrTokenSecretRef, ct).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(appToken))
            {
                return appToken;
            }
        }

        token = await ResolveSecretRefAsync(env.GitHubTokenSecretRef, ct).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(token))
        {
            return token;
        }

        token = await ResolveSecretRefAsync(env.GhcrTokenSecretRef, ct).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(token))
        {
            return token;
        }

        token = await ResolveSecretRefAsync("global/GHCR_PAT", ct).ConfigureAwait(true);
        return string.IsNullOrWhiteSpace(token) ? null : token;
    }

    private async Task<string> ResolveSecretRefAsync(string secretRef, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(secretRef) || !IsVaultUnlocked)
        {
            return null;
        }

        var id = SecretReferences.TryExtractSingleId(secretRef, out var extracted) ? extracted : secretRef;
        return await _runtime.Vault.GetSecretAsync(id, false, ct).ConfigureAwait(true);
    }
}
