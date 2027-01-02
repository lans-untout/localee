using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;

namespace Localee.Core.Abstractions;

public interface ISshSession : IAsyncDisposable
{
    ServerDefinition Server { get; }
    Task<CommandResult> RunAsync(RemoteCommand command, IProgress<OutputLine> output = null, CancellationToken ct = default);
    Task<byte[]> ReadFileAsync(string remotePath, CancellationToken ct = default);
    Task<bool> FileExistsAsync(string remotePath, CancellationToken ct = default);
    Task WriteFileAtomicAsync(string remotePath, ReadOnlyMemory<byte> content, int unixModeOctal = 0x1A4 /* 0644 */, bool createRemoteBackup = true, CancellationToken ct = default);
    Task<IAsyncDisposable> OpenLocalForwardAsync(int localPort, string remoteHost, int remotePort, CancellationToken ct = default);
}

public interface ISshExecutor : IAsyncDisposable
{
    Task<ISshSession> GetSessionAsync(Workspace workspace, ServerDefinition server, CancellationToken ct = default);
    Task<(bool Ok, string Message, string ObservedFingerprint, string Algorithm)> TestConnectionAsync(Workspace workspace, ServerDefinition server, CancellationToken ct = default);
    Task InvalidatePoolAsync(string serverId);
}

public interface IRemoteLockManager
{
    Task<IAsyncDisposable> AcquireAsync(ISshSession session, EnvironmentDefinition env, string runId, TimeSpan ttl, CancellationToken ct = default);
    Task<RemoteLockInfo> InspectAsync(ISshSession session, EnvironmentDefinition env, CancellationToken ct = default);
    Task ForceUnlockAsync(ISshSession session, EnvironmentDefinition env, string reason, CancellationToken ct = default);
}

public enum VaultMode
{
    DpapiOnly,
    DpapiAndMasterPassword
}

public interface ISecretVault
{
    bool IsUnlocked { get; }
    VaultMode Mode { get; }
    Task InitializeAsync(VaultMode mode, string masterPassword = null, CancellationToken ct = default);
    Task<bool> UnlockAsync(string masterPassword = null, CancellationToken ct = default);
    void Lock();
    Task SetSecretAsync(string secretId, string plaintext, SecretMetadata metadata = null, string versionNote = null, CancellationToken ct = default);
    Task<string> GetSecretAsync(string secretId, bool recordRevealAudit = false, CancellationToken ct = default);
    Task<bool> DeleteSecretAsync(string secretId, CancellationToken ct = default);
    Task<bool> ExistsAsync(string secretId, CancellationToken ct = default);
    Task<IReadOnlyList<SecretMetadata>> ListMetadataAsync(CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, string>> ExportAllPlaintextAsync(CancellationToken ct = default);
    Task ChangeMasterPasswordAsync(string currentPassword, string newPassword, CancellationToken ct = default);
    Task PopulateRedactorAsync(IRedactor redactor, CancellationToken ct = default);
}

public interface IWorkspaceStore
{
    Task<Workspace> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(Workspace workspace, IRedactor leakGuardRedactor = null, CancellationToken ct = default);
}

public interface IAppSettingsStore
{
    Task<AppSettings> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(AppSettings settings, CancellationToken ct = default);
}

public interface IRunStore
{
    Task SaveRunHeaderAsync(RunRecord run, CancellationToken ct = default);
    Task AppendEventAsync(RunEvent runEvent, CancellationToken ct = default);
    Task AppendAuditAsync(AuditEntry entry, CancellationToken ct = default);
    Task<IReadOnlyList<RunRecord>> ListRunsAsync(int limit = 100, string environmentId = null, CancellationToken ct = default);
    Task<IReadOnlyList<RunEvent>> ReadRunEventsAsync(string runId, CancellationToken ct = default);
    Task<IReadOnlyList<AuditEntry>> ListAuditAsync(int limit = 200, CancellationToken ct = default);
    Task ExportRunReportAsync(string runId, string outputFilePath, CancellationToken ct = default);
    Task ExportAuditLogAsync(string outputFilePath, CancellationToken ct = default);
}

public interface IConfigSnapshotStore
{
    Task<ConfigSnapshotMeta> SaveSnapshotAsync(string environmentId, string remotePath, string content, CancellationToken ct = default);
    Task<IReadOnlyList<ConfigSnapshotMeta>> ListSnapshotsAsync(string environmentId, CancellationToken ct = default);
    Task<string> ReadSnapshotContentAsync(string snapshotId, CancellationToken ct = default);
}

public interface IPortabilityService
{
    Task ExportEncryptedBundleAsync(string outputFilePath, string passphrase, CancellationToken ct = default);
    Task ImportEncryptedBundleAsync(string bundleFilePath, string passphrase, bool overwriteExisting, CancellationToken ct = default);
}

public interface ISelfBackupService
{
    Task<string> RunSelfBackupAsync(string passphrase, CancellationToken ct = default);
}

public interface ITunnelManager : IAsyncDisposable
{
    IReadOnlyList<TunnelInfo> ActiveTunnels { get; }
    Task<TunnelInfo> OpenTunnelAsync(Workspace workspace, ServerDefinition server, string label, string remoteHost, int remotePort, int localPort = 0, string environmentId = null, CancellationToken ct = default);
    Task CloseTunnelAsync(string tunnelId, CancellationToken ct = default);
    Task CloseAllAsync(CancellationToken ct = default);
}

public interface ITerminalLauncher
{
    void OpenSshTerminal(Workspace workspace, ServerDefinition server);
    void OpenDockerExecTerminal(Workspace workspace, ServerDefinition server, string containerName, string shell = "/bin/sh");
}

public interface IDnsProbe
{
    Task<DnsCheckResult> CheckAsync(string domain, string expectedIp = null, bool checkMailRecords = false, CancellationToken ct = default);
}

public interface ITlsProbe
{
    Task<CertStatus> ProbeAsync(string domain, int port = 443, int warnDays = 21, int criticalDays = 7, CancellationToken ct = default);
}

public interface IHttpProbe
{
    Task<HttpProbeResult> ProbeAsync(string url, int expectedStatus = 200, string expectedBodyContains = null, TimeSpan? timeout = null, CancellationToken ct = default);
}

public interface IRegistryClient
{
    Task<IReadOnlyList<GhcrTagInfo>> ListTagsAsync(string imageRepository, string ghcrToken, CancellationToken ct = default);
    Task<string> ResolveDigestAsync(string imageRepository, string tag, string ghcrToken, CancellationToken ct = default);
}

public interface IReleaseNotesClient
{
    Task<ReleaseNotesDiff> CompareAsync(string gitHubRepo, string baseRef, string headRef, string gitHubToken, CancellationToken ct = default);
    Task<string> GetFileAtRefAsync(string gitHubRepo, string path, string gitRef, string gitHubToken, CancellationToken ct = default);
}

public interface IGitHubActionsClient
{
    Task<IReadOnlyList<GitHubWorkflowInfo>> ListWorkflowsAsync(string gitHubRepo, string gitHubToken, CancellationToken ct = default);
    Task<IReadOnlyList<GitHubWorkflowRunInfo>> ListRunsAsync(string gitHubRepo, string gitHubToken, int limit = 20, CancellationToken ct = default);
    Task TriggerWorkflowAsync(string gitHubRepo, string workflowIdOrPath, string gitRef, string gitHubToken, CancellationToken ct = default);
}

public interface IDockerComposeExecutor
{
    Task<IReadOnlyList<ContainerStatus>> GetStatusAsync(ISshSession session, EnvironmentDefinition env, CancellationToken ct = default);
    Task<IReadOnlyList<ContainerStats>> GetStatsAsync(ISshSession session, EnvironmentDefinition env, CancellationToken ct = default);
    Task<CommandResult> RestartServiceAsync(ISshSession session, EnvironmentDefinition env, string serviceName = null, CancellationToken ct = default);
    Task<CommandResult> StartStackAsync(ISshSession session, EnvironmentDefinition env, CancellationToken ct = default);
    Task<CommandResult> StopStackAsync(ISshSession session, EnvironmentDefinition env, CancellationToken ct = default);
    Task StreamLogsAsync(ISshSession session, EnvironmentDefinition env, string serviceName, int tailLines, bool follow, IProgress<OutputLine> output, CancellationToken ct = default);
    Task StreamNginxLogsAsync(ISshSession session, EnvironmentDefinition env, bool errorLog, int tailLines, bool follow, IProgress<OutputLine> output, CancellationToken ct = default);
    Task<CommandResult> PruneImagesAsync(ISshSession session, CancellationToken ct = default);
    Task<CommandResult> RunAllowlistedCommandAsync(ISshSession session, EnvironmentDefinition env, string command, CancellationToken ct = default);
}

public interface IDeployExecutor
{
    Task<PreflightReport> RunPreflightAsync(Workspace workspace, EnvironmentDefinition env, CancellationToken ct = default);
    Task<PipelineResult> DeployAsync(Workspace workspace, EnvironmentDefinition env, string targetTag, ExecutionMode mode, bool skipBackup = false, bool updateComposeFile = false, IRunEventSink liveSink = null, CancellationToken ct = default);
    Task<PipelineResult> RollbackAsync(Workspace workspace, EnvironmentDefinition env, string targetTag = null, string configSnapshotId = null, ExecutionMode mode = ExecutionMode.Execute, IRunEventSink liveSink = null, CancellationToken ct = default);
    Task<(CrossEnvDiffReport ConfigDiff, ReleaseNotesDiff ReleaseNotes, PipelineResult Result)> PromoteAsync(Workspace workspace, EnvironmentDefinition sourceEnv, EnvironmentDefinition targetEnv, ExecutionMode mode, IRunEventSink liveSink = null, CancellationToken ct = default);
}

public interface IConfigManager
{
    Task<string> ReadRemoteFileAsync(ISshSession session, string remotePath, CancellationToken ct = default);
    Task<ConfigDiffResult> PreviewUpdateAsync(ISshSession session, string remotePath, string newContent, CancellationToken ct = default);
    Task<ConfigSnapshotMeta> ApplyRemoteFileAsync(ISshSession session, EnvironmentDefinition env, string remotePath, string newContent, int unixModeOctal, bool dryRun, CancellationToken ct = default);
    Task<ConfigSnapshotMeta> RollbackRemoteFileAsync(ISshSession session, EnvironmentDefinition env, string snapshotId, bool dryRun, CancellationToken ct = default);
}

public interface IDriftDetector
{
    Task<DriftReport> CheckDriftAsync(Workspace workspace, EnvironmentDefinition env, CancellationToken ct = default);
}

public interface ICertificateManager
{
    Task<IReadOnlyList<CertStatus>> ScanAllAsync(Workspace workspace, int warnDays = 21, int criticalDays = 7, CancellationToken ct = default);
    Task<PipelineResult> RenewAsync(Workspace workspace, EnvironmentDefinition env, ExecutionMode mode, IRunEventSink liveSink = null, CancellationToken ct = default);
}

public interface INginxManager
{
    Task<ConfigDiffResult> PreviewSiteAsync(ISshSession session, EnvironmentDefinition env, string renderedConfig, CancellationToken ct = default);
    Task<CommandResult> TestConfigAsync(ISshSession session, CancellationToken ct = default);
    Task<PipelineResult> ApplySiteAndReloadAsync(Workspace workspace, EnvironmentDefinition env, string renderedConfig, ExecutionMode mode, IRunEventSink liveSink = null, CancellationToken ct = default);
    Task<PipelineResult> SetMaintenanceModeAsync(Workspace workspace, EnvironmentDefinition env, bool enable, IReadOnlyList<string> allowIps, ExecutionMode mode, IRunEventSink liveSink = null, CancellationToken ct = default);
}

public interface IDatabaseManager
{
    Task<DatabaseHealthSummary> InspectAsync(ISshSession session, EnvironmentDefinition env, CancellationToken ct = default);
    Task<QueryResult> ExecuteReadOnlyQueryAsync(ISshSession session, EnvironmentDefinition env, string database, string sql, int timeoutSeconds = 15, CancellationToken ct = default);
    Task<CommandResult> EnsureRoleAndDatabaseAsync(ISshSession session, EnvironmentDefinition env, string dbName, string roleName, string password, CancellationToken ct = default);
}

public interface IBackupManager
{
    Task<IReadOnlyList<BackupRecord>> ListBackupsAsync(ISshSession session, EnvironmentDefinition env, CancellationToken ct = default);
    Task<PipelineResult> RunBackupAsync(Workspace workspace, EnvironmentDefinition env, string kind, ExecutionMode mode, IRunEventSink liveSink = null, bool acquireRemoteLock = true, CancellationToken ct = default);
    Task<PipelineResult> RestoreToScratchDrillAsync(Workspace workspace, EnvironmentDefinition env, string remoteDumpPath, ExecutionMode mode, IRunEventSink liveSink = null, CancellationToken ct = default);
}

public interface ITimerManager
{
    Task<IReadOnlyList<TimerStatus>> AuditTimersAsync(ISshSession session, EnvironmentDefinition env, CancellationToken ct = default);
    Task<PipelineResult> InstallOrUpdateTimersAsync(Workspace workspace, EnvironmentDefinition env, ExecutionMode mode, IRunEventSink liveSink = null, CancellationToken ct = default);
}

public interface IServerAuditExecutor
{
    Task<ServerMetrics> CollectMetricsAsync(ISshSession session, ServerDefinition server, CancellationToken ct = default);
    Task<ServerBaselineReport> RunBaselineAuditAsync(ISshSession session, ServerDefinition server, CancellationToken ct = default);
}

public interface IDiagnosticsCollector
{
    Task<DiagnosticsBundleResult> ExportBundleAsync(Workspace workspace, EnvironmentDefinition env, string outputZipPath, CancellationToken ct = default);
}

public interface IBootstrapExecutor
{
    Task<PipelineResult> BootstrapEnvironmentAsync(Workspace workspace, EnvironmentDefinition env, ExecutionMode mode, bool resumePrevious = false, IRunEventSink liveSink = null, CancellationToken ct = default);
}

public interface IFleetExecutor
{
    Task<IReadOnlyList<PipelineResult>> DeployOrderedAsync(Workspace workspace, string environmentName, string targetTag, ExecutionMode mode, IRunEventSink liveSink = null, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, CommandResult>> PruneAllServersAsync(Workspace workspace, CancellationToken ct = default);
    Task<PipelineResult> SafeServerRebootAsync(Workspace workspace, ServerDefinition server, ExecutionMode mode, IRunEventSink liveSink = null, CancellationToken ct = default);
}

public interface ISecretLifecycleService
{
    Task<PipelineResult> RotateSecretAsync(Workspace workspace, EnvironmentDefinition env, string secretId, string envVarKey, string postgresRoleToUpdate, ExecutionMode mode, IRunEventSink liveSink = null, CancellationToken ct = default);
}

public interface INotificationService
{
    IReadOnlyList<NotificationItem> History { get; }
    event EventHandler<NotificationItem> NotificationAdded;
    void Notify(NotificationSeverity severity, string title, string message, string environmentId = null, bool showToast = true);
    void MarkAllRead();
}
