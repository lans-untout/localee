using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Localee.Core.Security;

public interface IRedactor
{
    void RegisterSecret(string name, string value);
    void RegisterSecrets(IEnumerable<KeyValuePair<string, string>> secrets);
    string Redact(string input);
    string Redact(string input, out int matchCount);
    int MaxSecretLength { get; }
    bool ContainsAnySecret(string input);
}

public sealed partial class SecretRedactor : IRedactor
{
    private const int MinSecretLength = 6;
    private readonly Lock _lock = new();
    private readonly List<SecretPattern> _secrets = [];
    private readonly HashSet<string> _seenTokens = new(StringComparer.Ordinal);
    private int _maxSecretLength;

    private sealed record SecretPattern(string Token, string Replacement);

    [GeneratedRegex(@"(?i)(Bearer\s+)([A-Za-z0-9\-._~+/]+=*)", RegexOptions.Compiled)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"\b(ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|gho_[A-Za-z0-9]{20,}|ghu_[A-Za-z0-9]{20,}|ghs_[A-Za-z0-9]{20,})\b", RegexOptions.Compiled)]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.Compiled)]
    private static partial Regex PrivateKeyBlockRegex();

    [GeneratedRegex(@"(?i)([a-z][a-z0-9+.\-]*://[^:\s/@]+:)([^@\s/]+)(@)", RegexOptions.Compiled)]
    private static partial Regex UrlCredentialsRegex();

    [GeneratedRegex(@"(?i)(?<!\$\{)(\b(?:password|passwd|pwd|secret|token|api_key|apikey|access_key|private_key)\s*[=:]\s*)([^\s""'`,;}{]+)", RegexOptions.Compiled)]
    private static partial Regex KeyValueSecretRegex();

    public int MaxSecretLength
    {
        get
        {
            lock (_lock)
            {
                return _maxSecretLength;
            }
        }
    }

    public void RegisterSecret(string name, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        var label = string.IsNullOrWhiteSpace(name) ? "[REDACTED]" : $"[REDACTED:{name}]";
        lock (_lock)
        {
            AddCandidate(value, label);

            var trimmed = value.Trim();
            if (trimmed != value)
            {
                AddCandidate(trimmed, label);
            }

            var urlEncoded = Uri.EscapeDataString(trimmed);
            if (urlEncoded != trimmed)
            {
                AddCandidate(urlEncoded, label);
            }

            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(trimmed));
            AddCandidate(b64, label);

            if (value.Contains('\n') || value.Contains('\r'))
            {
                var lines = value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (var line in lines)
                {
                    if (line.Length >= 12 && !line.StartsWith("-----", StringComparison.Ordinal))
                    {
                        AddCandidate(line, label);
                    }
                }
            }

            _secrets.Sort((a, b) => b.Token.Length.CompareTo(a.Token.Length));
        }
    }

    public void RegisterSecrets(IEnumerable<KeyValuePair<string, string>> secrets)
    {
        foreach (var kv in secrets)
        {
            RegisterSecret(kv.Key, kv.Value);
        }
    }

    public string Redact(string input) => Redact(input, out _);

    public string Redact(string input, out int matchCount)
    {
        matchCount = 0;
        if (string.IsNullOrEmpty(input))
        {
            return input ?? string.Empty;
        }

        SecretPattern[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _secrets];
        }

        var result = input;
        var count = 0;

        foreach (var item in snapshot)
        {
            if (result.Contains(item.Token, StringComparison.Ordinal))
            {
                var before = result;
                result = result.Replace(item.Token, item.Replacement, StringComparison.Ordinal);
                if (!ReferenceEquals(before, result))
                {
                    count++;
                }
            }
        }

        result = PrivateKeyBlockRegex().Replace(result, _ => { count++; return "[REDACTED:PRIVATE_KEY]"; });
        result = GitHubTokenRegex().Replace(result, _ => { count++; return "[REDACTED:GITHUB_TOKEN]"; });
        result = BearerTokenRegex().Replace(result, m =>
        {
            if (m.Groups[2].Value.StartsWith("[REDACTED", StringComparison.Ordinal))
            {
                return m.Value;
            }

            count++;
            return m.Groups[1].Value + "[REDACTED]";
        });
        result = UrlCredentialsRegex().Replace(result, m =>
        {
            if (m.Groups[2].Value.StartsWith("[REDACTED", StringComparison.Ordinal))
            {
                return m.Value;
            }

            count++;
            return m.Groups[1].Value + "[REDACTED]" + m.Groups[3].Value;
        });
        result = KeyValueSecretRegex().Replace(result, m =>
        {
            var val = m.Groups[2].Value;
            if (val.StartsWith("[REDACTED", StringComparison.Ordinal) || val.StartsWith("${secret:", StringComparison.Ordinal))
            {
                return m.Value;
            }

            count++;
            return m.Groups[1].Value + "[REDACTED]";
        });

        matchCount = count;
        return result;
    }

    public bool ContainsAnySecret(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return false;
        }

        lock (_lock)
        {
            foreach (var item in _secrets)
            {
                if (input.Contains(item.Token, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private void AddCandidate(string token, string replacement)
    {
        if (token.Length < MinSecretLength)
        {
            return;
        }

        if (_seenTokens.Add(token))
        {
            _secrets.Add(new SecretPattern(token, replacement));
            if (token.Length > _maxSecretLength)
            {
                _maxSecretLength = token.Length;
            }
        }
    }
}

/// <summary>
/// Streaming chunk-boundary-safe redactor. Retains a tail window up to MaxSecretLength - 1
/// characters between chunks so secrets split across SSH packets cannot leak unredacted.
/// </summary>
public sealed class RedactingTextBuffer
{
    private readonly IRedactor _redactor;
    private readonly StringBuilder _pending = new();

    public RedactingTextBuffer(IRedactor redactor)
    {
        _redactor = redactor;
    }

    public string AppendChunk(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return string.Empty;
        }

        _pending.Append(chunk);

        var keepTail = Math.Max(0, _redactor.MaxSecretLength - 1);
        // Prefer flushing up to the last newline if everything before it is safely outside the tail window
        var text = _pending.ToString();
        if (text.Length <= keepTail)
        {
            return string.Empty;
        }

        var redacted = _redactor.Redact(text);
        if (keepTail == 0 || redacted.Length <= keepTail)
        {
            _pending.Clear();
            return redacted;
        }

        var emitCount = redacted.Length - keepTail;
        var emitted = redacted[..emitCount];
        _pending.Clear();
        _pending.Append(redacted[emitCount..]);
        return emitted;
    }

    public string Flush()
    {
        if (_pending.Length == 0)
        {
            return string.Empty;
        }

        var text = _pending.ToString();
        _pending.Clear();
        return _redactor.Redact(text);
    }
}
