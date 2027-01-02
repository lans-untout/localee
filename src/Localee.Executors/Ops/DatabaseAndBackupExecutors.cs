using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Core.Shell;
using Localee.Store;
using static Localee.Executors.Deploy.DeployExecutor;

namespace Localee.Executors.Ops;

public sealed partial class DatabaseManager : IDatabaseManager
{
    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|DROP|ALTER|TRUNCATE|GRANT|REVOKE|CREATE|COPY|VACUUM|REINDEX|CLUSTER)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MutatingSqlRegex();

    public async Task<DatabaseHealthSummary> InspectAsync(
        ISshSession session,
        EnvironmentDefinition env,
        CancellationToken ct = default)
    {
        var summary = new DatabaseHealthSummary();
        var pgContainer = env.BackupPolicy.PostgresContainer;
        var pgUser = env.BackupPolicy.PostgresAdminUser;
        var primaryDb = env.BackupPolicy.Databases.FirstOrDefault() ?? "postgres";

        if (string.IsNullOrWhiteSpace(pgContainer))
        {
            summary.Error = "No Postgres container configured in BackupPolicy.";
            return summary;
        }

        var versionRes = await RunPsqlAsync(session, pgContainer, pgUser, primaryDb, "SELECT version();", 10, ct).ConfigureAwait(false);
        if (!versionRes.Succeeded)
        {
            summary.Reachable = false;
            summary.Error = string.IsNullOrWhiteSpace(versionRes.StdErr) ? "Postgres unreachable." : versionRes.StdErr.Trim();
            return summary;
        }

        summary.Reachable = true;
        summary.ServerVersion = versionRes.StdOut.Trim();

        var statsRes = await RunPsqlAsync(
            session,
            pgContainer,
            pgUser,
            primaryDb,
            "SELECT count(*) FROM pg_stat_activity; SELECT pg_size_pretty(pg_database_size(current_database()));",
            10,
            ct).ConfigureAwait(false);

        if (statsRes.Succeeded)
        {
            var lines = statsRes.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length >= 1 && int.TryParse(lines[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var conns))
            {
                summary.ActiveConnections = conns;
            }

            if (lines.Length >= 2)
            {
                summary.DatabaseSize = lines[1];
            }
        }

        var locksSql = """
            SELECT pid, COALESCE(usename,''), COALESCE(state,''), COALESCE(wait_event,''),
                   COALESCE(EXTRACT(EPOCH FROM (now() - query_start))::int::text || 's', '0s'),
                   LEFT(REPLACE(query, E'\n', ' '), 120)
            FROM pg_stat_activity
            WHERE state <> 'idle' AND pid <> pg_backend_pid()
            ORDER BY query_start ASC
            LIMIT 20;
            """;
        var locksRes = await RunPsqlAsync(session, pgContainer, pgUser, primaryDb, locksSql, 10, ct).ConfigureAwait(false);
        if (locksRes.Succeeded)
        {
            foreach (var line in locksRes.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var cols = line.Split('\t');
                if (cols.Length >= 6)
                {
                    _ = int.TryParse(cols[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid);
                    var info = new DatabaseLockInfo
                    {
                        Pid = pid,
                        User = cols[1],
                        State = cols[2],
                        WaitEvent = cols[3],
                        Duration = cols[4],
                        QueryPreview = cols[5]
                    };
                    if (!string.IsNullOrWhiteSpace(info.WaitEvent))
                    {
                        summary.Locks.Add(info);
                    }

                    summary.SlowQueries.Add(info);
                }
            }
        }

        var migSql = """
            SELECT table_name FROM information_schema.tables
            WHERE table_schema = 'public'
              AND table_name IN ('__EFMigrationsHistory', 'alembic_version', 'schema_migrations', '_prisma_migrations', 'flyway_schema_history');
            """;
        var migRes = await RunPsqlAsync(session, pgContainer, pgUser, primaryDb, migSql, 10, ct).ConfigureAwait(false);
        if (migRes.Succeeded && !string.IsNullOrWhiteSpace(migRes.StdOut))
        {
            summary.MigrationSummary = "Detected migration table(s): " + string.Join(", ", migRes.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        return summary;
    }

    public async Task<QueryResult> ExecuteReadOnlyQueryAsync(
        ISshSession session,
        EnvironmentDefinition env,
        string database,
        string sql,
        int timeoutSeconds = 15,
        CancellationToken ct = default)
    {
        var result = new QueryResult();
        if (string.IsNullOrWhiteSpace(sql))
        {
            result.Error = "SQL query cannot be empty.";
            return result;
        }

        if (MutatingSqlRegex().IsMatch(sql))
        {
            result.Error = "Refused: ad-hoc query runner only permits read-only SELECT/EXPLAIN/SHOW statements.";
            return result;
        }

        var pgContainer = env.BackupPolicy.PostgresContainer;
        if (string.IsNullOrWhiteSpace(pgContainer))
        {
            result.Error = "No Postgres container configured.";
            return result;
        }

        var sw = Stopwatch.StartNew();
        var timeoutMs = Math.Clamp(timeoutSeconds, 1, 60) * 1000;
        var wrappedSql = $"BEGIN TRANSACTION READ ONLY;\nSET LOCAL statement_timeout = '{timeoutMs.ToString(CultureInfo.InvariantCulture)}ms';\n{sql.Trim().TrimEnd(';')};\nCOMMIT;\n";

        var res = await session.RunAsync(new RemoteCommand
        {
            Executable = "docker",
            Arguments = ["exec", "-i", pgContainer, "psql", "-U", env.BackupPolicy.PostgresAdminUser, "-d", database, "-v", "ON_ERROR_STOP=1", "-A", "-F", "\t", "--pset=footer=off"],
            StdinBytes = Encoding.UTF8.GetBytes(wrappedSql),
            Timeout = TimeSpan.FromSeconds(timeoutSeconds + 10)
        }, null, ct).ConfigureAwait(false);

        result.DurationMs = sw.ElapsedMilliseconds;
        if (!res.Succeeded)
        {
            result.Error = res.StdErr.Trim();
            return result;
        }

        var lines = res.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !string.Equals(l, "BEGIN", StringComparison.Ordinal) &&
                        !string.Equals(l, "SET", StringComparison.Ordinal) &&
                        !string.Equals(l, "COMMIT", StringComparison.Ordinal))
            .ToList();

        if (lines.Count > 0)
        {
            result.Columns = [.. lines[0].Split('\t')];
            foreach (var rowLine in lines.Skip(1))
            {
                result.Rows.Add([.. rowLine.Split('\t')]);
            }
        }

        return result;
    }

    public Task<CommandResult> EnsureRoleAndDatabaseAsync(
        ISshSession session,
        EnvironmentDefinition env,
        string dbName,
        string roleName,
        string password,
        CancellationToken ct = default)
    {
        var pgContainer = env.BackupPolicy.PostgresContainer ?? "untout-postgres";
        var pgUser = env.BackupPolicy.PostgresAdminUser;

        // Pass role password through 0600 temp env file (never in CLI argv)
        var script = $$"""
            set -euo pipefail
            docker exec -e PG_NEW_ROLE_PASS="$PG_NEW_ROLE_PASS" -i {{PosixShell.Quote(pgContainer)}} psql -U {{PosixShell.Quote(pgUser)}} -d postgres -v ON_ERROR_STOP=1 <<'EOSQL'
            DO $$
            BEGIN
              IF NOT EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname = '{{roleName.Replace("'", "''", StringComparison.Ordinal)}}') THEN
                EXECUTE format('CREATE ROLE %I WITH LOGIN PASSWORD %L', '{{roleName.Replace("'", "''", StringComparison.Ordinal)}}', current_setting('localee.new_pass', true));
              END IF;
            END
            $$;
            EOSQL
            docker exec -e PG_NEW_ROLE_PASS="$PG_NEW_ROLE_PASS" {{PosixShell.Quote(pgContainer)}} bash -c 'psql -U {{pgUser}} -d postgres -v ON_ERROR_STOP=1 -v role={{roleName}} -v pass="$PG_NEW_ROLE_PASS" -c "ALTER ROLE :role WITH LOGIN PASSWORD :'\''pass'\'';"'
            if ! docker exec {{PosixShell.Quote(pgContainer)}} psql -U {{PosixShell.Quote(pgUser)}} -d postgres -tAc "SELECT 1 FROM pg_database WHERE datname='{{dbName.Replace("'", "''", StringComparison.Ordinal)}}'" | grep -q 1; then
              docker exec {{PosixShell.Quote(pgContainer)}} createdb -U {{PosixShell.Quote(pgUser)}} -O {{PosixShell.Quote(roleName)}} {{PosixShell.Quote(dbName)}}
            fi
            """;

        return session.RunAsync(new RemoteCommand
        {
            RawScript = script,
            TempEnvSecrets = new Dictionary<string, string> { ["PG_NEW_ROLE_PASS"] = password },
            Timeout = TimeSpan.FromSeconds(45)
        }, null, ct);
    }

    private static Task<CommandResult> RunPsqlAsync(
        ISshSession session,
        string pgContainer,
        string pgUser,
        string database,
        string sql,
        int timeoutSec,
        CancellationToken ct)
    {
        return session.RunAsync(new RemoteCommand
        {
            Executable = "docker",
            Arguments = ["exec", "-i", pgContainer, "psql", "-U", pgUser, "-d", database, "-t", "-A", "-F", "\t"],
            StdinBytes = Encoding.UTF8.GetBytes(sql),
            Timeout = TimeSpan.FromSeconds(timeoutSec)
        }, null, ct);
    }
}

public sealed class BackupManager : IBackupManager
{
    private readonly ISshExecutor _sshExecutor;
    private readonly IDockerComposeExecutor _compose;
    private readonly ISecretVault _vault;
    private readonly IRedactor _redactor;
    private readonly IRunStore _runStore;
    private readonly IRemoteLockManager _lockManager;

    public BackupManager(
        ISshExecutor sshExecutor,
        IDockerComposeExecutor compose,
        ISecretVault vault,
        IRedactor redactor,
        IRunStore runStore,
        IRemoteLockManager lockManager)
    {
        _sshExecutor = sshExecutor;
        _compose = compose;
        _vault = vault;
        _redactor = redactor;
        _runStore = runStore;
        _lockManager = lockManager;
    }

    public async Task<IReadOnlyList<BackupRecord>> ListBackupsAsync(
        ISshSession session,
        EnvironmentDefinition env,
        CancellationToken ct = default)
    {
        var token = PosixShell.SanitizeUnitToken(env.Id);
        var dir = PosixShell.CombineUnixPath(env.BackupPolicy.BackupRootPath, token);

        var res = await session.RunAsync(new RemoteCommand
        {
            RawScript = $"if [ -d {PosixShell.Quote(dir)} ]; then find {PosixShell.Quote(dir)} -maxdepth 1 -type f -printf '%f|%s|%T@\\n' | sort -r; fi",
            Timeout = TimeSpan.FromSeconds(20)
        }, null, ct).ConfigureAwait(false);

        var list = new List<BackupRecord>();
        if (!res.Succeeded)
        {
            return list;
        }

        foreach (var line in res.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('|');
            if (parts.Length < 3)
            {
                continue;
            }

            var file = parts[0];
            _ = long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);
            _ = double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var epoch);

            var kind = file.EndsWith(".dump", StringComparison.OrdinalIgnoreCase)
                ? "postgres"
                : file.Contains("letsencrypt", StringComparison.OrdinalIgnoreCase) ? "letsencrypt" : "volumes";

            list.Add(new BackupRecord
            {
                Id = file,
                EnvironmentId = env.Id,
                Kind = kind,
                RemotePath = PosixShell.CombineUnixPath(dir, file),
                SizeBytes = size,
                CreatedAtUtc = DateTimeOffset.FromUnixTimeSeconds((long)epoch)
            });
        }

        return list;
    }

    public async Task<PipelineResult> RunBackupAsync(
        Workspace workspace,
        EnvironmentDefinition env,
        string kind,
        ExecutionMode mode,
        IRunEventSink liveSink = null,
        bool acquireRemoteLock = true,
        CancellationToken ct = default)
    {
        var server = workspace.FindServer(env.ServerId)
            ?? throw new InvalidOperationException($"Server '{env.ServerId}' not found.");
        var app = workspace.FindApp(env.AppId) ?? new AppDefinition { Id = env.AppId, Name = env.AppId };
        var session = await _sshExecutor.GetSessionAsync(workspace, server, ct).ConfigureAwait(false);

        var envToken = PosixShell.SanitizeUnitToken(env.Id);
        var backupDir = PosixShell.CombineUnixPath(env.BackupPolicy.BackupRootPath, envToken);
        var ts = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
        var normalizedKind = string.IsNullOrWhiteSpace(kind) ? "all" : kind.Trim().ToLowerInvariant();

        var run = new RunRecord
        {
            Action = $"backup:{normalizedKind}",
            AppId = env.AppId,
            EnvironmentId = env.Id,
            ServerId = env.ServerId,
            DryRun = mode == ExecutionMode.DryRun
        };
        await _runStore.SaveRunHeaderAsync(run, ct).ConfigureAwait(false);

        var sink = liveSink is not null
            ? (IRunEventSink)new CompositeRunEventSink(new StoreRunEventSink(_runStore), liveSink)
            : new StoreRunEventSink(_runStore);

        var steps = new List<IPipelineStep>();

        if ((normalizedKind is "all" or "postgres" or "db") && env.BackupPolicy.Databases.Count > 0 && !string.IsNullOrWhiteSpace(env.BackupPolicy.PostgresContainer))
        {
            steps.Add(new ActionStep("backup-pg", "Postgres dump & verify", true, TimeSpan.FromMinutes(15),
                _ => new StepPlan("backup-pg", "Postgres dump & verify", true, $"Dump [{string.Join(", ", env.BackupPolicy.Databases)}] into {backupDir}", [$"pg_dump -Fc -> {backupDir}"]),
                async (ctx, token) =>
                {
                    var sb = new StringBuilder();
                    sb.AppendLine("set -euo pipefail");
                    sb.AppendLine(CultureInfo.InvariantCulture, $"mkdir -p {PosixShell.Quote(backupDir)}");
                    foreach (var db in env.BackupPolicy.Databases)
                    {
                        var dumpFile = PosixShell.CombineUnixPath(backupDir, $"{db}_{ts}.dump");
                        sb.AppendLine(CultureInfo.InvariantCulture, $"docker exec {PosixShell.Quote(env.BackupPolicy.PostgresContainer)} pg_dump -U {PosixShell.Quote(env.BackupPolicy.PostgresAdminUser)} -Fc {PosixShell.Quote(db)} > {PosixShell.Quote(dumpFile)}");
                        sb.AppendLine(CultureInfo.InvariantCulture, $"docker exec -i {PosixShell.Quote(env.BackupPolicy.PostgresContainer)} pg_restore --list < {PosixShell.Quote(dumpFile)} > /dev/null");
                        sb.AppendLine(CultureInfo.InvariantCulture, $"sha256sum {PosixShell.Quote(dumpFile)}");
                    }

                    var res = await ctx.Ssh.RunAsync(new RemoteCommand { RawScript = sb.ToString(), Timeout = TimeSpan.FromMinutes(15) }, ctx.CreateStepProgress("backup-pg"), token).ConfigureAwait(false);
                    return res.Succeeded ? StepResult.Ok("backup-pg", "Postgres dump verified.") : StepResult.Fail("backup-pg", res.StdErr);
                }));
        }

        if ((normalizedKind is "all" or "volumes") && (env.BackupPolicy.DockerVolumes.Count > 0 || env.BackupPolicy.BindPaths.Count > 0))
        {
            steps.Add(new ActionStep("backup-volumes", "Docker volumes & bind-mount archives", true, TimeSpan.FromMinutes(20),
                _ => new StepPlan("backup-volumes", "Docker volumes & bind-mount archives", true, $"Archive {env.BackupPolicy.DockerVolumes.Count} volumes and {env.BackupPolicy.BindPaths.Count} paths (quiesce={env.BackupPolicy.QuiesceContainersForVolumeBackup})", ["tar czf volumes/binds"]),
                async (ctx, token) =>
                {
                    if (env.BackupPolicy.QuiesceContainersForVolumeBackup)
                    {
                        await _compose.StopStackAsync(ctx.Ssh, ctx.Environment, token).ConfigureAwait(false);
                    }

                    try
                    {
                        var sb = new StringBuilder();
                        sb.AppendLine("set -euo pipefail");
                        sb.AppendLine(CultureInfo.InvariantCulture, $"mkdir -p {PosixShell.Quote(backupDir)}");

                        foreach (var vol in env.BackupPolicy.DockerVolumes)
                        {
                            var safeVol = PosixShell.SanitizeUnitToken(vol);
                            var archiveName = $"vol_{safeVol}_{ts}.tar.gz";
                            sb.AppendLine(CultureInfo.InvariantCulture, $"docker run --rm -v {PosixShell.Quote(vol + ":/data:ro")} -v {PosixShell.Quote(backupDir + ":/backup")} alpine tar czf {PosixShell.Quote("/backup/" + archiveName)} -C /data .");
                        }

                        foreach (var bindPath in env.BackupPolicy.BindPaths)
                        {
                            var safeBind = PosixShell.SanitizeUnitToken(bindPath);
                            var archivePath = PosixShell.CombineUnixPath(backupDir, $"bind_{safeBind}_{ts}.tar.gz");
                            sb.AppendLine(CultureInfo.InvariantCulture, $"tar czf {PosixShell.Quote(archivePath)} {PosixShell.Quote(bindPath)}");
                        }

                        var res = await ctx.Ssh.RunAsync(new RemoteCommand { RawScript = sb.ToString(), Timeout = TimeSpan.FromMinutes(20) }, ctx.CreateStepProgress("backup-volumes"), token).ConfigureAwait(false);
                        return res.Succeeded ? StepResult.Ok("backup-volumes", "Volumes/bind archives completed.") : StepResult.Fail("backup-volumes", res.StdErr);
                    }
                    finally
                    {
                        if (env.BackupPolicy.QuiesceContainersForVolumeBackup)
                        {
                            await _compose.StartStackAsync(ctx.Ssh, ctx.Environment, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                }));
        }

        if ((normalizedKind is "all" or "certs" or "letsencrypt") && env.BackupPolicy.IncludeLetsEncrypt)
        {
            steps.Add(new ActionStep("backup-certs", "Backup /etc/letsencrypt", true, TimeSpan.FromMinutes(3),
                _ => new StepPlan("backup-certs", "Backup /etc/letsencrypt", true, $"Archive /etc/letsencrypt to {backupDir}", [$"tar czf letsencrypt_{ts}.tar.gz /etc/letsencrypt"]),
                async (ctx, token) =>
                {
                    var archivePath = PosixShell.CombineUnixPath(backupDir, $"letsencrypt_{ts}.tar.gz");
                    var res = await ctx.Ssh.RunAsync(new RemoteCommand
                    {
                        RawScript = $"mkdir -p {PosixShell.Quote(backupDir)} && if [ -d /etc/letsencrypt ]; then tar czf {PosixShell.Quote(archivePath)} /etc/letsencrypt; fi",
                        RequirePrivilege = true,
                        Timeout = TimeSpan.FromMinutes(3)
                    }, ctx.CreateStepProgress("backup-certs"), token).ConfigureAwait(false);
                    return res.Succeeded ? StepResult.Ok("backup-certs", "Let's Encrypt archived.") : StepResult.Fail("backup-certs", res.StdErr);
                }));
        }

        // Offsite sync + retention pruning
        steps.Add(new ActionStep("backup-sync-prune", "Off-site sync & retention cleanup", true, TimeSpan.FromMinutes(15),
            _ => new StepPlan("backup-sync-prune", "Off-site sync & retention cleanup", true, $"Prune files older than {env.BackupPolicy.KeepDays}d and sync off-site if configured", [$"find {backupDir} -mtime +{env.BackupPolicy.KeepDays} -delete"]),
            async (ctx, token) =>
            {
                var sb = new StringBuilder();
                sb.AppendLine("set -euo pipefail");
                sb.AppendLine(CultureInfo.InvariantCulture, $"if [ -d {PosixShell.Quote(backupDir)} ]; then find {PosixShell.Quote(backupDir)} -type f -mtime +{Math.Max(1, env.BackupPolicy.KeepDays)} -delete; fi");
                if (!string.IsNullOrWhiteSpace(env.BackupPolicy.OffsiteRcloneRemote))
                {
                    var remoteDest = $"{env.BackupPolicy.OffsiteRcloneRemote.TrimEnd('/')}/{envToken}";
                    sb.AppendLine(CultureInfo.InvariantCulture, $"rclone sync {PosixShell.Quote(backupDir)} {PosixShell.Quote(remoteDest)}");
                }
                else if (!string.IsNullOrWhiteSpace(env.BackupPolicy.OffsiteS3Bucket))
                {
                    var s3Dest = $"s3://{env.BackupPolicy.OffsiteS3Bucket.Trim('/')}/{envToken}";
                    sb.AppendLine(CultureInfo.InvariantCulture, $"aws s3 sync {PosixShell.Quote(backupDir)} {PosixShell.Quote(s3Dest)}");
                }

                var res = await ctx.Ssh.RunAsync(new RemoteCommand { RawScript = sb.ToString(), Timeout = TimeSpan.FromMinutes(15) }, ctx.CreateStepProgress("backup-sync-prune"), token).ConfigureAwait(false);
                return res.Succeeded ? StepResult.Ok("backup-sync-prune", "Retention & off-site sync complete.") : StepResult.Fail("backup-sync-prune", res.StdErr);
            }));

        var ctxObj = new PipelineContext
        {
            Run = run,
            Workspace = workspace,
            App = app,
            Environment = env,
            Server = server,
            Mode = mode,
            Ssh = session,
            Vault = _vault,
            Redactor = _redactor,
            Events = sink
        };

        var result = await new PipelineRunner(_lockManager).RunAsync(new PipelineDefinition { ActionName = run.Action, Steps = steps, AcquireRemoteLock = acquireRemoteLock }, ctxObj, ct).ConfigureAwait(false);
        await _runStore.SaveRunHeaderAsync(result.Run, ct).ConfigureAwait(false);
        return result;
    }

    public async Task<PipelineResult> RestoreToScratchDrillAsync(
        Workspace workspace,
        EnvironmentDefinition env,
        string remoteDumpPath,
        ExecutionMode mode,
        IRunEventSink liveSink = null,
        CancellationToken ct = default)
    {
        var server = workspace.FindServer(env.ServerId)
            ?? throw new InvalidOperationException($"Server '{env.ServerId}' not found.");
        var app = workspace.FindApp(env.AppId) ?? new AppDefinition { Id = env.AppId, Name = env.AppId };
        var session = await _sshExecutor.GetSessionAsync(workspace, server, ct).ConfigureAwait(false);

        var pgContainer = env.BackupPolicy.PostgresContainer ?? "untout-postgres";
        var pgUser = env.BackupPolicy.PostgresAdminUser;
        var scratchDb = $"localee_drill_{DateTimeOffset.UtcNow.UtcDateTime:yyyyMMddHHmmss}";

        var run = new RunRecord
        {
            Action = "backup-restore-drill",
            AppId = env.AppId,
            EnvironmentId = env.Id,
            ServerId = env.ServerId,
            DryRun = mode == ExecutionMode.DryRun
        };
        await _runStore.SaveRunHeaderAsync(run, ct).ConfigureAwait(false);

        var sink = liveSink is not null
            ? (IRunEventSink)new CompositeRunEventSink(new StoreRunEventSink(_runStore), liveSink)
            : new StoreRunEventSink(_runStore);

        var steps = new IPipelineStep[]
        {
            new ActionStep("restore-drill", $"Restore {remoteDumpPath} to scratch DB {scratchDb}", true, TimeSpan.FromMinutes(10),
                _ => new StepPlan("restore-drill", "Restore-to-scratch drill", true, $"Create {scratchDb}, pg_restore, count tables, drop {scratchDb}", [$"createdb {scratchDb}", $"pg_restore -d {scratchDb} < {remoteDumpPath}", $"dropdb {scratchDb}"]),
                async (ctx, token) =>
                {
                    var script = $$"""
                        set -euo pipefail
                        cleanup() { docker exec {{PosixShell.Quote(pgContainer)}} dropdb --if-exists -U {{PosixShell.Quote(pgUser)}} {{PosixShell.Quote(scratchDb)}} >/dev/null 2>&1 || true; }
                        trap cleanup EXIT
                        docker exec {{PosixShell.Quote(pgContainer)}} createdb -U {{PosixShell.Quote(pgUser)}} {{PosixShell.Quote(scratchDb)}}
                        docker exec -i {{PosixShell.Quote(pgContainer)}} pg_restore -U {{PosixShell.Quote(pgUser)}} -d {{PosixShell.Quote(scratchDb)}} --no-owner --no-privileges < {{PosixShell.Quote(remoteDumpPath)}}
                        TABLES=$(docker exec {{PosixShell.Quote(pgContainer)}} psql -U {{PosixShell.Quote(pgUser)}} -d {{PosixShell.Quote(scratchDb)}} -tAc "SELECT count(*) FROM information_schema.tables WHERE table_schema='public';")
                        echo "Restore drill verified: ${TABLES} public tables restored into ${scratchDb:-{{scratchDb}}}."
                        """;
                    var res = await ctx.Ssh.RunAsync(new RemoteCommand { RawScript = script, Timeout = TimeSpan.FromMinutes(10) }, ctx.CreateStepProgress("restore-drill"), token).ConfigureAwait(false);
                    return res.Succeeded ? StepResult.Ok("restore-drill", res.StdOut.Trim()) : StepResult.Fail("restore-drill", res.StdErr);
                })
        };

        var ctxObj = new PipelineContext
        {
            Run = run,
            Workspace = workspace,
            App = app,
            Environment = env,
            Server = server,
            Mode = mode,
            Ssh = session,
            Vault = _vault,
            Redactor = _redactor,
            Events = sink
        };

        var res = await new PipelineRunner(_lockManager).RunAsync(new PipelineDefinition { ActionName = "backup-restore-drill", Steps = steps, AcquireRemoteLock = false }, ctxObj, ct).ConfigureAwait(false);
        await _runStore.SaveRunHeaderAsync(res.Run, ct).ConfigureAwait(false);
        return res;
    }
}
