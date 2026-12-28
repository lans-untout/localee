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
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;

namespace Localee.Store;

public sealed class JsonlRunStore : IRunStore
{
    private readonly LocaleePaths _paths;
    private readonly IRedactor _redactor;

    public JsonlRunStore(LocaleePaths paths, IRedactor redactor = null)
    {
        _paths = paths;
        _redactor = redactor;
    }

    public async Task SaveRunHeaderAsync(RunRecord run, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        _paths.EnsureDirectories();
        var file = GetRunFilePath(run.RunId, run.StartedAtUtc);
        var dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var safeRun = new RunRecord
        {
            RunId = run.RunId,
            Action = run.Action,
            AppId = run.AppId,
            EnvironmentId = run.EnvironmentId,
            ServerId = run.ServerId,
            DryRun = run.DryRun,
            ActorUser = run.ActorUser,
            ActorHost = run.ActorHost,
            StartedAtUtc = run.StartedAtUtc,
            FinishedAtUtc = run.FinishedAtUtc,
            Status = run.Status,
            ErrorCategory = run.ErrorCategory,
            Summary = _redactor is not null ? _redactor.Redact(run.Summary) : run.Summary,
            RollbackHint = _redactor is not null ? _redactor.Redact(run.RollbackHint) : run.RollbackHint,
            TargetTag = run.TargetTag,
            PreviousTag = run.PreviousTag
        };

        var line = JsonSerializer.Serialize(new JsonlLine { Type = "run", Run = safeRun }, StoreJson.Compact) + "\n";
        using (CrossProcessLock.Acquire(_paths.RootDirectory, $"run-{run.RunId}"))
        {
            await File.AppendAllTextAsync(file, line, Encoding.UTF8, ct).ConfigureAwait(false);
        }
    }

    public async Task AppendEventAsync(RunEvent runEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runEvent);
        _paths.EnsureDirectories();
        var existing = FindRunFile(runEvent.RunId);
        var file = existing ?? GetRunFilePath(runEvent.RunId, runEvent.TimestampUtc);
        var dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var safeEvent = new RunEvent
        {
            TimestampUtc = runEvent.TimestampUtc,
            RunId = runEvent.RunId,
            Kind = runEvent.Kind,
            StepId = runEvent.StepId,
            StepName = runEvent.StepName,
            IsStdErr = runEvent.IsStdErr,
            Message = _redactor is not null ? _redactor.Redact(runEvent.Message) : runEvent.Message,
            ExitCode = runEvent.ExitCode,
            Status = runEvent.Status
        };

        var line = JsonSerializer.Serialize(new JsonlLine { Type = "event", Event = safeEvent }, StoreJson.Compact) + "\n";
        using (CrossProcessLock.Acquire(_paths.RootDirectory, $"run-{runEvent.RunId}"))
        {
            await File.AppendAllTextAsync(file, line, Encoding.UTF8, ct).ConfigureAwait(false);
        }
    }

    public async Task AppendAuditAsync(AuditEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _paths.EnsureDirectories();
        var safeEntry = new AuditEntry
        {
            Id = entry.Id,
            TimestampUtc = entry.TimestampUtc,
            Action = entry.Action,
            ActorUser = entry.ActorUser,
            ActorHost = entry.ActorHost,
            AppId = entry.AppId,
            EnvironmentId = entry.EnvironmentId,
            ServerId = entry.ServerId,
            RunId = entry.RunId,
            Success = entry.Success,
            Details = _redactor is not null ? _redactor.Redact(entry.Details) : entry.Details
        };

        var line = JsonSerializer.Serialize(safeEntry, StoreJson.Compact) + "\n";
        using (CrossProcessLock.Acquire(_paths.RootDirectory, "audit"))
        {
            await File.AppendAllTextAsync(_paths.AuditPath, line, Encoding.UTF8, ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<RunRecord>> ListRunsAsync(int limit = 100, string environmentId = null, CancellationToken ct = default)
    {
        _paths.EnsureDirectories();
        var files = Directory.GetFiles(_paths.RunsDirectory, "*.jsonl", SearchOption.AllDirectories)
            .Where(f => !string.Equals(Path.GetFileName(f), "audit.jsonl", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc);

        var runs = new List<RunRecord>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            RunRecord latest = null;
            var lines = await File.ReadAllLinesAsync(file, ct).ConfigureAwait(false);
            foreach (var raw in lines)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                try
                {
                    var item = JsonSerializer.Deserialize<JsonlLine>(raw, StoreJson.Compact);
                    if (item is not null && item.Type == "run" && item.Run is not null)
                    {
                        latest = item.Run;
                    }
                }
                catch
                {
                    // Skip malformed line
                }
            }

            if (latest is null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(environmentId) &&
                !string.Equals(latest.EnvironmentId, environmentId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            runs.Add(latest);
            if (runs.Count >= limit)
            {
                break;
            }
        }

        return [.. runs.OrderByDescending(r => r.StartedAtUtc)];
    }

    public async Task<IReadOnlyList<RunEvent>> ReadRunEventsAsync(string runId, CancellationToken ct = default)
    {
        var file = FindRunFile(runId);
        if (file is null || !File.Exists(file))
        {
            return [];
        }

        var events = new List<RunEvent>();
        var lines = await File.ReadAllLinesAsync(file, ct).ConfigureAwait(false);
        foreach (var raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            try
            {
                var item = JsonSerializer.Deserialize<JsonlLine>(raw, StoreJson.Compact);
                if (item is not null && item.Type == "event" && item.Event is not null)
                {
                    events.Add(item.Event);
                }
            }
            catch
            {
                // Skip malformed line
            }
        }

        return events;
    }

    public async Task<IReadOnlyList<AuditEntry>> ListAuditAsync(int limit = 200, CancellationToken ct = default)
    {
        if (!File.Exists(_paths.AuditPath))
        {
            return [];
        }

        var entries = new List<AuditEntry>();
        var lines = await File.ReadAllLinesAsync(_paths.AuditPath, ct).ConfigureAwait(false);
        foreach (var raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            try
            {
                var item = JsonSerializer.Deserialize<AuditEntry>(raw, StoreJson.Compact);
                if (item is not null)
                {
                    entries.Add(item);
                }
            }
            catch
            {
                // Skip malformed line
            }
        }

        return [.. entries.OrderByDescending(e => e.TimestampUtc).Take(limit)];
    }

    public async Task ExportRunReportAsync(string runId, string outputFilePath, CancellationToken ct = default)
    {
        var runs = await ListRunsAsync(500, null, ct).ConfigureAwait(false);
        var run = runs.FirstOrDefault(r => string.Equals(r.RunId, runId, StringComparison.OrdinalIgnoreCase));
        var events = await ReadRunEventsAsync(runId, ct).ConfigureAwait(false);

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"# Localee Run Report: {runId}");
        if (run is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Action: {run.Action}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Environment: {run.EnvironmentId}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Status: {run.Status} (DryRun: {run.DryRun})");
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Operator: {run.ActorUser}@{run.ActorHost}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Started: {run.StartedAtUtc:u}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Finished: {run.FinishedAtUtc:u}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Summary: {run.Summary}");
        }

        sb.AppendLine();
        sb.AppendLine("## Timeline");
        foreach (var ev in events)
        {
            var stream = ev.IsStdErr ? "ERR" : "OUT";
            sb.AppendLine(CultureInfo.InvariantCulture, $"[{ev.TimestampUtc:HH:mm:ss}] [{ev.Kind}/{stream}] {ev.StepId}: {ev.Message}");
        }

        await AtomicFileStore.WriteAllTextAtomicAsync(outputFilePath, sb.ToString(), ct).ConfigureAwait(false);
    }

    public async Task ExportAuditLogAsync(string outputFilePath, CancellationToken ct = default)
    {
        var entries = await ListAuditAsync(5000, ct).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(entries, StoreJson.Indented);
        await AtomicFileStore.WriteAllTextAtomicAsync(outputFilePath, json, ct).ConfigureAwait(false);
    }

    private string GetRunFilePath(string runId, DateTimeOffset ts)
    {
        var month = ts.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        return Path.Combine(_paths.RunsDirectory, month, $"{runId}.jsonl");
    }

    private string FindRunFile(string runId)
    {
        if (!Directory.Exists(_paths.RunsDirectory))
        {
            return null;
        }

        var files = Directory.GetFiles(_paths.RunsDirectory, $"{runId}.jsonl", SearchOption.AllDirectories);
        return files.FirstOrDefault();
    }

    private sealed class JsonlLine
    {
        public string Type { get; set; } = string.Empty;
        public RunRecord Run { get; set; }
        public RunEvent Event { get; set; }
    }
}

public sealed class StoreRunEventSink : IRunEventSink
{
    private readonly IRunStore _store;

    public StoreRunEventSink(IRunStore store)
    {
        _store = store;
    }

    public Task EmitAsync(RunEvent runEvent, CancellationToken ct = default)
    {
        return _store.AppendEventAsync(runEvent, ct);
    }
}
