using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Localee.Core.Models;
using Localee.Core.Security;
using YamlDotNet.RepresentationModel;

namespace Localee.Core.Diff;

public sealed class DotEnvDocument
{
    public sealed record Entry(string RawLine, string Key, string Value);

    private readonly List<Entry> _entries = [];
    public IReadOnlyList<Entry> Entries => _entries;

    public static DotEnvDocument Parse(string content)
    {
        var doc = new DotEnvDocument();
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                doc._entries.Add(new Entry(line, null, null));
                continue;
            }

            var effective = trimmed.StartsWith("export ", StringComparison.Ordinal) ? trimmed[7..].TrimStart() : trimmed;
            var eqIdx = effective.IndexOf('=');
            if (eqIdx <= 0)
            {
                doc._entries.Add(new Entry(line, null, null));
                continue;
            }

            var key = effective[..eqIdx].Trim();
            var rawVal = effective[(eqIdx + 1)..].Trim();
            var val = Unquote(rawVal);
            doc._entries.Add(new Entry(line, key, val));
        }
        return doc;
    }

    public Dictionary<string, string> ToDictionary()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in _entries)
        {
            if (e.Key is not null)
            {
                map[e.Key] = e.Value ?? string.Empty;
            }
        }
        return map;
    }

    public void Set(string key, string value)
    {
        var rendered = $"{key}={QuoteIfNeeded(value)}";
        var idx = _entries.FindIndex(e => string.Equals(e.Key, key, StringComparison.Ordinal));
        if (idx >= 0)
        {
            _entries[idx] = new Entry(rendered, key, value);
        }
        else
        {
            _entries.Add(new Entry(rendered, key, value));
        }
    }

    public string Render() => string.Join("\n", _entries.Select(e => e.RawLine)) + "\n";

    public static string ComputeSha256(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "sha256:" + Convert.ToHexStringLower(hash);
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1];
        }
        return value;
    }

    private static string QuoteIfNeeded(string value)
    {
        if (value.Any(c => char.IsWhiteSpace(c) || c == '#' || c == '"' || c == '\'' || c == '$'))
        {
            return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        }
        return value;
    }
}

public static class UnifiedDiffBuilder
{
    public static ConfigDiffResult Build(string filePath, string oldText, string newText, int contextLines = 3)
    {
        var oldNorm = oldText.Replace("\r\n", "\n", StringComparison.Ordinal);
        var newNorm = newText.Replace("\r\n", "\n", StringComparison.Ordinal);
        var oldHash = DotEnvDocument.ComputeSha256(oldNorm);
        var newHash = DotEnvDocument.ComputeSha256(newNorm);

        if (string.Equals(oldNorm, newNorm, StringComparison.Ordinal))
        {
            return new ConfigDiffResult
            {
                FilePath = filePath,
                HasChanges = false,
                UnifiedDiff = string.Empty,
                OldHashSha256 = oldHash,
                NewHashSha256 = newHash
            };
        }

        var oldLines = oldNorm.Split('\n');
        var newLines = newNorm.Split('\n');
        var ops = ComputeLcsDiff(oldLines, newLines);

        var sb = new StringBuilder();
        sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"--- a/{filePath}");
        sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"+++ b/{filePath}");

        var changeIndices = new List<int>();
        for (var i = 0; i < ops.Count; i++)
        {
            if (ops[i].Kind != ' ')
            {
                changeIndices.Add(i);
            }
        }

        var hunkStart = -1;
        var hunkEnd = -1;
        var hunks = new List<(int Start, int End)>();
        foreach (var idx in changeIndices)
        {
            var s = Math.Max(0, idx - contextLines);
            var e = Math.Min(ops.Count - 1, idx + contextLines);
            if (hunkStart == -1)
            {
                hunkStart = s;
                hunkEnd = e;
            }
            else if (s <= hunkEnd + 1)
            {
                hunkEnd = Math.Max(hunkEnd, e);
            }
            else
            {
                hunks.Add((hunkStart, hunkEnd));
                hunkStart = s;
                hunkEnd = e;
            }
        }
        if (hunkStart != -1)
        {
            hunks.Add((hunkStart, hunkEnd));
        }

        foreach (var (start, end) in hunks)
        {
            var oldCount = ops.Skip(start).Take(end - start + 1).Count(o => o.Kind is ' ' or '-');
            var newCount = ops.Skip(start).Take(end - start + 1).Count(o => o.Kind is ' ' or '+');
            var oldStart = ops[start].OldLine;
            var newStart = ops[start].NewLine;
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@");
            for (var i = start; i <= end; i++)
            {
                sb.Append(ops[i].Kind).AppendLine(ops[i].Line);
            }
        }

        return new ConfigDiffResult
        {
            FilePath = filePath,
            HasChanges = true,
            UnifiedDiff = sb.ToString(),
            OldHashSha256 = oldHash,
            NewHashSha256 = newHash
        };
    }

    private sealed record DiffOp(char Kind, string Line, int OldLine, int NewLine);

    private static List<DiffOp> ComputeLcsDiff(string[] a, string[] b)
    {
        var n = a.Length;
        var m = b.Length;
        var dp = new int[n + 1, m + 1];

        for (var i = n - 1; i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
            {
                dp[i, j] = string.Equals(a[i], b[j], StringComparison.Ordinal)
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var result = new List<DiffOp>();
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (string.Equals(a[x], b[y], StringComparison.Ordinal))
            {
                result.Add(new DiffOp(' ', a[x], x + 1, y + 1));
                x++;
                y++;
            }
            else if (dp[x + 1, y] >= dp[x, y + 1])
            {
                result.Add(new DiffOp('-', a[x], x + 1, y + 1));
                x++;
            }
            else
            {
                result.Add(new DiffOp('+', b[y], x + 1, y + 1));
                y++;
            }
        }
        while (x < n) { result.Add(new DiffOp('-', a[x], x + 1, y + 1)); x++; }
        while (y < m) { result.Add(new DiffOp('+', b[y], x + 1, y + 1)); y++; }
        return result;
    }
}

public static class CrossEnvDiffAnalyzer
{
    public static CrossEnvDiffReport Compare(
        EnvironmentDefinition source,
        EnvironmentDefinition target,
        IReadOnlyDictionary<string, string> sourceOverrides = null,
        IReadOnlyDictionary<string, string> targetOverrides = null)
    {
        var srcMap = new Dictionary<string, string>(source.Settings.EnvVars, StringComparer.Ordinal);
        if (sourceOverrides is not null)
        {
            foreach (var kv in sourceOverrides)
            {
                srcMap[kv.Key] = kv.Value;
            }
        }

        var tgtMap = new Dictionary<string, string>(target.Settings.EnvVars, StringComparer.Ordinal);
        if (targetOverrides is not null)
        {
            foreach (var kv in targetOverrides)
            {
                tgtMap[kv.Key] = kv.Value;
            }
        }

        var allKeys = srcMap.Keys.Union(tgtMap.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal);
        var items = new List<CrossEnvKeyDiffItem>();

        foreach (var key in allKeys)
        {
            var hasSrc = srcMap.TryGetValue(key, out var srcVal);
            var hasTgt = tgtMap.TryGetValue(key, out var tgtVal);
            var isSecret = IsSensitiveKey(key)
                           || (hasSrc && SecretReferences.ExtractAllIds(srcVal).Count > 0)
                           || (hasTgt && SecretReferences.ExtractAllIds(tgtVal).Count > 0);

            string status;
            if (hasSrc && !hasTgt)
            {
                status = "MissingInTarget";
            }
            else if (!hasSrc && hasTgt)
            {
                status = "ExtraInTarget";
            }
            else if (!string.Equals(srcVal, tgtVal, StringComparison.Ordinal))
            {
                status = "Different";
            }
            else
            {
                status = "Same";
            }

            items.Add(new CrossEnvKeyDiffItem
            {
                Key = key,
                Status = status,
                IsSecretRef = isSecret,
                SourceValueMasked = hasSrc ? MaskIfSensitive(srcVal!, isSecret) : null,
                TargetValueMasked = hasTgt ? MaskIfSensitive(tgtVal!, isSecret) : null
            });
        }

        return new CrossEnvDiffReport
        {
            SourceEnvId = source.Id,
            TargetEnvId = target.Id,
            Items = items
        };
    }

    private static bool IsSensitiveKey(string key) =>
        key.Contains("SECRET", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("KEY", StringComparison.OrdinalIgnoreCase);

    private static string MaskIfSensitive(string value, bool isSensitive)
    {
        if (SecretReferences.TryExtractSingleId(value, out _))
        {
            return value; // Safe reference placeholder
        }

        return isSensitive ? "••••••••" : value;
    }
}

public static class DriftAnalyzer
{
    public static DriftReport Analyze(
        EnvironmentDefinition env,
        ReleaseRecord recordedRelease,
        IReadOnlyList<ContainerStatus> liveContainers,
        IReadOnlyDictionary<string, string> liveConfigHashes,
        IReadOnlyList<TimerStatus> timerStatuses = null)
    {
        var items = new List<DriftItem>();

        // 1. Expected containers & image digests
        var expectedServices = env.Services.Count > 0
            ? env.Services.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : env.Images.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var liveByService = liveContainers
            .Where(c => !string.IsNullOrWhiteSpace(c.Service))
            .GroupBy(c => c.Service, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var expectedSvc in expectedServices)
        {
            if (!liveByService.TryGetValue(expectedSvc, out var live))
            {
                items.Add(new DriftItem
                {
                    Category = DriftCategory.MissingContainer,
                    Subject = expectedSvc,
                    Expected = "running",
                    Actual = "missing",
                    Severity = "Critical"
                });
                continue;
            }

            if (recordedRelease is not null &&
                recordedRelease.Digests.TryGetValue(expectedSvc, out var expectedDigest) &&
                !string.IsNullOrWhiteSpace(expectedDigest) &&
                !string.IsNullOrWhiteSpace(live.ImageDigest) &&
                !string.Equals(expectedDigest, live.ImageDigest, StringComparison.OrdinalIgnoreCase))
            {
                items.Add(new DriftItem
                {
                    Category = DriftCategory.ImageDigestMismatch,
                    Subject = expectedSvc,
                    Expected = expectedDigest,
                    Actual = live.ImageDigest,
                    Severity = "Critical"
                });
            }
        }

        // 2. Orphan/untracked containers in project
        if (expectedServices.Count > 0)
        {
            foreach (var live in liveContainers)
            {
                if (!string.IsNullOrWhiteSpace(live.Service) && !expectedServices.Contains(live.Service))
                {
                    items.Add(new DriftItem
                    {
                        Category = DriftCategory.OrphanContainer,
                        Subject = live.Name,
                        Expected = "not defined in environment",
                        Actual = $"running service '{live.Service}' ({live.State})",
                        Severity = "Warning"
                    });
                }
            }
        }

        // 3. Config file hashes
        if (recordedRelease is not null)
        {
            foreach (var (file, expectedHash) in recordedRelease.ConfigHashes)
            {
                if (!liveConfigHashes.TryGetValue(file, out var actualHash))
                {
                    items.Add(new DriftItem
                    {
                        Category = DriftCategory.ConfigFileChanged,
                        Subject = file,
                        Expected = expectedHash,
                        Actual = "missing on server",
                        Severity = "Critical"
                    });
                }
                else if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
                {
                    items.Add(new DriftItem
                    {
                        Category = DriftCategory.ConfigFileChanged,
                        Subject = file,
                        Expected = expectedHash,
                        Actual = actualHash,
                        Severity = "Warning"
                    });
                }
            }
        }

        // 4. Server-side timer drift
        if (timerStatuses is not null)
        {
            foreach (var timer in timerStatuses)
            {
                if (timer.HasUnitDrift || !timer.Installed || timer.IsStale)
                {
                    items.Add(new DriftItem
                    {
                        Category = DriftCategory.TimerDrift,
                        Subject = timer.UnitName,
                        Expected = "installed, active, up-to-date",
                        Actual = timer.Details ?? (timer.IsStale ? "stale" : "drifted/missing"),
                        Severity = timer.Installed ? "Warning" : "Critical"
                    });
                }
            }
        }

        return new DriftReport
        {
            EnvironmentId = env.Id,
            Items = items
        };
    }
}

public static class SettingsSchemaValidator
{
    public static IReadOnlyList<string> ValidateEnvironment(
        Workspace workspace,
        EnvironmentDefinition env,
        Func<string, bool> secretExists = null)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(env.Id))
        {
            errors.Add("Environment Id is required.");
        }

        if (string.IsNullOrWhiteSpace(env.DeployPath) || !env.DeployPath.StartsWith('/'))
        {
            errors.Add("DeployPath must be an absolute Unix path.");
        }

        if (string.IsNullOrWhiteSpace(env.ComposeProject))
        {
            errors.Add("ComposeProject is required.");
        }

        if (workspace.FindServer(env.ServerId) is null)
        {
            errors.Add($"Server '{env.ServerId}' does not exist in workspace.");
        }

        var app = workspace.FindApp(env.AppId);
        if (app is null)
        {
            errors.Add($"App '{env.AppId}' does not exist in workspace.");
        }
        else
        {
            foreach (var (key, field) in app.SchemaFields)
            {
                var hasValue = env.Settings.EnvVars.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val);
                if (field.Required && !hasValue)
                {
                    errors.Add($"Required setting '{key}' is missing.");
                    continue;
                }
                if (!hasValue)
                {
                    continue;
                }

                switch (field.Type.ToLowerInvariant())
                {
                    case "int" when !int.TryParse(val, out _):
                        errors.Add($"Setting '{key}' must be an integer.");
                        break;
                    case "bool" when !bool.TryParse(val, out _):
                        errors.Add($"Setting '{key}' must be 'true' or 'false'.");
                        break;
                    case "url" when !Uri.TryCreate(val, UriKind.Absolute, out _):
                        errors.Add($"Setting '{key}' must be a valid absolute URL.");
                        break;
                    case "path" when !val!.StartsWith('/'):
                        errors.Add($"Setting '{key}' must be an absolute Unix path.");
                        break;
                }
            }
        }

        if (secretExists is not null)
        {
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in SecretReferences.ExtractAllIds(env.GhcrTokenSecretRef))
            {
                referenced.Add(id);
            }

            foreach (var id in SecretReferences.ExtractAllIds(env.GitHubTokenSecretRef))
            {
                referenced.Add(id);
            }

            foreach (var kv in env.Settings.EnvVars)
            {
                foreach (var id in SecretReferences.ExtractAllIds(kv.Value))
                {
                    referenced.Add(id);
                }
            }

            foreach (var secretId in referenced)
            {
                if (!secretExists(secretId))
                {
                    errors.Add($"Referenced secret '{secretId}' does not exist in local vault.");
                }
            }
        }

        return errors;
    }

    public static bool TryValidateComposeYaml(string yamlContent, out string error)
    {
        error = null;
        try
        {
            var stream = new YamlStream();
            using var reader = new StringReader(yamlContent);
            stream.Load(reader);
            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
            {
                error = "Compose file must contain a top-level YAML mapping.";
                return false;
            }
            if (!root.Children.ContainsKey(new YamlScalarNode("services")))
            {
                error = "Compose file is missing top-level 'services' key.";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"YAML syntax error: {ex.Message}";
            return false;
        }
    }

    public static IReadOnlyList<AppDefinition> TopologicalSortApps(IReadOnlyList<AppDefinition> apps)
    {
        var byId = apps.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 0=unvisited, 1=visiting, 2=visited
        var ordered = new List<AppDefinition>();

        void Visit(AppDefinition app)
        {
            if (state.TryGetValue(app.Id, out var st))
            {
                if (st == 1)
                {
                    throw new InvalidOperationException($"Cyclic app dependency detected involving '{app.Id}'.");
                }

                return;
            }

            state[app.Id] = 1;
            foreach (var depId in app.DependsOnAppIds)
            {
                if (byId.TryGetValue(depId, out var dep))
                {
                    Visit(dep);
                }
            }
            state[app.Id] = 2;
            ordered.Add(app);
        }

        foreach (var app in apps)
        {
            Visit(app);
        }

        return ordered;
    }
}
