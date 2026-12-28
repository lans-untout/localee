using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Core.Shell;
using Localee.Core.Templates;
using Xunit;

namespace Localee.Core.Tests;

public sealed class PipelineAndShellTests
{
    [Fact]
    public void PosixShellSafelyQuotesSpecialCharacters()
    {
        Assert.Equal("simple-arg_1.0", PosixShell.Quote("simple-arg_1.0"));
        Assert.Equal("'hello world'", PosixShell.Quote("hello world"));
        Assert.Equal("'it'\"'\"'s $HOME'", PosixShell.Quote("it's $HOME"));
        Assert.Equal("/mnt/untout/app/.localee.lock", PosixShell.GetLockPath("/mnt/untout/app/"));
        Assert.Equal("kissidougou-prod", PosixShell.SanitizeUnitToken("kissidougou@prod"));
    }

    [Fact]
    public void TemplatesRenderNginxMaintenanceAndSystemdWithoutSecrets()
    {
        var maint = BuiltInTemplates.RenderMaintenanceSnippet(true, ["1.2.3.4"], "$remote_addr");
        Assert.Contains("return 503", maint);
        Assert.Contains("1.2.3.4", maint);

        var env = new EnvironmentDefinition
        {
            Id = "kissidougou@prod",
            DeployPath = "/mnt/untout/kissidougou",
            BackupPolicy = new BackupPolicy { Databases = ["kissidougou_app"], KeepDays = 14 }
        };
        var (svc, timer, baseName) = BuiltInTemplates.RenderBackupSystemdUnits(env);
        Assert.Equal("localee-backup-kissidougou-prod", baseName);
        Assert.Contains("pg_dump", svc);
        Assert.Contains("OnCalendar=", timer);
        Assert.DoesNotContain("PASSWORD", svc);
    }

    [Fact]
    public async Task PipelineRunnerSupportsDryRunExecuteCompensateAndLockRelease()
    {
        var fakeLock = new FakeLockManager();
        var runner = new PipelineRunner(fakeLock);
        var sink = new InMemoryRunEventSink();
        var redactor = new SecretRedactor();
        redactor.RegisterSecret("DB_PASS", "SuperSecret12345");

        var compensated = false;
        var steps = new IPipelineStep[]
        {
            new DelegateStep("s1", "First Step", true,
                (_, _) => Task.FromResult(StepResult.Ok("s1", "done with SuperSecret12345")),
                (_, _) => { compensated = true; return Task.FromResult<StepResult?>(StepResult.Ok("s1", "rolled back")); }),
            new DelegateStep("s2", "Failing Step", true,
                (_, _) => Task.FromResult(StepResult.Fail("s2", "boom SuperSecret12345")))
        };

        var def = new PipelineDefinition { ActionName = "deploy", Steps = steps };

        // 1. Dry-run should NOT acquire lock and should redact plans
        var dryCtx = CreateContext(ExecutionMode.DryRun, redactor, sink);
        var dryRes = await runner.RunAsync(def, dryCtx, TestContext.Current.CancellationToken);
        Assert.True(dryRes.Succeeded);
        Assert.Equal(0, fakeLock.AcquireCount);
        Assert.All(sink.Events, e => Assert.DoesNotContain("SuperSecret12345", e.Message));

        // 2. Execute should acquire & release lock, fail at s2, run compensation on s1, and redact logs
        var execSink = new InMemoryRunEventSink();
        var execCtx = CreateContext(ExecutionMode.Execute, redactor, execSink);
        var execRes = await runner.RunAsync(def, execCtx, TestContext.Current.CancellationToken);

        Assert.False(execRes.Succeeded);
        Assert.Equal(RunStatus.Failed, execRes.Run.Status);
        Assert.True(compensated);
        Assert.Equal(1, fakeLock.AcquireCount);
        Assert.Equal(1, fakeLock.ReleaseCount);
        Assert.DoesNotContain("SuperSecret12345", execRes.Run.Summary);
        Assert.All(execSink.Events, e => Assert.DoesNotContain("SuperSecret12345", e.Message));
    }

    private static PipelineContext CreateContext(ExecutionMode mode, IRedactor redactor, IRunEventSink sink) => new()
    {
        Run = new RunRecord { EnvironmentId = "app@prod" },
        Workspace = new Workspace(),
        App = new AppDefinition { Id = "app" },
        Environment = new EnvironmentDefinition { Id = "app@prod", DeployPath = "/srv/app" },
        Server = new ServerDefinition { Id = "srv-1", Host = "127.0.0.1" },
        Mode = mode,
        Ssh = new StubSshSession(),
        Vault = new StubVault(),
        Redactor = redactor,
        Events = sink
    };

    private sealed class DelegateStep(
        string id,
        string name,
        bool mutating,
        Func<PipelineContext, CancellationToken, Task<StepResult>> exec,
        Func<PipelineContext, CancellationToken, Task<StepResult?>>? compensate = null) : IPipelineStep
    {
        public string Id => id;
        public string Name => name;
        public TimeSpan Timeout => TimeSpan.FromSeconds(5);
        public bool IsMutating => mutating;
        public Task<StepPlan> DescribeAsync(PipelineContext ctx, CancellationToken ct) =>
            Task.FromResult(new StepPlan(id, name, mutating, $"Run {name} with SuperSecret12345", ["echo SuperSecret12345"]));
        public Task<StepResult> ExecuteAsync(PipelineContext ctx, CancellationToken ct) => exec(ctx, ct);
        public Task<StepResult?> CompensateAsync(PipelineContext ctx, CancellationToken ct) =>
            compensate is null ? Task.FromResult<StepResult?>(null) : compensate(ctx, ct);
    }

    private sealed class FakeLockManager : IRemoteLockManager
    {
        public int AcquireCount { get; private set; }
        public int ReleaseCount { get; private set; }

        public Task<IAsyncDisposable> AcquireAsync(ISshSession session, EnvironmentDefinition env, string runId, TimeSpan ttl, CancellationToken ct = default)
        {
            AcquireCount++;
            return Task.FromResult<IAsyncDisposable>(new Handle(() => ReleaseCount++));
        }

        public Task<RemoteLockInfo?> InspectAsync(ISshSession session, EnvironmentDefinition env, CancellationToken ct = default) =>
            Task.FromResult<RemoteLockInfo?>(null);

        public Task ForceUnlockAsync(ISshSession session, EnvironmentDefinition env, string reason, CancellationToken ct = default) =>
            Task.CompletedTask;

        private sealed class Handle(Action onDispose) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() { onDispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class StubSshSession : ISshSession
    {
        public ServerDefinition Server { get; } = new() { Id = "stub" };
        public Task<CommandResult> RunAsync(RemoteCommand command, IProgress<OutputLine>? output = null, CancellationToken ct = default) =>
            Task.FromResult(new CommandResult { ExitCode = 0 });
        public Task<byte[]> ReadFileAsync(string remotePath, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task<bool> FileExistsAsync(string remotePath, CancellationToken ct = default) => Task.FromResult(false);
        public Task WriteFileAtomicAsync(string remotePath, ReadOnlyMemory<byte> content, int unixModeOctal = 420, bool createRemoteBackup = true, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IAsyncDisposable> OpenLocalForwardAsync(int localPort, string remoteHost, int remotePort, CancellationToken ct = default) => Task.FromResult<IAsyncDisposable>(new EmptyDisposable());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        private sealed class EmptyDisposable : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }

    private sealed class StubVault : ISecretVault
    {
        public bool IsUnlocked => true;
        public VaultMode Mode => VaultMode.DpapiOnly;
        public Task InitializeAsync(VaultMode mode, string? masterPassword = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> UnlockAsync(string? masterPassword = null, CancellationToken ct = default) => Task.FromResult(true);
        public void Lock() { }
        public Task SetSecretAsync(string secretId, string plaintext, SecretMetadata? metadata = null, string? versionNote = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string?> GetSecretAsync(string secretId, bool recordRevealAudit = false, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<bool> DeleteSecretAsync(string secretId, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> ExistsAsync(string secretId, CancellationToken ct = default) => Task.FromResult(false);
        public Task<IReadOnlyList<SecretMetadata>> ListMetadataAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SecretMetadata>>([]);
        public Task<IReadOnlyDictionary<string, string>> ExportAllPlaintextAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
        public Task ChangeMasterPasswordAsync(string? currentPassword, string? newPassword, CancellationToken ct = default) => Task.CompletedTask;
        public Task PopulateRedactorAsync(IRedactor redactor, CancellationToken ct = default) => Task.CompletedTask;
    }
}
