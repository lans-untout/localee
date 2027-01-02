using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Localee.Core.Models;

public enum RunStatus
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Cancelled
}

public enum RunEventKind
{
    RunStarted,
    StepStarted,
    OutputLine,
    StepCompleted,
    Audit,
    RunFinished
}

public enum ErrorCategory
{
    None,
    Validation,
    Network,
    Auth,
    HostKey,
    LockContention,
    Timeout,
    RemoteExitCode,
    Cancelled,
    Unexpected
}

public enum NotificationSeverity
{
    Info,
    Success,
    Warning,
    Error
}

public enum PreflightStatus
{
    Pass,
    Warning,
    Fail
}

public enum CertThresholdState
{
    Healthy,
    Warning,
    Critical,
    Expired,
    Error
}

public enum DriftCategory
{
    ImageDigestMismatch,
    ConfigFileChanged,
    MissingContainer,
    OrphanContainer,
    TimerDrift
}

public sealed class RunRecord
{
    public string RunId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Action { get; set; } = string.Empty;
    public string AppId { get; set; }
    public string EnvironmentId { get; set; }
    public string ServerId { get; set; }
    public bool DryRun { get; set; }
    public string ActorUser { get; set; } = Environment.UserName;
    public string ActorHost { get; set; } = Environment.MachineName;
    public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAtUtc { get; set; }
    public RunStatus Status { get; set; } = RunStatus.Pending;
    public ErrorCategory ErrorCategory { get; set; } = ErrorCategory.None;
    public string Summary { get; set; }
    public string RollbackHint { get; set; }
    public string TargetTag { get; set; }
    public string PreviousTag { get; set; }
}

public sealed class RunEvent
{
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public string RunId { get; set; } = string.Empty;
    public RunEventKind Kind { get; set; }
    public string StepId { get; set; }
    public string StepName { get; set; }
    public bool IsStdErr { get; set; }
    public string Message { get; set; } = string.Empty;
    public int? ExitCode { get; set; }
    public RunStatus? Status { get; set; }
}

public sealed class AuditEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public string Action { get; set; } = string.Empty;
    public string ActorUser { get; set; } = Environment.UserName;
    public string ActorHost { get; set; } = Environment.MachineName;
    public string AppId { get; set; }
    public string EnvironmentId { get; set; }
    public string ServerId { get; set; }
    public string RunId { get; set; }
    public bool Success { get; set; }
    public string Details { get; set; } = string.Empty;
}

public sealed class NotificationItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public NotificationSeverity Severity { get; set; } = NotificationSeverity.Info;
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string EnvironmentId { get; set; }
    public bool IsRead { get; set; }
}

public sealed class PreflightCheckResult
{
    public string CheckId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public PreflightStatus Status { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class PreflightReport
{
    public DateTimeOffset CheckedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<PreflightCheckResult> Checks { get; set; } = [];
    public bool HasHardFailures => Checks.Any(c => c.Status == PreflightStatus.Fail);
    public bool HasWarnings => Checks.Any(c => c.Status == PreflightStatus.Warning);
}

public sealed class DriftItem
{
    public DriftCategory Category { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string Expected { get; set; } = string.Empty;
    public string Actual { get; set; } = string.Empty;
    public string Severity { get; set; } = "Warning"; // Warning | Critical
}

public sealed class DriftReport
{
    public string EnvironmentId { get; set; } = string.Empty;
    public DateTimeOffset CheckedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<DriftItem> Items { get; set; } = [];
    public bool HasDrift => Items.Count > 0;
}

public sealed class ConfigDiffResult
{
    public string FilePath { get; set; } = string.Empty;
    public bool HasChanges { get; set; }
    public string UnifiedDiff { get; set; } = string.Empty;
    public string OldHashSha256 { get; set; } = string.Empty;
    public string NewHashSha256 { get; set; } = string.Empty;
}

public sealed class CrossEnvKeyDiffItem
{
    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty; // MissingInTarget | ExtraInTarget | Different | Same
    public string SourceValueMasked { get; set; }
    public string TargetValueMasked { get; set; }
    public bool IsSecretRef { get; set; }
}

public sealed class CrossEnvDiffReport
{
    public string SourceEnvId { get; set; } = string.Empty;
    public string TargetEnvId { get; set; } = string.Empty;
    public List<CrossEnvKeyDiffItem> Items { get; set; } = [];
    public bool HasMissingInTarget => Items.Any(i => i.Status == "MissingInTarget");
    public bool HasDifferences => Items.Any(i => i.Status != "Same");
}

public sealed class ContainerStatus
{
    public string Service { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Health { get; set; } = string.Empty;
    public string Image { get; set; } = string.Empty;
    public string ImageDigest { get; set; } = string.Empty;
    public int RestartCount { get; set; }
    public bool OomKilled { get; set; }
    public int ExitCode { get; set; }
    public bool IsExit137 => ExitCode == 137 || OomKilled;
}

public sealed class ContainerStats
{
    public string ContainerName { get; set; } = string.Empty;
    public string CpuPercent { get; set; } = "0%";
    public string MemoryUsage { get; set; } = "0B / 0B";
    public string MemoryPercent { get; set; } = "0%";
    public string NetIo { get; set; } = "0B / 0B";
    public string BlockIo { get; set; } = "0B / 0B";
    public int Pids { get; set; }
}

public sealed class ServerMetrics
{
    public string ServerId { get; set; } = string.Empty;
    public DateTimeOffset CollectedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public bool Reachable { get; set; }
    public double CpuLoad1m { get; set; }
    public double CpuPercent { get; set; }
    public long MemoryTotalMb { get; set; }
    public long MemoryUsedMb { get; set; }
    public double MemoryUsedPercent => MemoryTotalMb > 0 ? Math.Round(100.0 * MemoryUsedMb / MemoryTotalMb, 1) : 0;
    public long DiskTotalGb { get; set; }
    public long DiskUsedGb { get; set; }
    public double DiskUsedPercent => DiskTotalGb > 0 ? Math.Round(100.0 * DiskUsedGb / DiskTotalGb, 1) : 0;
    public string Uptime { get; set; } = string.Empty;
    public string Error { get; set; }
}

public sealed class CertStatus
{
    public string Domain { get; set; } = string.Empty;
    public string EnvironmentId { get; set; }
    public DateTimeOffset? NotBeforeUtc { get; set; }
    public DateTimeOffset? NotAfterUtc { get; set; }
    public int DaysLeft { get; set; }
    public string Issuer { get; set; }
    public string Subject { get; set; }
    public List<string> Sans { get; set; } = [];
    public CertThresholdState State { get; set; }
    public string CertbotCertificateName { get; set; }
    public string Error { get; set; }
}

public sealed class DnsCheckResult
{
    public string Domain { get; set; } = string.Empty;
    public string ExpectedIp { get; set; }
    public List<string> ARecords { get; set; } = [];
    public List<string> AaaaRecords { get; set; } = [];
    public List<string> CnameRecords { get; set; } = [];
    public List<string> CaaRecords { get; set; } = [];
    public List<string> MxRecords { get; set; } = [];
    public List<string> TxtRecords { get; set; } = [];
    public bool PointsToExpectedIp { get; set; }
    public bool HasSpf { get; set; }
    public bool HasDkim { get; set; }
    public string Summary { get; set; } = string.Empty;
}

public sealed class HttpProbeResult
{
    public string Url { get; set; } = string.Empty;
    public int StatusCode { get; set; }
    public long LatencyMs { get; set; }
    public bool Success { get; set; }
    public string Error { get; set; }
}

public sealed class BackupRecord
{
    public string Id { get; set; } = string.Empty;
    public string EnvironmentId { get; set; } = string.Empty;
    public string Kind { get; set; } = "postgres"; // postgres | volumes | letsencrypt | full
    public string RemotePath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public bool Verified { get; set; }
    public bool OffsiteSynced { get; set; }
}

public sealed class TimerStatus
{
    public string Name { get; set; } = string.Empty;
    public string UnitName { get; set; } = string.Empty;
    public bool Installed { get; set; }
    public bool Active { get; set; }
    public DateTimeOffset? LastRunUtc { get; set; }
    public DateTimeOffset? NextRunUtc { get; set; }
    public string LastStatus { get; set; } // success | failed | unknown
    public bool IsStale { get; set; }
    public bool HasUnitDrift { get; set; }
    public string Details { get; set; }
}

public sealed class TunnelInfo
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string ServerId { get; set; } = string.Empty;
    public string EnvironmentId { get; set; }
    public string Label { get; set; } = string.Empty;
    public int LocalPort { get; set; }
    public string RemoteHost { get; set; } = "127.0.0.1";
    public int RemotePort { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string LocalEndpoint => $"127.0.0.1:{LocalPort}";
}

public sealed class BaselineCheckItem
{
    public string Category { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public PreflightStatus Status { get; set; }
    public string Details { get; set; } = string.Empty;
}

public sealed class ServerContainerInfo
{
    public string Name { get; set; } = string.Empty;
    public string Image { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Health { get; set; } = string.Empty;
    public string ComposeProject { get; set; } = string.Empty;
    public string ComposeService { get; set; } = string.Empty;
    public string NetworksCsv { get; set; } = string.Empty;
    public int RestartCount { get; set; }
    public int ExitCode { get; set; }
    public bool OomKilled { get; set; }
    public string StartedAt { get; set; } = string.Empty;
    public string Ports { get; set; } = string.Empty;
    public string Mounts { get; set; } = string.Empty;
}

public sealed class ServerDetail
{
    public string ServerId { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string Os { get; set; } = string.Empty;
    public string Kernel { get; set; } = string.Empty;
    public string Uptime { get; set; } = string.Empty;
    public double Load1m { get; set; }
    public int Cores { get; set; }
    public long MemoryTotalMb { get; set; }
    public long MemoryUsedMb { get; set; }
    public long DiskRootTotalGb { get; set; }
    public long DiskRootUsedGb { get; set; }
    public long DiskVolumeTotalGb { get; set; }
    public long DiskVolumeUsedGb { get; set; }
    public string DockerVersion { get; set; } = string.Empty;
    public List<string> Networks { get; set; } = [];
    public List<ServerContainerInfo> Containers { get; set; } = [];
}

public sealed class HetznerServerInfo
{
    public string ServerId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string PublicIpv4 { get; set; } = string.Empty;
    public string ServerTypeName { get; set; } = string.Empty;
    public int Cores { get; set; }
    public int MemoryGb { get; set; }
    public int DiskGb { get; set; }
    public string Location { get; set; } = string.Empty;
}

public sealed class ServerBaselineReport
{
    public string ServerId { get; set; } = string.Empty;
    public DateTimeOffset CheckedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<BaselineCheckItem> Checks { get; set; } = [];
    public bool RebootRequired { get; set; }
    public int PendingSecurityUpdates { get; set; }
}

public sealed class GhcrTagInfo
{
    public string Repository { get; set; } = string.Empty;
    public string Tag { get; set; } = string.Empty;
    public string Digest { get; set; } = string.Empty;
    public DateTimeOffset? CreatedAtUtc { get; set; }
}

public sealed class CommitSummary
{
    public string Sha { get; set; } = string.Empty;
    public string ShortSha => Sha.Length > 7 ? Sha[..7] : Sha;
    public string Message { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public DateTimeOffset DateUtc { get; set; }
}

public sealed class ReleaseNotesDiff
{
    public string Repository { get; set; } = string.Empty;
    public string BaseRef { get; set; } = string.Empty;
    public string HeadRef { get; set; } = string.Empty;
    public int AheadBy { get; set; }
    public int BehindBy { get; set; }
    public List<CommitSummary> Commits { get; set; } = [];
    public string Error { get; set; }
}

public sealed class GitHubRepositoryInfo
{
    public string Name { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string HtmlUrl { get; set; } = string.Empty;
    public bool Archived { get; set; }
    public bool Fork { get; set; }
}

public sealed class GitHubWorkflowInfo
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string HtmlUrl { get; set; } = string.Empty;
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Path : Name;
}

public sealed class GitHubWorkflowRunInfo
{
    public long Id { get; set; }
    public string WorkflowName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Event { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Conclusion { get; set; } = string.Empty;
    public DateTimeOffset? CreatedAtUtc { get; set; }
    public DateTimeOffset? UpdatedAtUtc { get; set; }
    public string HtmlUrl { get; set; } = string.Empty;
    public string StateText => string.IsNullOrWhiteSpace(Conclusion) ? Status : $"{Status} ({Conclusion})";
    public string UpdatedText => UpdatedAtUtc.HasValue ? UpdatedAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) : string.Empty;
}

public sealed class DatabaseLockInfo
{
    public int Pid { get; set; }
    public string User { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string WaitEvent { get; set; } = string.Empty;
    public string Duration { get; set; } = string.Empty;
    public string QueryPreview { get; set; } = string.Empty;
}

public sealed class DatabaseHealthSummary
{
    public bool Reachable { get; set; }
    public string ServerVersion { get; set; } = string.Empty;
    public int ActiveConnections { get; set; }
    public string DatabaseSize { get; set; } = string.Empty;
    public string MigrationSummary { get; set; }
    public List<DatabaseLockInfo> Locks { get; set; } = [];
    public List<DatabaseLockInfo> SlowQueries { get; set; } = [];
    public string Error { get; set; }
}

public sealed class QueryResult
{
    public List<string> Columns { get; set; } = [];
    public List<List<string>> Rows { get; set; } = [];
    public long DurationMs { get; set; }
    public string Error { get; set; }
}

public sealed class RemoteLockInfo
{
    public string EnvironmentId { get; set; } = string.Empty;
    public string LockPath { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public string User { get; set; } = string.Empty;
    public int Pid { get; set; }
    public string RunId { get; set; } = string.Empty;
    public DateTimeOffset AcquiredAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public bool IsStale => DateTimeOffset.UtcNow > ExpiresAtUtc;
}

public sealed class DiagnosticsBundleResult
{
    public string OutputZipPath { get; set; } = string.Empty;
    public int FileCount { get; set; }
    public long SizeBytes { get; set; }
    public int RedactedMatchCount { get; set; }
}

public sealed class SecretUsageReference
{
    public string SecretId { get; set; } = string.Empty;
    public string LocationType { get; set; } = string.Empty; // Server | Environment | EnvVar | SelfBackup
    public string TargetId { get; set; } = string.Empty;
    public string Field { get; set; } = string.Empty;
}

public sealed class ExpiringSecretAlert
{
    public string SecretId { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public int DaysLeft { get; set; }
    public bool IsExpired => DaysLeft <= 0;
}

public sealed class ConfigSnapshotMeta
{
    public string SnapshotId { get; set; } = string.Empty;
    public string EnvironmentId { get; set; } = string.Empty;
    public string RemotePath { get; set; } = string.Empty;
    public string LocalPath { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
}
