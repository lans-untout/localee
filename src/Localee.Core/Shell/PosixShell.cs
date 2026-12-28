using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Localee.Core.Shell;

public static partial class PosixShell
{
    [GeneratedRegex(@"^[A-Za-z0-9_.\-]+$", RegexOptions.Compiled)]
    private static partial Regex SafeTokenRegex();

    [GeneratedRegex(@"[^a-zA-Z0-9\-_]+", RegexOptions.Compiled)]
    private static partial Regex UnitUnsafeRegex();

    public static string Quote(string value)
    {
        if (value.Length == 0)
        {
            return "''";
        }

        if (SafeTokenRegex().IsMatch(value))
        {
            return value;
        }

        return "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    }

    public static string FormatCommand(string executable, IEnumerable<string> args = null)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            throw new ArgumentException("Executable is required.", nameof(executable));
        }

        var sb = new StringBuilder();
        sb.Append(Quote(executable));
        if (args is not null)
        {
            foreach (var arg in args)
            {
                sb.Append(' ').Append(Quote(arg));
            }
        }
        return sb.ToString();
    }

    public static string CombineUnixPath(params string[] segments)
    {
        var parts = segments
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Replace('\\', '/'))
            .ToArray();

        if (parts.Length == 0)
        {
            return "/";
        }

        var leadingSlash = parts[0].StartsWith('/');
        var normalized = parts
            .Select(p => p.Trim('/'))
            .Where(p => p.Length > 0);

        var joined = string.Join('/', normalized);
        return leadingSlash ? "/" + joined : joined;
    }

    public static string SanitizeUnitToken(string value)
    {
        var clean = UnitUnsafeRegex().Replace(value.Trim().ToLowerInvariant(), "-").Trim('-');
        return string.IsNullOrEmpty(clean) ? "default" : clean;
    }

    public static string GetLocaleeDir(string deployPath) => CombineUnixPath(deployPath, ".localee");
    public static string GetLockPath(string deployPath) => CombineUnixPath(deployPath, ".localee.lock");
    public static string GetReleasePath(string deployPath) => CombineUnixPath(deployPath, ".localee", "release.json");
    public static string GetSnapshotsDir(string deployPath) => CombineUnixPath(deployPath, ".localee", "snapshots");
    public static string GetBackupsMetaDir(string deployPath) => CombineUnixPath(deployPath, ".localee", "backups");
    public static string GetTimersDir(string deployPath) => CombineUnixPath(deployPath, ".localee", "timers");
}
