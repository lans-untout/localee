using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Pipeline;

namespace Localee.Executors.Ops;

/// <summary>
/// Collects server-level info and Docker container/network topology over SSH for the machine detail overlay.
/// </summary>
public static class ServerInventoryCollector
{
    private const string FieldSeparator = "~|~";

    public static async Task<ServerDetail> CollectAsync(ISshSession session, ServerDefinition server, CancellationToken ct = default)
    {
        var script = """
            echo "HOSTNAME=$(hostname 2>/dev/null)"
            echo "OS=$(. /etc/os-release 2>/dev/null; printf '%s' "$PRETTY_NAME")"
            echo "KERNEL=$(uname -r 2>/dev/null)"
            echo "UPTIME=$(uptime -p 2>/dev/null || uptime 2>/dev/null)"
            echo "LOAD=$(awk '{print $1}' /proc/loadavg 2>/dev/null)"
            echo "CORES=$(nproc 2>/dev/null)"
            echo "MEM=$(free -m 2>/dev/null | awk '/^Mem:/ {print $2"|"$3}')"
            echo "DISKROOT=$(df -BG / 2>/dev/null | awk 'NR==2 {gsub("G",""); print $2"|"$3}')"
            echo "DISKVOL=$(df -BG /mnt/untout 2>/dev/null | awk 'NR==2 {gsub("G",""); print $2"|"$3}')"
            echo "DOCKERVER=$(docker version --format '{{.Server.Version}}' 2>/dev/null)"
            echo "###CONTAINERS"
            docker ps -aq 2>/dev/null | xargs -r docker inspect --format '{{.Name}}~|~{{.Config.Image}}~|~{{.State.Status}}~|~{{if .State.Health}}{{.State.Health.Status}}{{end}}~|~{{if .Config.Labels}}{{index .Config.Labels "com.docker.compose.project"}}{{end}}~|~{{if .Config.Labels}}{{index .Config.Labels "com.docker.compose.service"}}{{end}}~|~{{range $k,$v := .NetworkSettings.Networks}}{{$k}},{{end}}~|~{{.RestartCount}}~|~{{.State.ExitCode}}~|~{{.State.OOMKilled}}~|~{{.State.StartedAt}}~|~{{range $p,$c := .NetworkSettings.Ports}}{{$p}};{{end}}~|~{{range .Mounts}}{{.Type}}:{{.Name}}{{.Source}}->{{.Destination}},{{end}}'
            echo "###NETWORKS"
            docker network ls --format '{{.Name}}~|~{{.Driver}}' 2>/dev/null
            """;
        var res = await session.RunAsync(new RemoteCommand
        {
            RawScript = script,
            RequirePrivilege = true,
            Timeout = TimeSpan.FromSeconds(45)
        }, null, ct).ConfigureAwait(false);

        var detail = new ServerDetail { ServerId = server.Id };
        if (!res.Succeeded)
        {
            throw new InvalidOperationException($"SSH inventory failed: {res.StdErr.Trim()}");
        }

        var section = string.Empty;
        foreach (var rawLine in res.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd();
            if (line == "###CONTAINERS")
            {
                section = "containers";
                continue;
            }

            if (line == "###NETWORKS")
            {
                section = "networks";
                continue;
            }

            if (section == "containers")
            {
                var parts = line.Split(FieldSeparator);
                if (parts.Length < 13)
                {
                    continue;
                }

                detail.Containers.Add(new ServerContainerInfo
                {
                    Name = parts[0].TrimStart('/').Trim(),
                    Image = parts[1].Trim(),
                    State = parts[2].Trim(),
                    Health = parts[3].Trim(),
                    ComposeProject = parts[4].Trim(),
                    ComposeService = parts[5].Trim(),
                    NetworksCsv = parts[6].Trim().Trim(','),
                    RestartCount = TryParseInt(parts[7]),
                    ExitCode = TryParseInt(parts[8]),
                    OomKilled = string.Equals(parts[9].Trim(), "true", StringComparison.OrdinalIgnoreCase),
                    StartedAt = parts[10].Trim(),
                    Ports = parts[11].Trim().Trim(';'),
                    Mounts = parts[12].Trim().Trim(',')
                });
                continue;
            }

            if (section == "networks")
            {
                var parts = line.Split(FieldSeparator);
                if (parts.Length >= 1 && !string.IsNullOrWhiteSpace(parts[0]))
                {
                    detail.Networks.Add(parts[0].Trim());
                }

                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq];
            var value = line[(eq + 1)..].Trim();
            switch (key)
            {
                case "HOSTNAME":
                    detail.Hostname = value;
                    break;
                case "OS":
                    detail.Os = value;
                    break;
                case "KERNEL":
                    detail.Kernel = value;
                    break;
                case "UPTIME":
                    detail.Uptime = value;
                    break;
                case "LOAD":
                    detail.Load1m = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var load) ? load : 0;
                    break;
                case "CORES":
                    detail.Cores = TryParseInt(value);
                    break;
                case "MEM":
                    var mem = value.Split('|');
                    if (mem.Length == 2)
                    {
                        detail.MemoryTotalMb = TryParseLong(mem[0]);
                        detail.MemoryUsedMb = TryParseLong(mem[1]);
                    }

                    break;
                case "DISKROOT":
                    var droot = value.Split('|');
                    if (droot.Length == 2)
                    {
                        detail.DiskRootTotalGb = TryParseLong(droot[0]);
                        detail.DiskRootUsedGb = TryParseLong(droot[1]);
                    }

                    break;
                case "DISKVOL":
                    var dvol = value.Split('|');
                    if (dvol.Length == 2)
                    {
                        detail.DiskVolumeTotalGb = TryParseLong(dvol[0]);
                        detail.DiskVolumeUsedGb = TryParseLong(dvol[1]);
                    }

                    break;
                case "DOCKERVER":
                    detail.DockerVersion = value;
                    break;
            }
        }

        return detail;
    }

    private static int TryParseInt(string value)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
    }

    private static long TryParseLong(string value)
    {
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
    }
}
