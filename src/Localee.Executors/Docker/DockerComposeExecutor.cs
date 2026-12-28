using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Shell;

namespace Localee.Executors.Docker;

public sealed class DockerComposeExecutor : IDockerComposeExecutor
{
    public async Task<IReadOnlyList<ContainerStatus>> GetStatusAsync(
        ISshSession session,
        EnvironmentDefinition env,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(env);

        var args = BuildComposeBaseArgs(env);
        args.Add("ps");
        args.Add("-a");
        args.Add("--format");
        args.Add("json");

        var psRes = await session.RunAsync(new RemoteCommand
        {
            Executable = "docker",
            Arguments = args,
            WorkingDirectory = env.DeployPath,
            Timeout = TimeSpan.FromSeconds(30)
        }, null, ct).ConfigureAwait(false);

        var list = ParseComposePsJson(psRes.StdOut);
        if (list.Count == 0)
        {
            return list;
        }

        // Enrich with docker inspect for accurate RestartCount, OOMKilled, ExitCode, and Image ID/digest
        var names = list.Select(c => c.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        if (names.Count > 0)
        {
            var inspectArgs = new List<string>
            {
                "inspect",
                "--format",
                "{{.Name}}|{{.State.Status}}|{{if .State.Health}}{{.State.Health.Status}}{{end}}|{{.RestartCount}}|{{.State.OOMKilled}}|{{.State.ExitCode}}|{{.Image}}"
            };
            inspectArgs.AddRange(names);

            var inspRes = await session.RunAsync(new RemoteCommand
            {
                Executable = "docker",
                Arguments = inspectArgs,
                Timeout = TimeSpan.FromSeconds(20)
            }, null, ct).ConfigureAwait(false);

            if (inspRes.Succeeded)
            {
                var byName = list.ToDictionary(c => c.Name.TrimStart('/'), StringComparer.OrdinalIgnoreCase);
                var lines = inspRes.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines)
                {
                    var parts = line.Split('|');
                    if (parts.Length < 7)
                    {
                        continue;
                    }

                    var key = parts[0].TrimStart('/');
                    if (!byName.TryGetValue(key, out var item))
                    {
                        continue;
                    }

                    item.State = parts[1];
                    if (!string.IsNullOrWhiteSpace(parts[2]))
                    {
                        item.Health = parts[2];
                    }

                    if (int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var restarts))
                    {
                        item.RestartCount = restarts;
                    }

                    if (bool.TryParse(parts[4], out var oom))
                    {
                        item.OomKilled = oom;
                    }

                    if (int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var exitCode))
                    {
                        item.ExitCode = exitCode;
                    }

                    if (!string.IsNullOrWhiteSpace(parts[6]))
                    {
                        item.ImageDigest = parts[6];
                    }
                }
            }
        }

        return list;
    }

    public async Task<IReadOnlyList<ContainerStats>> GetStatsAsync(
        ISshSession session,
        EnvironmentDefinition env,
        CancellationToken ct = default)
    {
        var containers = await GetStatusAsync(session, env, ct).ConfigureAwait(false);
        var names = containers.Where(c => !string.IsNullOrWhiteSpace(c.Name)).Select(c => c.Name).ToList();
        if (names.Count == 0)
        {
            return [];
        }

        var args = new List<string>
        {
            "stats",
            "--no-stream",
            "--format",
            "{{.Name}}|{{.CPUPerc}}|{{.MemUsage}}|{{.MemPerc}}|{{.NetIO}}|{{.BlockIO}}|{{.PIDs}}"
        };
        args.AddRange(names);

        var res = await session.RunAsync(new RemoteCommand
        {
            Executable = "docker",
            Arguments = args,
            Timeout = TimeSpan.FromSeconds(20)
        }, null, ct).ConfigureAwait(false);

        var stats = new List<ContainerStats>();
        if (!res.Succeeded)
        {
            return stats;
        }

        foreach (var line in res.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('|');
            if (parts.Length < 7)
            {
                continue;
            }

            _ = int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pids);
            stats.Add(new ContainerStats
            {
                ContainerName = parts[0],
                CpuPercent = parts[1],
                MemoryUsage = parts[2],
                MemoryPercent = parts[3],
                NetIo = parts[4],
                BlockIo = parts[5],
                Pids = pids
            });
        }

        return stats;
    }

    public Task<CommandResult> RestartServiceAsync(
        ISshSession session,
        EnvironmentDefinition env,
        string serviceName = null,
        CancellationToken ct = default)
    {
        var args = BuildComposeBaseArgs(env);
        args.Add("restart");
        if (!string.IsNullOrWhiteSpace(serviceName))
        {
            args.Add(serviceName);
        }

        return session.RunAsync(new RemoteCommand
        {
            Executable = "docker",
            Arguments = args,
            WorkingDirectory = env.DeployPath,
            Timeout = TimeSpan.FromMinutes(3)
        }, null, ct);
    }

    public Task<CommandResult> StartStackAsync(ISshSession session, EnvironmentDefinition env, CancellationToken ct = default)
    {
        var args = BuildComposeBaseArgs(env);
        args.Add("up");
        args.Add("-d");
        args.Add("--remove-orphans");

        return session.RunAsync(new RemoteCommand
        {
            Executable = "docker",
            Arguments = args,
            WorkingDirectory = env.DeployPath,
            Timeout = TimeSpan.FromMinutes(5)
        }, null, ct);
    }

    public Task<CommandResult> StopStackAsync(ISshSession session, EnvironmentDefinition env, CancellationToken ct = default)
    {
        var args = BuildComposeBaseArgs(env);
        args.Add("stop");

        return session.RunAsync(new RemoteCommand
        {
            Executable = "docker",
            Arguments = args,
            WorkingDirectory = env.DeployPath,
            Timeout = TimeSpan.FromMinutes(3)
        }, null, ct);
    }

    public async Task StreamLogsAsync(
        ISshSession session,
        EnvironmentDefinition env,
        string serviceName,
        int tailLines,
        bool follow,
        IProgress<OutputLine> output,
        CancellationToken ct = default)
    {
        var args = BuildComposeBaseArgs(env);
        args.Add("logs");
        args.Add("--no-color");
        args.Add("--tail");
        args.Add(Math.Max(1, tailLines).ToString(CultureInfo.InvariantCulture));
        if (follow)
        {
            args.Add("--follow");
        }

        if (!string.IsNullOrWhiteSpace(serviceName))
        {
            args.Add(serviceName);
        }

        await session.RunAsync(new RemoteCommand
        {
            Executable = "docker",
            Arguments = args,
            WorkingDirectory = env.DeployPath,
            Timeout = follow ? TimeSpan.FromHours(1) : TimeSpan.FromSeconds(30)
        }, output, ct).ConfigureAwait(false);
    }

    public async Task StreamNginxLogsAsync(
        ISshSession session,
        EnvironmentDefinition env,
        bool errorLog,
        int tailLines,
        bool follow,
        IProgress<OutputLine> output,
        CancellationToken ct = default)
    {
        var logPath = errorLog
            ? (env.Settings.NginxErrorLogPath ?? "/var/log/nginx/error.log")
            : (env.Settings.NginxAccessLogPath ?? "/var/log/nginx/access.log");

        var args = new List<string>
        {
            "-n",
            Math.Max(1, tailLines).ToString(CultureInfo.InvariantCulture)
        };
        if (follow)
        {
            args.Add("-f");
        }

        args.Add(logPath);

        await session.RunAsync(new RemoteCommand
        {
            Executable = "tail",
            Arguments = args,
            RequirePrivilege = true,
            Timeout = follow ? TimeSpan.FromHours(1) : TimeSpan.FromSeconds(30)
        }, output, ct).ConfigureAwait(false);
    }

    public Task<CommandResult> PruneImagesAsync(ISshSession session, CancellationToken ct = default)
    {
        return session.RunAsync(new RemoteCommand
        {
            Executable = "docker",
            Arguments = ["image", "prune", "-f"],
            Timeout = TimeSpan.FromMinutes(3)
        }, null, ct);
    }

    public Task<CommandResult> RunAllowlistedCommandAsync(
        ISshSession session,
        EnvironmentDefinition env,
        string command,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command) ||
            !env.AllowlistedMaintenanceCommands.Contains(command, StringComparer.Ordinal))
        {
            throw new UnauthorizedAccessException($"Command '{command}' is not in the environment's allowlisted maintenance commands.");
        }

        return session.RunAsync(new RemoteCommand
        {
            RawScript = command,
            WorkingDirectory = env.DeployPath,
            Timeout = TimeSpan.FromMinutes(5)
        }, null, ct);
    }

    public static List<string> BuildComposeBaseArgs(EnvironmentDefinition env)
    {
        var args = new List<string> { "compose" };
        if (!string.IsNullOrWhiteSpace(env.ComposeProject))
        {
            args.Add("-p");
            args.Add(env.ComposeProject);
        }

        if (!string.IsNullOrWhiteSpace(env.ComposeFile))
        {
            args.Add("-f");
            args.Add(env.ComposeFile);
        }

        if (!string.IsNullOrWhiteSpace(env.EnvFile))
        {
            args.Add("--env-file");
            args.Add(env.EnvFile);
        }

        foreach (var extra in env.Settings.ComposeArgs)
        {
            if (!args.Contains(extra, StringComparer.Ordinal))
            {
                args.Add(extra);
            }
        }

        return args;
    }

    public static List<ContainerStatus> ParseComposePsJson(string rawOutput)
    {
        var results = new List<ContainerStatus>();
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return results;
        }

        var trimmed = rawOutput.Trim();
        if (trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    results.Add(ParseContainerElement(el));
                }

                return results;
            }
            catch
            {
                // Fall through to NDJSON parsing
            }
        }

        foreach (var line in trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                results.Add(ParseContainerElement(doc.RootElement));
            }
            catch
            {
                // Skip non-JSON diagnostic lines
            }
        }

        return results;
    }

    private static ContainerStatus ParseContainerElement(JsonElement el)
    {
        static string GetStr(JsonElement obj, string prop)
        {
            if (obj.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String)
            {
                return val.GetString() ?? string.Empty;
            }

            return string.Empty;
        }

        return new ContainerStatus
        {
            Service = GetStr(el, "Service"),
            Name = GetStr(el, "Name"),
            State = GetStr(el, "State"),
            Health = GetStr(el, "Health"),
            Image = GetStr(el, "Image")
        };
    }
}
