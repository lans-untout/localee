using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Security;

namespace Localee.Core.Pipeline;

public enum ExecutionMode
{
    DryRun,
    Execute
}

public sealed record OutputLine(DateTimeOffset TimestampUtc, string Text, bool IsStdErr = false);

public sealed class RemoteCommand
{
    public string Executable { get; init; } = string.Empty;
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public string WorkingDirectory { get; init; }
    public string RawScript { get; init; } // Used only for controlled, non-secret bash scripts
    public byte[] StdinBytes { get; init; }
    public IReadOnlyDictionary<string, string> TempEnvSecrets { get; init; }
    public bool RequirePrivilege { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);
}

public sealed class CommandResult
{
    public int ExitCode { get; init; }
    public string StdOut { get; init; } = string.Empty;
    public string StdErr { get; init; } = string.Empty;
    public TimeSpan Duration { get; init; }
    public bool Succeeded => ExitCode == 0;
}

public sealed record StepPlan(string StepId, string Name, bool IsMutating, string Description, IReadOnlyList<string> PlannedCommands);

public sealed class StepResult
{
    public string StepId { get; init; } = string.Empty;
    public RunStatus Status { get; init; } = RunStatus.Succeeded;
    public string Message { get; init; } = string.Empty;
    public ErrorCategory ErrorCategory { get; init; } = ErrorCategory.None;
    public bool Skipped { get; init; }
    public TimeSpan Duration { get; init; }

    public static StepResult Ok(string stepId, string message = "OK", TimeSpan? duration = null) =>
        new() { StepId = stepId, Status = RunStatus.Succeeded, Message = message, Duration = duration ?? TimeSpan.Zero };

    public static StepResult Skip(string stepId, string reason) =>
        new() { StepId = stepId, Status = RunStatus.Succeeded, Skipped = true, Message = reason };

    public static StepResult Fail(string stepId, string message, ErrorCategory category = ErrorCategory.RemoteExitCode, TimeSpan? duration = null) =>
        new() { StepId = stepId, Status = RunStatus.Failed, Message = message, ErrorCategory = category, Duration = duration ?? TimeSpan.Zero };
}

public interface IRunEventSink
{
    Task EmitAsync(RunEvent runEvent, CancellationToken ct = default);
}

public sealed class CompositeRunEventSink(params IRunEventSink[] sinks) : IRunEventSink
{
    public async Task EmitAsync(RunEvent runEvent, CancellationToken ct = default)
    {
        foreach (var sink in sinks)
        {
            await sink.EmitAsync(runEvent, ct).ConfigureAwait(false);
        }
    }
}

public sealed class InMemoryRunEventSink : IRunEventSink
{
    private readonly Lock _lock = new();
    private readonly List<RunEvent> _events = [];

    public IReadOnlyList<RunEvent> Events
    {
        get { lock (_lock)
            {
                return [.. _events];
            }
        }
    }

    public Task EmitAsync(RunEvent runEvent, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _events.Add(runEvent);
        }

        return Task.CompletedTask;
    }
}

public sealed class PipelineContext
{
    public required RunRecord Run { get; init; }
    public required Workspace Workspace { get; init; }
    public required AppDefinition App { get; init; }
    public required EnvironmentDefinition Environment { get; init; }
    public required ServerDefinition Server { get; init; }
    public required ExecutionMode Mode { get; init; }
    public required ISshSession Ssh { get; init; }
    public required ISecretVault Vault { get; init; }
    public required IRedactor Redactor { get; init; }
    public required IRunEventSink Events { get; init; }
    public bool ResumeMode { get; init; }
    public Dictionary<string, object> Bag { get; } = new(StringComparer.OrdinalIgnoreCase);

    public async Task EmitLineAsync(string stepId, string line, bool isStdErr = false, CancellationToken ct = default)
    {
        var safe = Redactor.Redact(line);
        await Events.EmitAsync(new RunEvent
        {
            RunId = Run.RunId,
            Kind = RunEventKind.OutputLine,
            StepId = stepId,
            IsStdErr = isStdErr,
            Message = safe
        }, ct).ConfigureAwait(false);
    }

    public IProgress<OutputLine> CreateStepProgress(string stepId) =>
        new Progress<OutputLine>(line =>
        {
            _ = EmitLineAsync(stepId, line.Text, line.IsStdErr);
        });
}

public interface IPipelineStep
{
    string Id { get; }
    string Name { get; }
    TimeSpan Timeout { get; }
    bool IsMutating { get; }
    bool ContinueOnError => false;
    Task<bool> CanResumeSkipAsync(PipelineContext ctx, CancellationToken ct) => Task.FromResult(false);
    Task<StepPlan> DescribeAsync(PipelineContext ctx, CancellationToken ct);
    Task<StepResult> ExecuteAsync(PipelineContext ctx, CancellationToken ct);
    Task<StepResult> CompensateAsync(PipelineContext ctx, CancellationToken ct) => Task.FromResult<StepResult>(null);
}

public sealed class PipelineDefinition
{
    public string ActionName { get; init; } = string.Empty;
    public IReadOnlyList<IPipelineStep> Steps { get; init; } = [];
    public bool AcquireRemoteLock { get; init; } = true;
}

public sealed class PipelineResult
{
    public required RunRecord Run { get; init; }
    public IReadOnlyList<StepPlan> Plans { get; init; } = [];
    public IReadOnlyList<StepResult> StepResults { get; init; } = [];
    public bool Succeeded => Run.Status == RunStatus.Succeeded;
}

public sealed class PipelineRunner
{
    private readonly IRemoteLockManager _lockManager;

    public PipelineRunner(IRemoteLockManager lockManager = null)
    {
        _lockManager = lockManager;
    }

    public async Task<PipelineResult> RunAsync(
        PipelineDefinition pipeline,
        PipelineContext ctx,
        CancellationToken ct = default)
    {
        ctx.Run.Action = pipeline.ActionName;
        ctx.Run.DryRun = ctx.Mode == ExecutionMode.DryRun;
        ctx.Run.Status = RunStatus.Running;
        ctx.Run.StartedAtUtc = DateTimeOffset.UtcNow;

        await ctx.Events.EmitAsync(new RunEvent
        {
            RunId = ctx.Run.RunId,
            Kind = RunEventKind.RunStarted,
            Message = ctx.Redactor.Redact($"{pipeline.ActionName} ({ctx.Mode}) on {ctx.Environment.Id}")
        }, ct).ConfigureAwait(false);

        var plans = new List<StepPlan>();
        var results = new List<StepResult>();
        var executedSteps = new Stack<IPipelineStep>();
        IAsyncDisposable remoteLock = null;

        try
        {
            foreach (var step in pipeline.Steps)
            {
                var plan = await step.DescribeAsync(ctx, ct).ConfigureAwait(false);
                var redactedPlan = plan with
                {
                    Description = ctx.Redactor.Redact(plan.Description),
                    PlannedCommands = [.. plan.PlannedCommands.Select(c => ctx.Redactor.Redact(c))]
                };
                plans.Add(redactedPlan);
            }

            if (ctx.Mode == ExecutionMode.DryRun)
            {
                foreach (var plan in plans)
                {
                    await ctx.EmitLineAsync(plan.StepId, $"[DRY-RUN] {plan.Name}: {plan.Description}", false, ct).ConfigureAwait(false);
                    foreach (var cmd in plan.PlannedCommands)
                    {
                        await ctx.EmitLineAsync(plan.StepId, $"  $ {cmd}", false, ct).ConfigureAwait(false);
                    }
                    results.Add(StepResult.Ok(plan.StepId, "Dry-run planned"));
                }

                ctx.Run.Status = RunStatus.Succeeded;
                ctx.Run.Summary = $"Dry-run completed ({plans.Count} steps planned).";
                return Finalize(ctx, plans, results);
            }

            var hasMutatingSteps = pipeline.Steps.Any(s => s.IsMutating);
            if (pipeline.AcquireRemoteLock && hasMutatingSteps && _lockManager is not null)
            {
                remoteLock = await _lockManager.AcquireAsync(ctx.Ssh, ctx.Environment, ctx.Run.RunId, TimeSpan.FromMinutes(15), ct)
                    .ConfigureAwait(false);
            }

            foreach (var step in pipeline.Steps)
            {
                ct.ThrowIfCancellationRequested();

                await ctx.Events.EmitAsync(new RunEvent
                {
                    RunId = ctx.Run.RunId,
                    Kind = RunEventKind.StepStarted,
                    StepId = step.Id,
                    StepName = step.Name,
                    Message = $"Starting {step.Name}"
                }, ct).ConfigureAwait(false);

                if (ctx.ResumeMode && await step.CanResumeSkipAsync(ctx, ct).ConfigureAwait(false))
                {
                    var skipped = StepResult.Skip(step.Id, "Already completed (resume skip)");
                    results.Add(skipped);
                    await ctx.Events.EmitAsync(new RunEvent
                    {
                        RunId = ctx.Run.RunId,
                        Kind = RunEventKind.StepCompleted,
                        StepId = step.Id,
                        StepName = step.Name,
                        Status = RunStatus.Succeeded,
                        Message = skipped.Message
                    }, ct).ConfigureAwait(false);
                    continue;
                }

                var sw = System.Diagnostics.Stopwatch.StartNew();
                StepResult stepResult;
                using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stepCts.CancelAfter(step.Timeout);

                try
                {
                    stepResult = await step.ExecuteAsync(ctx, stepCts.Token).ConfigureAwait(false);
                    if (stepResult.Duration == TimeSpan.Zero)
                    {
                        stepResult = new StepResult
                        {
                            StepId = stepResult.StepId,
                            Status = stepResult.Status,
                            Message = ctx.Redactor.Redact(stepResult.Message),
                            ErrorCategory = stepResult.ErrorCategory,
                            Skipped = stepResult.Skipped,
                            Duration = sw.Elapsed
                        };
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && stepCts.IsCancellationRequested)
                {
                    stepResult = StepResult.Fail(step.Id, $"Step '{step.Name}' timed out after {step.Timeout}.", ErrorCategory.Timeout, sw.Elapsed);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var safeMsg = ctx.Redactor.Redact(ex.Message);
                    stepResult = StepResult.Fail(step.Id, safeMsg, ClassifyException(ex), sw.Elapsed);
                }

                results.Add(stepResult);
                await ctx.Events.EmitAsync(new RunEvent
                {
                    RunId = ctx.Run.RunId,
                    Kind = RunEventKind.StepCompleted,
                    StepId = step.Id,
                    StepName = step.Name,
                    Status = stepResult.Status,
                    Message = ctx.Redactor.Redact(stepResult.Message)
                }, ct).ConfigureAwait(false);

                if (stepResult.Status == RunStatus.Succeeded)
                {
                    executedSteps.Push(step);
                }
                else if (!step.ContinueOnError)
                {
                    ctx.Run.Status = RunStatus.Failed;
                    ctx.Run.ErrorCategory = stepResult.ErrorCategory;
                    ctx.Run.Summary = $"Failed at step '{step.Name}': {ctx.Redactor.Redact(stepResult.Message)}";

                    while (executedSteps.Count > 0)
                    {
                        var completed = executedSteps.Pop();
                        var comp = await completed.CompensateAsync(ctx, CancellationToken.None).ConfigureAwait(false);
                        if (comp is not null)
                        {
                            await ctx.EmitLineAsync(completed.Id, $"[COMPENSATE] {comp.Message}", false, CancellationToken.None).ConfigureAwait(false);
                        }
                    }

                    return Finalize(ctx, plans, results);
                }
            }

            ctx.Run.Status = RunStatus.Succeeded;
            ctx.Run.Summary = $"{pipeline.ActionName} succeeded ({results.Count} steps).";
            return Finalize(ctx, plans, results);
        }
        catch (OperationCanceledException)
        {
            ctx.Run.Status = RunStatus.Cancelled;
            ctx.Run.ErrorCategory = ErrorCategory.Cancelled;
            ctx.Run.Summary = $"{pipeline.ActionName} cancelled by operator.";
            return Finalize(ctx, plans, results);
        }
        catch (Exception ex)
        {
            ctx.Run.Status = RunStatus.Failed;
            ctx.Run.ErrorCategory = ClassifyException(ex);
            ctx.Run.Summary = ctx.Redactor.Redact(ex.Message);
            return Finalize(ctx, plans, results);
        }
        finally
        {
            if (remoteLock is not null)
            {
                await remoteLock.DisposeAsync().ConfigureAwait(false);
            }

            ctx.Run.FinishedAtUtc = DateTimeOffset.UtcNow;
            await ctx.Events.EmitAsync(new RunEvent
            {
                RunId = ctx.Run.RunId,
                Kind = RunEventKind.RunFinished,
                Status = ctx.Run.Status,
                Message = ctx.Redactor.Redact(ctx.Run.Summary ?? ctx.Run.Status.ToString())
            }, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static PipelineResult Finalize(PipelineContext ctx, List<StepPlan> plans, List<StepResult> results)
    {
        ctx.Run.FinishedAtUtc = DateTimeOffset.UtcNow;
        return new PipelineResult
        {
            Run = ctx.Run,
            Plans = plans,
            StepResults = results
        };
    }

    public static ErrorCategory ClassifyException(Exception ex) => ex switch
    {
        HostKeyMismatchException or HostKeyUnpinnedException => ErrorCategory.HostKey,
        RemoteLockHeldException => ErrorCategory.LockContention,
        UnauthorizedAccessException => ErrorCategory.Auth,
        TimeoutException => ErrorCategory.Timeout,
        OperationCanceledException => ErrorCategory.Cancelled,
        InvalidOperationException when ex.Message.Contains("validation", StringComparison.OrdinalIgnoreCase) => ErrorCategory.Validation,
        System.Net.Sockets.SocketException => ErrorCategory.Network,
        _ => ErrorCategory.Unexpected
    };
}

public sealed class HostKeyUnpinnedException(string host, string algorithm, string fingerprint)
    : Exception($"SSH host key for '{host}' ({algorithm}) is not pinned. Observed fingerprint: {fingerprint}")
{
    public string Host { get; } = host;
    public string Algorithm { get; } = algorithm;
    public string Fingerprint { get; } = fingerprint;
}

public sealed class HostKeyMismatchException(string host, string expectedFingerprint, string actualFingerprint)
    : Exception($"SSH host key mismatch for '{host}'! Expected {expectedFingerprint}, got {actualFingerprint}.")
{
    public string Host { get; } = host;
    public string ExpectedFingerprint { get; } = expectedFingerprint;
    public string ActualFingerprint { get; } = actualFingerprint;
}

public sealed class RemoteLockHeldException(RemoteLockInfo lockInfo)
    : Exception($"Environment '{lockInfo.EnvironmentId}' is locked by {lockInfo.User}@{lockInfo.Host} (run {lockInfo.RunId}) since {lockInfo.AcquiredAtUtc:u}.")
{
    public RemoteLockInfo LockInfo { get; } = lockInfo;
}
