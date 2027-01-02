using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Localee.Core.Models;

public enum PrivilegeMode
{
    Root,
    Sudo
}

public sealed class Workspace
{
    public int SchemaVersion { get; set; } = 1;
    public List<ServerDefinition> Servers { get; set; } = [];
    public List<AppDefinition> Apps { get; set; } = [];
    public List<EnvironmentDefinition> Environments { get; set; } = [];
    public List<SecretMetadata> SecretMeta { get; set; } = [];
    public List<AppTemplateDefinition> CustomTemplates { get; set; } = [];

    public ServerDefinition FindServer(string serverId) =>
        Servers.FirstOrDefault(s => string.Equals(s.Id, serverId, StringComparison.OrdinalIgnoreCase));

    public AppDefinition FindApp(string appId) =>
        Apps.FirstOrDefault(a => string.Equals(a.Id, appId, StringComparison.OrdinalIgnoreCase));

    public EnvironmentDefinition FindEnvironment(string envId) =>
        Environments.FirstOrDefault(e => string.Equals(e.Id, envId, StringComparison.OrdinalIgnoreCase));
}

public sealed class ServerDefinition
{
    public string Id { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 22;
    public string Username { get; set; } = "root";
    public PrivilegeMode PrivilegeMode { get; set; } = PrivilegeMode.Root;
    public string KeyPath { get; set; }
    public string PassphraseSecretRef { get; set; }
    public bool UseSshAgent { get; set; }
    public string HostKeyAlgorithm { get; set; }
    public string HostKeyFingerprintSha256 { get; set; }
    public string JumpHostId { get; set; }
    public string HetznerServerId { get; set; } // optional Hetzner Cloud server ID for API metrics without SSH
    public List<string> Tags { get; set; } = [];
    public string Notes { get; set; }
}

public sealed class AppDefinition
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string SettingsSchema { get; set; } = "compose-app/v1";
    public string GitHubRepo { get; set; } // e.g. "lans-untout/kissidougou" (for read-only release notes)
    public string LocalRepoPath { get; set; } // optional local checkout (fallback source for .env files)
    public string GhcrTokenSecretRef { get; set; } // optional app-wide GHCR token secret reference
    public string GitHubTokenSecretRef { get; set; } // optional app-wide GitHub token secret reference
    public List<string> DependsOnAppIds { get; set; } = [];
    public List<string> DeploySteps { get; set; } = ["preflight", "backup", "pull", "up", "wait-healthy", "smoke", "prune"];
    public List<CustomStepDefinition> CustomSteps { get; set; } = [];
    public List<string> Templates { get; set; } = ["nginx-site", "systemd-backup-timer"];
    public List<RunbookChecklist> Runbooks { get; set; } = [];
    public Dictionary<string, SettingFieldSchema> SchemaFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class SettingFieldSchema
{
    public string Key { get; set; } = string.Empty;
    public string Type { get; set; } = "string"; // string | int | bool | url | path | secret | domain
    public bool Required { get; set; }
    public string DefaultValue { get; set; }
    public string Description { get; set; }
}

public sealed class CustomStepDefinition
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Phase { get; set; } = "post-up"; // pre-deploy | pre-up | post-up | post-smoke
    public string Command { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 120;
    public bool Mutating { get; set; } = true;
}

public sealed class RunbookChecklist
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string EnvironmentFilter { get; set; }
    public List<string> Items { get; set; } = [];
    public string MarkdownNotes { get; set; }
}

public sealed class EnvironmentDefinition
{
    public string Id { get; set; } = string.Empty; // e.g. "kissidougou@prod"
    public string AppId { get; set; } = string.Empty;
    public string ServerId { get; set; } = string.Empty;
    public string Name { get; set; } = "prod";
    public string DeployPath { get; set; } = string.Empty;
    public string ComposeProject { get; set; } = string.Empty;
    public string ComposeFile { get; set; } = "docker-compose.yml";
    public string EnvFile { get; set; } = ".env";
    public string MigratorService { get; set; }
    public string NginxSitePath { get; set; }
    public string NginxUpstream { get; set; }
    public bool NginxEnableMicroCache { get; set; }
    public bool NginxEnableGeoIpHeader { get; set; }
    public string GhcrTokenSecretRef { get; set; }
    public string GitHubTokenSecretRef { get; set; }
    public Dictionary<string, string> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Domains { get; set; } = [];
    public List<ServiceDefinition> Services { get; set; } = [];
    public List<string> HealthUrls { get; set; } = [];
    public List<SmokeCheckDefinition> SmokeChecks { get; set; } = [];
    public EnvironmentSettings Settings { get; set; } = new();
    public BackupPolicy BackupPolicy { get; set; } = new();
    public TimerPolicy TimerPolicy { get; set; } = new();
    public MaintenanceState Maintenance { get; set; } = new();
    public ReleaseRecord CurrentRelease { get; set; }
    public List<ReleaseRecord> ReleaseHistory { get; set; } = [];
    public List<string> AllowlistedMaintenanceCommands { get; set; } = [];
    public List<string> RestartOrder { get; set; } = [];
}

public sealed class ServiceDefinition
{
    public string Name { get; set; } = string.Empty;
    public string ContainerName { get; set; } = string.Empty;
    public string HealthCheckUrl { get; set; }
}

public sealed class SmokeCheckDefinition
{
    public string Url { get; set; } = string.Empty;
    public int ExpectedStatus { get; set; } = 200;
    public string ExpectedBodyContains { get; set; }
    public int TimeoutSeconds { get; set; } = 15;
}

public sealed class EnvironmentSettings
{
    public List<string> ComposeArgs { get; set; } = [];
    public Dictionary<string, string> EnvVars { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> TemplateVariables { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string DockerNetwork { get; set; } = "untout-net";
    public bool CheckDnsInPreflight { get; set; } = true;
    public bool CheckMxSpfDkim { get; set; }
    public int MinFreeDiskMb { get; set; } = 1024;
    public int MinFreeMemoryMb { get; set; } = 256;
    public string NginxAccessLogPath { get; set; } = "/var/log/nginx/access.log";
    public string NginxErrorLogPath { get; set; } = "/var/log/nginx/error.log";
}

public sealed class BackupPolicy
{
    public bool PreDeployBackupEnabled { get; set; } = true;
    public string BackupRootPath { get; set; } = "/mnt/untout/backups";
    public string PostgresContainer { get; set; } = "untout-postgres";
    public string PostgresAdminUser { get; set; } = "postgres";
    public List<string> Databases { get; set; } = [];
    public List<string> DockerVolumes { get; set; } = [];
    public List<string> BindPaths { get; set; } = [];
    public bool IncludeLetsEncrypt { get; set; } = true;
    public bool QuiesceContainersForVolumeBackup { get; set; }
    public int KeepDays { get; set; } = 14;
    public string OffsiteRcloneRemote { get; set; } // e.g. "hetzner:untout-backups"
    public string OffsiteS3Bucket { get; set; }
}

public sealed class TimerPolicy
{
    public bool BackupTimerEnabled { get; set; } = true;
    public string BackupSchedule { get; set; } = "*-*-* 03:15:00";
    public bool CertTimerEnabled { get; set; } = true;
    public string CertSchedule { get; set; } = "*-*-* 04:30:00";
    public int MaxExpectedBackupAgeHours { get; set; } = 36;
}

public sealed class MaintenanceState
{
    public bool Enabled { get; set; }
    public List<string> AllowIps { get; set; } = [];
    public string RealIpHeader { get; set; } = "$http_x_forwarded_for";
    public DateTimeOffset? EnabledAtUtc { get; set; }
    public string PreviousNginxSnapshotId { get; set; }
}

public sealed class ReleaseRecord
{
    public string Tag { get; set; } = string.Empty;
    public Dictionary<string, string> Digests { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset DeployedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string RunId { get; set; }
    public string OperatorHost { get; set; }
    public string ConfigSnapshotId { get; set; }
    public Dictionary<string, string> ConfigHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string Notes { get; set; }
}

public sealed class SecretMetadata
{
    public string Id { get; set; } = string.Empty; // e.g. "kissidougou/prod/DB_PASSWORD"
    public string Scope { get; set; } = "global";  // global | app:<id> | env:<id>
    public string Description { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ExpiresAtUtc { get; set; }
    public List<SecretVersionMeta> Versions { get; set; } = [];
}

public sealed class SecretVersionMeta
{
    public int Version { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string Note { get; set; }
}

public sealed class AppTemplateDefinition
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = "compose-stack"; // compose-stack | static-site | infra
    public string Description { get; set; } = string.Empty;
    public string ComposeTemplate { get; set; }
    public string EnvTemplate { get; set; }
    public string NginxTemplate { get; set; }
    public List<string> DefaultDeploySteps { get; set; } = ["preflight", "backup", "pull", "up", "wait-healthy", "smoke", "prune"];
    public Dictionary<string, string> DefaultVariables { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 1;
    public string Language { get; set; } = "en"; // en | fr
    public string Theme { get; set; } = "Dark";  // Dark | Light
    public int IdleLockMinutes { get; set; } = 30;
    public bool EnableWindowsToasts { get; set; } = true;
    public int CertWarnDays { get; set; } = 21;
    public int CertCriticalDays { get; set; } = 7;
    public int DiskWarnPercent { get; set; } = 85;
    public int HealthCheckIntervalMinutes { get; set; } = 15;
    public int CertCheckIntervalHours { get; set; } = 24;
    public int DriftCheckIntervalHours { get; set; } = 6;
    public SelfBackupSettings SelfBackup { get; set; } = new();
    public Dictionary<string, DateTimeOffset> SchedulerLastRunsUtc { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class SelfBackupSettings
{
    public bool Enabled { get; set; }
    public string DestinationDirectory { get; set; } // e.g. OneDrive/Nextcloud synced folder
    public string RcloneRemote { get; set; }
    public string PassphraseSecretRef { get; set; }
    public int KeepSnapshots { get; set; } = 10;
    public DateTimeOffset? LastBackupAtUtc { get; set; }
}
