using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Localee.Core.Models;

namespace Localee.Core.Security;

public static partial class SecretReferences
{
    [GeneratedRegex(@"\$\{secret:([A-Za-z0-9._/\-]+)\}", RegexOptions.Compiled)]
    public static partial Regex ReferenceRegex();

    public static string Format(string secretId) => $"${{secret:{secretId}}}";

    public static bool TryExtractSingleId(string value, out string secretId)
    {
        secretId = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var match = ReferenceRegex().Match(value.Trim());
        if (!match.Success || match.Value != value.Trim())
        {
            return false;
        }

        secretId = match.Groups[1].Value;
        return true;
    }

    public static IReadOnlyList<string> ExtractAllIds(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var matches = ReferenceRegex().Matches(text);
        if (matches.Count == 0)
        {
            return [];
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in matches)
        {
            set.Add(m.Groups[1].Value);
        }
        return [.. set];
    }

    public static string ResolveString(
        string input,
        Func<string, string> lookup,
        out List<string> missingSecretIds,
        out Dictionary<string, string> resolvedValues)
    {
        var missing = new List<string>();
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var output = ReferenceRegex().Replace(input, match =>
        {
            var id = match.Groups[1].Value;
            var val = lookup(id);
            if (val is null)
            {
                if (!missing.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    missing.Add(id);
                }

                return match.Value;
            }
            resolved[id] = val;
            return val;
        });

        missingSecretIds = missing;
        resolvedValues = resolved;
        return output;
    }
}

public enum SecretCharset
{
    Alphanumeric,
    UrlSafe,
    Hex,
    HighEntropySymbols
}

public static class SecretGenerator
{
    private const string AlphaNum = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    private const string UrlSafe = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_";
    private const string Hex = "0123456789abcdef";
    private const string HighEntropy = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!@#$%^&*()-_=+[]{}";

    public static string Generate(int length = 32, SecretCharset charset = SecretCharset.UrlSafe)
    {
        if (length < 8)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "Secret length must be at least 8.");
        }

        var alphabet = charset switch
        {
            SecretCharset.Alphanumeric => AlphaNum,
            SecretCharset.UrlSafe => UrlSafe,
            SecretCharset.Hex => Hex,
            SecretCharset.HighEntropySymbols => HighEntropy,
            _ => UrlSafe
        };

        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }
        return new string(chars);
    }

    public static string GenerateBase64Url(int byteLength = 32)
    {
        if (byteLength < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength), "Byte length must be at least 16.");
        }

        var bytes = RandomNumberGenerator.GetBytes(byteLength);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}

public static class SecretLifecycleAnalyzer
{
    public static IReadOnlyList<SecretUsageReference> FindWhereUsed(
        Workspace workspace,
        AppSettings appSettings = null,
        string filterSecretId = null)
    {
        var results = new List<SecretUsageReference>();

        void AddRefs(string value, string locType, string targetId, string field)
        {
            foreach (var id in SecretReferences.ExtractAllIds(value))
            {
                if (filterSecretId is not null && !string.Equals(id, filterSecretId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                results.Add(new SecretUsageReference
                {
                    SecretId = id,
                    LocationType = locType,
                    TargetId = targetId,
                    Field = field
                });
            }
        }

        foreach (var server in workspace.Servers)
        {
            AddRefs(server.PassphraseSecretRef, "Server", server.Id, nameof(server.PassphraseSecretRef));
        }

        foreach (var app in workspace.Apps)
        {
            AddRefs(app.GhcrTokenSecretRef, "App", app.Id, nameof(app.GhcrTokenSecretRef));
            AddRefs(app.GitHubTokenSecretRef, "App", app.Id, nameof(app.GitHubTokenSecretRef));
        }

        foreach (var env in workspace.Environments)
        {
            AddRefs(env.GhcrTokenSecretRef, "Environment", env.Id, nameof(env.GhcrTokenSecretRef));
            AddRefs(env.GitHubTokenSecretRef, "Environment", env.Id, nameof(env.GitHubTokenSecretRef));
            foreach (var kv in env.Settings.EnvVars)
            {
                AddRefs(kv.Value, "EnvVar", env.Id, kv.Key);
            }
            foreach (var kv in env.Settings.TemplateVariables)
            {
                AddRefs(kv.Value, "TemplateVar", env.Id, kv.Key);
            }
        }

        if (appSettings?.SelfBackup.PassphraseSecretRef is { } sbRef)
        {
            AddRefs(sbRef, "SelfBackup", "localee", nameof(SelfBackupSettings.PassphraseSecretRef));
        }

        return results;
    }

    public static IReadOnlyList<ExpiringSecretAlert> FindExpiringSecrets(
        IEnumerable<SecretMetadata> secrets,
        DateTimeOffset nowUtc,
        int warnDays = 30)
    {
        var alerts = new List<ExpiringSecretAlert>();
        foreach (var meta in secrets)
        {
            if (meta.ExpiresAtUtc is null)
            {
                continue;
            }

            var daysLeft = (int)Math.Floor((meta.ExpiresAtUtc.Value - nowUtc).TotalDays);
            if (daysLeft <= warnDays)
            {
                alerts.Add(new ExpiringSecretAlert
                {
                    SecretId = meta.Id,
                    ExpiresAtUtc = meta.ExpiresAtUtc.Value,
                    DaysLeft = daysLeft
                });
            }
        }
        return [.. alerts.OrderBy(a => a.DaysLeft)];
    }
}
