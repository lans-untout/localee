using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Diff;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Core.Shell;
using Localee.Executors.Docker;
using Localee.Store;

namespace Localee.Executors.Deploy;

public sealed class DeployExecutor : IDeployExecutor
{
    private readonly ISshExecutor _sshExecutor;
    private readonly ISecretVault _vault;
    private readonly IRedactor _redactor;
    private readonly IRunStore _runStore;
    private readonly IWorkspaceStore _workspaceStore;
    private readonly IRemoteLockManager _lockManager;
    private readonly IDockerComposeExecutor _compose;
    private readonly IConfigManager _configManager;
    private readonly IRegistryClient _registry;
    private readonly IReleaseNotesClient _releaseNotes;
    private readonly IDnsProbe _dnsProbe;
    private readonly IHttpProbe _httpProbe;

    public DeployExecutor(
        ISshExecutor sshExecutor,
        ISecretVault vault,
        IRedactor redactor,
        IRunStore runStore,
        IWorkspaceStore workspaceStore,
        IRemoteLockManager lockManager,
        IDockerComposeExecutor compose,
        IConfigManager configManager,
        IRegistryClient registry,
        IReleaseNotesClient releaseNotes,
        IDnsProbe dnsProbe,
        IHttpProbe httpProbe)
    {
        _sshExecutor = sshExecutor;
        _vault = vault;
        _redactor = redactor;
        _runStore = runStore;
        _workspaceStore = workspaceStore;
        _lockManager = lockManager;
        _compose = compose;
        _configManager = configManager;
        _registry = registry;
        _releaseNotes = releaseNotes;
        _dnsProbe = dnsProbe;
        _httpProbe = httpProbe;
    }

    public async Task<PreflightReport> RunPreflightAsync(Workspace workspace, EnvironmentDefinition env, CancellationToken ct = default)
    {
        var report = new PreflightReport();
        var server = workspace.FindServer(env.ServerId);
        if (server is null)
        {
            report.Checks.Add(new PreflightCheckResult
            {
                CheckId = "server",
                Name = "Server inventory",
                Status = PreflightStatus.Fail,
                Message = $"Server '{env.ServerId}' not found."
            });
            return report;
        }

        // 1. Settings & secrets validation
        var secretIds = _vault.IsUnlocked
            ? (await _vault.ListMetadataAsync(ct).ConfigureAwait(false)).Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var validationErrors = SettingsSchemaValidator.ValidateEnvironment(
            workspace,
            env,
            _vault.IsUnlocked ? id => secretIds.Contains(id) : null);

        report.Checks.Add(new PreflightCheckResult
        {
            CheckId = "settings",
            Name = "Settings & secret references",
            Status = validationErrors.Count == 0 ? PreflightStatus.Pass : PreflightStatus.Fail,
            Message = validationErrors.Count == 0 ? "All settings and secret references valid." : string.Join("; ", validationErrors)
        });

        // 2. SSH + host-key connectivity
        var (ok, msg, _, _) = await _sshExecutor.TestConnectionAsync(workspace, server, ct).ConfigureAwait(false);
        report.Checks.Add(new PreflightCheckResult
        {
            CheckId = "ssh",
            Name = "SSH & pinned host key",
            Status = ok ? PreflightStatus.Pass : PreflightStatus.Fail,
            Message = msg
        });

        if (!ok)
        {
            return report;
        }

        var session = await _sshExecutor.GetSessionAsync(workspace, server, ct).ConfigureAwait(false);

        // 3. Disk & memory
        var diskRes = await session.RunAsync(new RemoteCommand
        {
            RawScript = $"df -Pm {PosixShell.Quote(env.DeployPath)} 2>/dev/null || df -Pm / | tail -n 1",
            Timeout = TimeSpan.FromSeconds(15)
        }, null, ct).ConfigureAwait(false);
        var freeDiskMb = ParseAvailableMbFromDf(diskRes.StdOut);
        report.Checks.Add(new PreflightCheckResult
        {
            CheckId = "disk",
            Name = "Remote disk space",
            Status = freeDiskMb < 0 ? PreflightStatus.Warning : (freeDiskMb >= env.Settings.MinFreeDiskMb ? PreflightStatus.Pass : PreflightStatus.Fail),
            Message = freeDiskMb < 0 ? "Could not determine free disk space." : $"{freeDiskMb} MB available (min {env.Settings.MinFreeDiskMb} MB)."
        });

        var memRes = await session.RunAsync(new RemoteCommand
        {
            RawScript = "free -m | awk '/^Mem:/ {print $7}'",
            Timeout = TimeSpan.FromSeconds(15)
        }, null, ct).ConfigureAwait(false);
        var parsedMem = int.TryParse(memRes.StdOut.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var freeMemMb);
        report.Checks.Add(new PreflightCheckResult
        {
            CheckId = "memory",
            Name = "Remote available memory",
            Status = !parsedMem ? PreflightStatus.Warning : (freeMemMb >= env.Settings.MinFreeMemoryMb ? PreflightStatus.Pass : PreflightStatus.Warning),
            Message = !parsedMem ? "Could not parse free memory." : $"{freeMemMb} MB available (min {env.Settings.MinFreeMemoryMb} MB)."
        });

        // 4. Remote path & env file
        var envFullPath = PosixShell.CombineUnixPath(env.DeployPath, env.EnvFile);
        var envExists = await session.FileExistsAsync(envFullPath, ct).ConfigureAwait(false);
        report.Checks.Add(new PreflightCheckResult
        {
            CheckId = "env-file",
            Name = "Remote env file",
            Status = envExists ? PreflightStatus.Pass : PreflightStatus.Fail,
            Message = envExists ? $"Found {envFullPath}." : $"Missing {envFullPath}."
        });

        // 5. DB reachability (if configured)
        if (!string.IsNullOrWhiteSpace(env.BackupPolicy.PostgresContainer) && env.BackupPolicy.Databases.Count > 0)
        {
            var pgRes = await session.RunAsync(new RemoteCommand
            {
                Executable = "docker",
                Arguments = ["exec", env.BackupPolicy.PostgresContainer, "pg_isready", "-U", env.BackupPolicy.PostgresAdminUser],
                Timeout = TimeSpan.FromSeconds(15)
            }, null, ct).ConfigureAwait(false);
            report.Checks.Add(new PreflightCheckResult
            {
                CheckId = "postgres",
                Name = "Shared Postgres reachability",
                Status = pgRes.Succeeded ? PreflightStatus.Pass : PreflightStatus.Fail,
                Message = pgRes.Succeeded ? "Postgres accepting connections." : $"Postgres check failed: {pgRes.StdErr.Trim()}"
            });
        }

        // 6. DNS preflight
        if (env.Settings.CheckDnsInPreflight && env.Domains.Count > 0)
        {
            foreach (var domain in env.Domains)
            {
                var dns = await _dnsProbe.CheckAsync(domain, server.Host, env.Settings.CheckMxSpfDkim, ct).ConfigureAwait(false);
                report.Checks.Add(new PreflightCheckResult
                {
                    CheckId = $"dns:{domain}",
                    Name = $"DNS ({domain})",
                    Status = dns.PointsToExpectedIp ? PreflightStatus.Pass : PreflightStatus.Warning,
                    Message = dns.Summary
                });
            }
        }

        return report;
    }

    public async Task<PipelineResult> DeployAsync(
        Workspace workspace,
        EnvironmentDefinition env,
        string targetTag,
        ExecutionMode mode,
        bool skipBackup = false,
        bool updateComposeFile = false,
        IRunEventSink liveSink = null,
        CancellationToken ct = default)
    {
        var app = workspace.FindApp(env.AppId) ?? new AppDefinition { Id = env.AppId, Name = env.AppId };
        var server = workspace.FindServer(env.ServerId)
            ?? throw new InvalidOperationException($"Server '{env.ServerId}' not found.");

        await _vault.PopulateRedactorAsync(_redactor, ct).ConfigureAwait(false);
        var session = await _sshExecutor.GetSessionAsync(workspace, server, ct).ConfigureAwait(false);

        var run = new RunRecord
        {
            Action = "deploy",
            AppId = env.AppId,
            EnvironmentId = env.Id,
            ServerId = env.ServerId,
            DryRun = mode == ExecutionMode.DryRun,
            TargetTag = targetTag,
            PreviousTag = env.CurrentRelease?.Tag,
            RollbackHint = env.CurrentRelease is not null ? $"Rollback to tag '{env.CurrentRelease.Tag}'" : null
        };
        await _runStore.SaveRunHeaderAsync(run, ct).ConfigureAwait(false);

        var sink = liveSink is not null
            ? (IRunEventSink)new CompositeRunEventSink(new StoreRunEventSink(_runStore), liveSink)
            : new StoreRunEventSink(_runStore);

        var steps = new List<IPipelineStep>();

        // 1. GHCR read-only login (token via stdin, never argv)
        var ghcrSecretRef = await FindFirstAvailableSecretRefAsync(
            [
                "global/GITHUB_TOKEN",
                env.GhcrTokenSecretRef,
                app.GhcrTokenSecretRef,
                app.GitHubTokenSecretRef,
                env.GitHubTokenSecretRef,
                "global/GHCR_PAT"
            ],
            ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(ghcrSecretRef))
        {
            steps.Add(new ActionStep("ghcr-login", "GHCR registry login", false, TimeSpan.FromSeconds(30),
                _ => new StepPlan("ghcr-login", "GHCR registry login", false, "Authenticate docker to ghcr.io via stdin token", ["docker login ghcr.io -u token --password-stdin"]),
                async (ctx, token) =>
                {
                    var ghcrToken = await ResolveSecretRefAsync(ghcrSecretRef, token).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(ghcrToken))
                    {
                        return StepResult.Fail("ghcr-login", $"GHCR token secret '{ghcrSecretRef}' not found in vault.", ErrorCategory.Auth);
                    }

                    ctx.Redactor.RegisterSecret("GHCR_TOKEN", ghcrToken);
                    var loginRes = await ctx.Ssh.RunAsync(new RemoteCommand
                    {
                        Executable = "docker",
                        Arguments = ["login", "ghcr.io", "-u", "token", "--password-stdin"],
                        StdinBytes = Encoding.UTF8.GetBytes(ghcrToken + "\n"),
                        Timeout = TimeSpan.FromSeconds(30)
                    }, ctx.CreateStepProgress("ghcr-login"), token).ConfigureAwait(false);

                    return loginRes.Succeeded
                        ? StepResult.Ok("ghcr-login", "Authenticated to ghcr.io.")
                        : StepResult.Fail("ghcr-login", $"GHCR login failed: {loginRes.StdErr}", ErrorCategory.Auth);
                }));
        }

        // 3. Ensure remote compose & env files exist (create from workspace/local repo when missing)
        var envFilePath = PosixShell.CombineUnixPath(env.DeployPath, env.EnvFile);
        var composeFilePath = PosixShell.CombineUnixPath(env.DeployPath, env.ComposeFile);
        steps.Add(new ActionStep("prepare-files", "Ensure remote compose & env files", true, TimeSpan.FromSeconds(30),
            _ => new StepPlan("prepare-files", "Ensure remote compose & env files", true, updateComposeFile ? $"Ensure {env.EnvFile} and update {env.ComposeFile} from GitHub ref '{targetTag}'" : $"Ensure {env.DeployPath} has {env.ComposeFile} and {env.EnvFile}", updateComposeFile ? [$"mkdir -p {env.DeployPath}", $"write {envFilePath} if missing (0600)", $"fetch {env.ComposeFile} at '{targetTag}' and upload to {composeFilePath} (0644, with backup)"] : [$"mkdir -p {env.DeployPath}", $"write {envFilePath} if missing (0600)", $"write {composeFilePath} if missing (0644)"]),
            async (ctx, token) =>
            {
                var mkdir = await ctx.Ssh.RunAsync(new RemoteCommand
                {
                    Executable = "mkdir",
                    Arguments = ["-p", env.DeployPath],
                    RequirePrivilege = true,
                    Timeout = TimeSpan.FromSeconds(15)
                }, ctx.CreateStepProgress("prepare-files"), token).ConfigureAwait(false);
                if (!mkdir.Succeeded)
                {
                    return StepResult.Fail("prepare-files", $"Could not create {env.DeployPath}: {mkdir.StdErr}");
                }

                if (!await ctx.Ssh.FileExistsAsync(envFilePath, token).ConfigureAwait(false))
                {
                    var envContent = await RenderEnvFileAsync(env, token).ConfigureAwait(false);
                    await ctx.Ssh.WriteFileAtomicAsync(envFilePath, Encoding.UTF8.GetBytes(envContent), 0x180, false, token).ConfigureAwait(false);
                    await ctx.EmitLineAsync("prepare-files", $"Created {envFilePath} from workspace env vars.", false, token).ConfigureAwait(false);
                }

                var remoteComposeExists = await ctx.Ssh.FileExistsAsync(composeFilePath, token).ConfigureAwait(false);
                if (!remoteComposeExists || updateComposeFile)
                {
                    string composeContent = null;
                    string composeSource = null;
                    if (updateComposeFile)
                    {
                        var repo = app.GitHubRepo?.Trim().Trim('/');
                        if (string.IsNullOrWhiteSpace(repo) || !repo.Contains('/', StringComparison.Ordinal))
                        {
                            return StepResult.Fail("prepare-files", $"Compose update was requested, but app '{app.Id}' has no GitHubRepo configured to fetch '{env.ComposeFile}' at '{targetTag}'.");
                        }

                        var ghTokenRef = await FindFirstAvailableSecretRefAsync(
                            [
                                "global/GITHUB_TOKEN",
                                app.GitHubTokenSecretRef,
                                env.GitHubTokenSecretRef,
                                app.GhcrTokenSecretRef,
                                env.GhcrTokenSecretRef,
                                "global/GHCR_PAT"
                            ],
                            token).ConfigureAwait(false);
                        var ghToken = await ResolveSecretRefAsync(ghTokenRef, token).ConfigureAwait(false);
                        try
                        {
                            composeContent = await _releaseNotes.GetFileAtRefAsync(repo, env.ComposeFile, targetTag, ghToken, token).ConfigureAwait(false);
                            composeSource = $"{repo}@{targetTag}:{env.ComposeFile}";
                        }
                        catch (Exception ex)
                        {
                            return StepResult.Fail("prepare-files", $"Could not fetch compose file '{env.ComposeFile}' at deployed version '{targetTag}' from '{repo}': {ctx.Redactor.Redact(ex.Message)}");
                        }
                    }
                    else
                    {
                        var localCompose = FindLocalComposeFile(ctx.Workspace, app, env);
                        if (localCompose is null)
                        {
                            return StepResult.Fail("prepare-files", $"Remote compose file {composeFilePath} is missing and no compose file could be resolved at '{targetTag}'. Enable 'Update compose file' or add a local compose file.");
                        }

                        composeContent = localCompose.Value.Content;
                        composeSource = localCompose.Value.FileName;
                    }

                    var composeBytes = Encoding.UTF8.GetBytes(composeContent);
                    if (remoteComposeExists)
                    {
                        var existingComposeBytes = await ctx.Ssh.ReadFileAsync(composeFilePath, token).ConfigureAwait(false);
                        if (existingComposeBytes.AsSpan().SequenceEqual(composeBytes))
                        {
                            await ctx.EmitLineAsync("prepare-files", $"Remote compose file {composeFilePath} already matches {composeSource}.", false, token).ConfigureAwait(false);
                        }
                        else
                        {
                            await ctx.Ssh.WriteFileAtomicAsync(composeFilePath, composeBytes, 0x1A4, true, token).ConfigureAwait(false);
                            await ctx.EmitLineAsync("prepare-files", $"Updated remote compose file {composeFilePath} from {composeSource} (previous file backed up).", false, token).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        await ctx.Ssh.WriteFileAtomicAsync(composeFilePath, composeBytes, 0x1A4, false, token).ConfigureAwait(false);
                        await ctx.EmitLineAsync("prepare-files", $"Uploaded compose file from {composeSource} to {composeFilePath}.", false, token).ConfigureAwait(false);
                    }
                }

                return StepResult.Ok("prepare-files", updateComposeFile ? "Remote compose and env files ready (compose update enabled)." : "Remote compose and env files ready.");
            }));

        // 4. Docker compose pull
        var composePullArgs = DockerComposeExecutor.BuildComposeBaseArgs(env);
        composePullArgs.Add("pull");
        steps.Add(new ActionStep("pull", $"Pull images ({targetTag})", true, TimeSpan.FromMinutes(10),
            _ => new StepPlan("pull", $"Pull images ({targetTag})", true, $"Pull images for tag {targetTag}", [PosixShell.FormatCommand("docker", composePullArgs)]),
            async (ctx, token) =>
            {
                var res = await ctx.Ssh.RunAsync(new RemoteCommand
                {
                    Executable = "docker",
                    Arguments = composePullArgs,
                    WorkingDirectory = env.DeployPath,
                    TempEnvSecrets = BuildImageEnvironment(env, targetTag),
                    Timeout = TimeSpan.FromMinutes(10)
                }, ctx.CreateStepProgress("pull"), token).ConfigureAwait(false);
                return res.Succeeded ? StepResult.Ok("pull", "Images pulled.") : StepResult.Fail("pull", $"Pull failed: {res.StdErr}");
            }));

        // 4. Database migrations (only when a migrator service is configured)
        var migratorService = ResolveMigratorService(env);
        if (!string.IsNullOrWhiteSpace(migratorService))
        {
            steps.Add(new ActionStep("migrate", "Database migrations", true, TimeSpan.FromMinutes(15),
                _ => new StepPlan("migrate", "Database migrations", true, $"Check '{migratorService}' with --check, then apply pending migrations", [$"docker compose run --rm -T {migratorService} --check", $"docker compose run --rm -T {migratorService}"]),
                async (ctx, token) =>
                {
                    var imageEnv = BuildImageEnvironment(env, targetTag);
                    var checkArgs = BuildMigratorRunArgs(env, migratorService);
                    checkArgs.Add("--check");
                    var checkRes = await ctx.Ssh.RunAsync(new RemoteCommand
                    {
                        Executable = "docker",
                        Arguments = checkArgs,
                        WorkingDirectory = env.DeployPath,
                        TempEnvSecrets = imageEnv,
                        Timeout = TimeSpan.FromMinutes(5)
                    }, ctx.CreateStepProgress("migrate"), token).ConfigureAwait(false);

                    if (checkRes.ExitCode == 0)
                    {
                        return StepResult.Ok("migrate", "No pending database migrations.");
                    }

                    if (checkRes.ExitCode != 2)
                    {
                        return StepResult.Fail("migrate", $"Migration check failed (exit {checkRes.ExitCode}): {checkRes.StdErr.Trim()}");
                    }

                    await ctx.EmitLineAsync("migrate", "Pending database migrations detected; applying.", false, token).ConfigureAwait(false);
                    var applyArgs = BuildMigratorRunArgs(env, migratorService);
                    var applyRes = await ctx.Ssh.RunAsync(new RemoteCommand
                    {
                        Executable = "docker",
                        Arguments = applyArgs,
                        WorkingDirectory = env.DeployPath,
                        TempEnvSecrets = imageEnv,
                        Timeout = TimeSpan.FromMinutes(15)
                    }, ctx.CreateStepProgress("migrate"), token).ConfigureAwait(false);

                    return applyRes.Succeeded
                        ? StepResult.Ok("migrate", "Database migrations applied.")
                        : StepResult.Fail("migrate", $"Migration failed (exit {applyRes.ExitCode}): {applyRes.StdErr.Trim()}");
                }));
        }

        // 5. Docker compose up -d --remove-orphans
        var composeUpArgs = DockerComposeExecutor.BuildComposeBaseArgs(env);
        composeUpArgs.Add("up");
        composeUpArgs.Add("-d");
        composeUpArgs.Add("--remove-orphans");
        steps.Add(new ActionStep("up", "Start/update containers", true, TimeSpan.FromMinutes(5),
            _ => new StepPlan("up", "Start/update containers", true, "Bring compose stack up with updated images", [PosixShell.FormatCommand("docker", composeUpArgs)]),
            async (ctx, token) =>
            {
                var res = await ctx.Ssh.RunAsync(new RemoteCommand
                {
                    Executable = "docker",
                    Arguments = composeUpArgs,
                    WorkingDirectory = env.DeployPath,
                    TempEnvSecrets = BuildImageEnvironment(env, targetTag),
                    Timeout = TimeSpan.FromMinutes(5)
                }, ctx.CreateStepProgress("up"), token).ConfigureAwait(false);
                return res.Succeeded ? StepResult.Ok("up", "Stack updated.") : StepResult.Fail("up", $"Compose up failed: {res.StdErr}");
            }));

        // 5. Wait healthy
        steps.Add(new ActionStep("wait-healthy", "Wait for containers healthy", false, TimeSpan.FromMinutes(3),
            _ => new StepPlan("wait-healthy", "Wait for containers healthy", false, "Poll container state/health until healthy", ["docker compose ps / docker inspect"]),
            async (ctx, token) =>
            {
                var deadline = DateTimeOffset.UtcNow.AddMinutes(2);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    token.ThrowIfCancellationRequested();
                    var statuses = await _compose.GetStatusAsync(ctx.Ssh, ctx.Environment, token).ConfigureAwait(false);
                    var oom = statuses.FirstOrDefault(c => c.IsExit137);
                    if (oom is not null)
                    {
                        return StepResult.Fail("wait-healthy", $"Container '{oom.Name}' was OOMKilled (exit 137).");
                    }

                    var unhealthy = statuses.FirstOrDefault(c => string.Equals(c.Health, "unhealthy", StringComparison.OrdinalIgnoreCase));
                    if (unhealthy is not null)
                    {
                        return StepResult.Fail("wait-healthy", $"Container '{unhealthy.Name}' reported unhealthy.");
                    }

                    var allReady = statuses.Count > 0 && statuses.All(c =>
                        string.Equals(c.State, "running", StringComparison.OrdinalIgnoreCase) &&
                        (string.IsNullOrEmpty(c.Health) || string.Equals(c.Health, "healthy", StringComparison.OrdinalIgnoreCase)));

                    if (allReady)
                    {
                        ctx.Bag["liveContainers"] = statuses;
                        return StepResult.Ok("wait-healthy", $"All {statuses.Count} containers running/healthy.");
                    }

                    await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
                }

                return StepResult.Fail("wait-healthy", "Timed out waiting for containers to become healthy.", ErrorCategory.Timeout);
            }));

        // 6. Smoke checks
        if (env.SmokeChecks.Count > 0 || env.HealthUrls.Count > 0)
        {
            steps.Add(new ActionStep("smoke", "HTTP smoke checks", false, TimeSpan.FromMinutes(2),
                _ =>
                {
                    var urls = env.SmokeChecks.Select(s => s.Url).Concat(env.HealthUrls).Distinct().ToList();
                    return new StepPlan("smoke", "HTTP smoke checks", false, $"Verify {urls.Count} HTTP endpoints", [.. urls.Select(u => $"GET {u}")]);
                },
                async (ctx, token) =>
                {
                    foreach (var check in env.SmokeChecks)
                    {
                        var res = await _httpProbe.ProbeAsync(check.Url, check.ExpectedStatus, check.ExpectedBodyContains, TimeSpan.FromSeconds(check.TimeoutSeconds), token).ConfigureAwait(false);
                        await ctx.EmitLineAsync("smoke", $"GET {check.Url} -> HTTP {res.StatusCode} ({res.LatencyMs}ms)", !res.Success, token).ConfigureAwait(false);
                        if (!res.Success)
                        {
                            return StepResult.Fail("smoke", $"Smoke check failed for {check.Url}: {res.Error}");
                        }
                    }

                    foreach (var url in env.HealthUrls)
                    {
                        var res = await _httpProbe.ProbeAsync(url, 200, null, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                        await ctx.EmitLineAsync("smoke", $"GET {url} -> HTTP {res.StatusCode} ({res.LatencyMs}ms)", !res.Success, token).ConfigureAwait(false);
                        if (!res.Success)
                        {
                            return StepResult.Fail("smoke", $"Health URL failed for {url}: {res.Error}");
                        }
                    }

                    return StepResult.Ok("smoke", "All smoke/health checks passed.");
                }));
        }

        // 7. Custom app steps
        foreach (var custom in app.CustomSteps)
        {
            steps.Add(new ActionStep($"custom:{custom.Id}", custom.Name, custom.Mutating, TimeSpan.FromSeconds(Math.Max(10, custom.TimeoutSeconds)),
                _ => new StepPlan($"custom:{custom.Id}", custom.Name, custom.Mutating, $"Custom step ({custom.Phase})", [custom.Command]),
                async (ctx, token) =>
                {
                    var res = await ctx.Ssh.RunAsync(new RemoteCommand
                    {
                        RawScript = custom.Command,
                        WorkingDirectory = env.DeployPath,
                        Timeout = TimeSpan.FromSeconds(Math.Max(10, custom.TimeoutSeconds))
                    }, ctx.CreateStepProgress($"custom:{custom.Id}"), token).ConfigureAwait(false);
                    return res.Succeeded ? StepResult.Ok($"custom:{custom.Id}", "Completed.") : StepResult.Fail($"custom:{custom.Id}", res.StdErr);
                }));
        }

        // 8. Record release.json + prune
        steps.Add(new ActionStep("record-release", "Record release metadata & prune", true, TimeSpan.FromMinutes(2),
            _ => new StepPlan("record-release", "Record release metadata & prune", true, $"Write {PosixShell.GetReleasePath(env.DeployPath)} and prune old images", ["write .localee/release.json", "docker image prune -f"]),
            async (ctx, token) =>
            {
                var live = ctx.Bag.TryGetValue("liveContainers", out var obj) && obj is IReadOnlyList<ContainerStatus> list
                    ? list
                    : await _compose.GetStatusAsync(ctx.Ssh, ctx.Environment, token).ConfigureAwait(false);

                var digests = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in live)
                {
                    if (!string.IsNullOrWhiteSpace(c.Service) && !string.IsNullOrWhiteSpace(c.ImageDigest))
                    {
                        digests[c.Service] = c.ImageDigest;
                    }
                }

                var configHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                await HashIfExistsAsync(ctx.Ssh, PosixShell.CombineUnixPath(env.DeployPath, env.EnvFile), env.EnvFile, configHashes, token).ConfigureAwait(false);
                await HashIfExistsAsync(ctx.Ssh, PosixShell.CombineUnixPath(env.DeployPath, env.ComposeFile), "compose", configHashes, token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(env.NginxSitePath))
                {
                    await HashIfExistsAsync(ctx.Ssh, env.NginxSitePath, "nginx", configHashes, token).ConfigureAwait(false);
                }

                var record = new ReleaseRecord
                {
                    Tag = targetTag,
                    Digests = digests,
                    DeployedAtUtc = DateTimeOffset.UtcNow,
                    RunId = ctx.Run.RunId,
                    OperatorHost = Environment.MachineName,
                    ConfigHashes = configHashes
                };

                var releaseJson = JsonSerializer.Serialize(record, StoreJson.Indented);
                await ctx.Ssh.WriteFileAtomicAsync(
                    PosixShell.GetReleasePath(env.DeployPath),
                    Encoding.UTF8.GetBytes(releaseJson),
                    0x1A4,
                    createRemoteBackup: false,
                    token).ConfigureAwait(false);

                if (env.CurrentRelease is not null)
                {
                    env.ReleaseHistory.Insert(0, env.CurrentRelease);
                    if (env.ReleaseHistory.Count > 30)
                    {
                        env.ReleaseHistory.RemoveAt(env.ReleaseHistory.Count - 1);
                    }
                }

                env.CurrentRelease = record;
                await _workspaceStore.SaveAsync(workspace, ctx.Redactor, token).ConfigureAwait(false);
                await _compose.PruneImagesAsync(ctx.Ssh, token).ConfigureAwait(false);

                return StepResult.Ok("record-release", $"Recorded release '{targetTag}'.");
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

        var runner = new PipelineRunner(_lockManager);
        var result = await runner.RunAsync(new PipelineDefinition { ActionName = "deploy", Steps = steps }, ctxObj, ct).ConfigureAwait(false);

        await _runStore.SaveRunHeaderAsync(result.Run, ct).ConfigureAwait(false);
        await _runStore.AppendAuditAsync(new AuditEntry
        {
            Action = mode == ExecutionMode.DryRun ? "DeployDryRun" : "Deploy",
            AppId = env.AppId,
            EnvironmentId = env.Id,
            ServerId = env.ServerId,
            RunId = result.Run.RunId,
            Success = result.Succeeded,
            Details = $"Deploy tag '{targetTag}' ({mode}): {result.Run.Summary}"
        }, ct).ConfigureAwait(false);

        return result;
    }

    public async Task<PipelineResult> RollbackAsync(
        Workspace workspace,
        EnvironmentDefinition env,
        string targetTag = null,
        string configSnapshotId = null,
        ExecutionMode mode = ExecutionMode.Execute,
        IRunEventSink liveSink = null,
        CancellationToken ct = default)
    {
        var server = workspace.FindServer(env.ServerId)
            ?? throw new InvalidOperationException($"Server '{env.ServerId}' not found.");
        var session = await _sshExecutor.GetSessionAsync(workspace, server, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(configSnapshotId))
        {
            await _configManager.RollbackRemoteFileAsync(session, env, configSnapshotId, mode == ExecutionMode.DryRun, ct).ConfigureAwait(false);
        }

        var rollbackTag = targetTag;
        if (string.IsNullOrWhiteSpace(rollbackTag))
        {
            rollbackTag = env.ReleaseHistory.FirstOrDefault()?.Tag;
        }

        if (string.IsNullOrWhiteSpace(rollbackTag))
        {
            throw new InvalidOperationException($"No previous release tag found in history for '{env.Id}'. Specify targetTag explicitly.");
        }

        return await DeployAsync(workspace, env, rollbackTag, mode, skipBackup: true, liveSink: liveSink, ct: ct).ConfigureAwait(false);
    }

    public async Task<(CrossEnvDiffReport ConfigDiff, ReleaseNotesDiff ReleaseNotes, PipelineResult Result)> PromoteAsync(
        Workspace workspace,
        EnvironmentDefinition sourceEnv,
        EnvironmentDefinition targetEnv,
        ExecutionMode mode,
        IRunEventSink liveSink = null,
        CancellationToken ct = default)
    {
        var diff = CrossEnvDiffAnalyzer.Compare(sourceEnv, targetEnv);
        var targetTag = sourceEnv.CurrentRelease?.Tag;
        if (string.IsNullOrWhiteSpace(targetTag))
        {
            throw new InvalidOperationException($"Source environment '{sourceEnv.Id}' has no recorded CurrentRelease to promote.");
        }

        ReleaseNotesDiff notes = null;
        var app = workspace.FindApp(targetEnv.AppId);
        if (app is not null && !string.IsNullOrWhiteSpace(app.GitHubRepo) && !string.IsNullOrWhiteSpace(targetEnv.CurrentRelease?.Tag))
        {
            var ghToken = await ResolveFirstAvailableSecretValueAsync(
                [
                    "global/GITHUB_TOKEN",
                    app.GitHubTokenSecretRef,
                    app.GhcrTokenSecretRef,
                    targetEnv.GitHubTokenSecretRef,
                    targetEnv.GhcrTokenSecretRef,
                    "global/GHCR_PAT"
                ],
                ct).ConfigureAwait(false);
            notes = await _releaseNotes.CompareAsync(app.GitHubRepo, targetEnv.CurrentRelease.Tag, targetTag, ghToken, ct).ConfigureAwait(false);
        }

        var result = await DeployAsync(workspace, targetEnv, targetTag, mode, skipBackup: false, liveSink: liveSink, ct: ct).ConfigureAwait(false);
        return (diff, notes, result);
    }

    private async Task<string> RenderEnvFileAsync(EnvironmentDefinition env, CancellationToken ct)
    {
        var doc = new DotEnvDocument();
        foreach (var pair in env.Settings.EnvVars)
        {
            var value = pair.Value ?? string.Empty;
            foreach (var id in SecretReferences.ExtractAllIds(value))
            {
                var secret = await _vault.GetSecretAsync(id, false, ct).ConfigureAwait(false);
                if (secret is not null)
                {
                    _redactor.RegisterSecret(id, secret);
                    value = value.Replace(SecretReferences.Format(id), secret, StringComparison.Ordinal);
                }
            }

            doc.Set(pair.Key, value);
        }

        return doc.Render();
    }

    private static (string FileName, string Content)? FindLocalComposeFile(Workspace workspace, AppDefinition app, EnvironmentDefinition env)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(app.LocalRepoPath) && Directory.Exists(app.LocalRepoPath))
        {
            roots.Add(app.LocalRepoPath);
        }
        else
        {
            var localRoot = workspace.Apps
                .Where(a => !string.IsNullOrWhiteSpace(a.LocalRepoPath))
                .Select(a => Path.GetDirectoryName(a.LocalRepoPath))
                .FirstOrDefault(dir => !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir));
            if (!string.IsNullOrWhiteSpace(localRoot))
            {
                var repoNames = new[] { app.Id, app.GitHubRepo?.Trim().Trim('/').Split('/').LastOrDefault() };
                foreach (var name in repoNames.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var candidate = Path.Combine(localRoot, name);
                    if (Directory.Exists(candidate))
                    {
                        roots.Add(candidate);
                        break;
                    }
                }
            }
        }

        var names = new[]
        {
            env.ComposeFile,
            "docker-compose.yml",
            "docker-compose.yaml",
            "docker-compose.example.yml",
            "docker-compose.example.yaml",
            "compose.yml",
            "compose.yaml"
        };
        foreach (var root in roots)
        {
            foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var path = Path.Combine(root, name);
                if (File.Exists(path))
                {
                    return (name, File.ReadAllText(path));
                }
            }
        }

        return null;
    }

    private async Task<string> ResolveSecretRefAsync(string secretRef, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(secretRef) || !_vault.IsUnlocked)
        {
            return null;
        }

        var id = SecretReferences.TryExtractSingleId(secretRef, out var extracted) ? extracted : secretRef;
        return await _vault.GetSecretAsync(id, false, ct).ConfigureAwait(false);
    }

    private async Task<string> FindFirstAvailableSecretRefAsync(IEnumerable<string> candidates, CancellationToken ct)
    {
        if (!_vault.IsUnlocked)
        {
            return null;
        }

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var id = SecretReferences.TryExtractSingleId(candidate, out var extracted) ? extracted : candidate;
            if (await _vault.ExistsAsync(id, ct).ConfigureAwait(false))
            {
                return candidate;
            }
        }

        return null;
    }

    private async Task<string> ResolveFirstAvailableSecretValueAsync(IEnumerable<string> candidates, CancellationToken ct)
    {
        var reference = await FindFirstAvailableSecretRefAsync(candidates, ct).ConfigureAwait(false);
        return reference is null ? null : await ResolveSecretRefAsync(reference, ct).ConfigureAwait(false);
    }

    private static async Task HashIfExistsAsync(
        ISshSession session,
        string remotePath,
        string key,
        Dictionary<string, string> hashes,
        CancellationToken ct)
    {
        if (await session.FileExistsAsync(remotePath, ct).ConfigureAwait(false))
        {
            var bytes = await session.ReadFileAsync(remotePath, ct).ConfigureAwait(false);
            hashes[key] = DotEnvDocument.ComputeSha256(Encoding.UTF8.GetString(bytes));
        }
    }

    public static string ResolveMigratorService(EnvironmentDefinition env)
    {
        if (!string.IsNullOrWhiteSpace(env.MigratorService))
        {
            return env.MigratorService.Trim();
        }

        return env.Images.ContainsKey("migrator") ? "migrator" : null;
    }

    private static List<string> BuildMigratorRunArgs(EnvironmentDefinition env, string migratorService)
    {
        var args = DockerComposeExecutor.BuildComposeBaseArgs(env);
        args.Add("run");
        args.Add("--rm");
        args.Add("-T");
        args.Add(migratorService);
        return args;
    }

    public static Dictionary<string, string> BuildImageEnvironment(EnvironmentDefinition env, string targetTag)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["IMAGE_TAG"] = targetTag,
            ["RELEASE_TAG"] = targetTag
        };

        foreach (var (service, repo) in env.Images)
        {
            if (string.IsNullOrWhiteSpace(repo))
            {
                continue;
            }

            var key = ServiceToImageEnvKey(service);
            if (key is null)
            {
                continue;
            }

            map[key] = BuildImageRef(repo, targetTag);
        }

        return map;
    }

    public static string ServiceToImageEnvKey(string service)
    {
        var trimmed = service.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        var normalized = trimmed.ToUpperInvariant().Replace('-', '_').Replace('.', '_');
        return normalized + "_IMAGE";
    }

    public static string BuildImageRef(string repo, string tag)
    {
        var trimmed = repo.Trim();
        if (trimmed.Contains('@'))
        {
            return trimmed;
        }

        var lastSlash = trimmed.LastIndexOf('/');
        var lastSegment = lastSlash >= 0 ? trimmed[(lastSlash + 1)..] : trimmed;
        if (lastSegment.Contains(':'))
        {
            return trimmed;
        }

        return trimmed + ":" + tag;
    }

    private static long ParseAvailableMbFromDf(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return -1;
        }

        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var last = lines[^1];
        var cols = last.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (cols.Length >= 4 && long.TryParse(cols[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb))
        {
            return mb;
        }

        return -1;
    }

    internal sealed class ActionStep : IPipelineStep
    {
        private readonly Func<PipelineContext, StepPlan> _describe;
        private readonly Func<PipelineContext, CancellationToken, Task<StepResult>> _execute;
        private readonly Func<PipelineContext, CancellationToken, Task<StepResult>> _compensate;

        public string Id { get; }
        public string Name { get; }
        public bool IsMutating { get; }
        public TimeSpan Timeout { get; }

        public ActionStep(
            string id,
            string name,
            bool isMutating,
            TimeSpan timeout,
            Func<PipelineContext, StepPlan> describe,
            Func<PipelineContext, CancellationToken, Task<StepResult>> execute,
            Func<PipelineContext, CancellationToken, Task<StepResult>> compensate = null)
        {
            Id = id;
            Name = name;
            IsMutating = isMutating;
            Timeout = timeout;
            _describe = describe;
            _execute = execute;
            _compensate = compensate;
        }

        public Task<StepPlan> DescribeAsync(PipelineContext ctx, CancellationToken ct) => Task.FromResult(_describe(ctx));
        public Task<StepResult> ExecuteAsync(PipelineContext ctx, CancellationToken ct) => _execute(ctx, ct);
        public Task<StepResult> CompensateAsync(PipelineContext ctx, CancellationToken ct) =>
            _compensate is not null ? _compensate(ctx, ct) : Task.FromResult<StepResult>(null);
    }
}
