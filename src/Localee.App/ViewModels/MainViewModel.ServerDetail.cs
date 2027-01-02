using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Localee.Core.Models;
using Localee.Executors.Ops;

namespace Localee.App.ViewModels;

public sealed class ServerInfoCard
{
    public string Label { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public string Severity { get; set; } = "ok";
}

public sealed class ServerContainerCard
{
    public string Name { get; set; } = string.Empty;
    public string Service { get; set; } = string.Empty;
    public string Image { get; set; } = string.Empty;
    public string StateText { get; set; } = string.Empty;
    public string Severity { get; set; } = "ok";
    public string PortsText { get; set; } = string.Empty;
    public string NetworksText { get; set; } = string.Empty;
    public string DetailsText { get; set; } = string.Empty;
}

public sealed class ServerStackCard
{
    public string Name { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string Severity { get; set; } = "ok";
    public string NetworksText { get; set; } = string.Empty;
    public string DatabasesText { get; set; } = string.Empty;
    public ObservableCollection<ServerContainerCard> Containers { get; } = [];
}

public sealed class ServerDatabaseCard
{
    public string Name { get; set; } = string.Empty;
    public string Engine { get; set; } = string.Empty;
    public string Image { get; set; } = string.Empty;
    public string StateText { get; set; } = string.Empty;
    public string Severity { get; set; } = "ok";
    public string NetworksText { get; set; } = string.Empty;
    public string PortsText { get; set; } = string.Empty;
    public string MountsText { get; set; } = string.Empty;
    public string UsedByText { get; set; } = string.Empty;
}

public sealed partial class MainViewModel
{
    private static readonly string[] DatabaseImageMarkers =
    [
        "postgres", "redis", "mysql", "mariadb", "mongo", "minio", "clickhouse", "rabbitmq", "elasticsearch", "kafka", "valkey"
    ];

    [ObservableProperty]
    private string _serverDetailServerId = string.Empty;

    [ObservableProperty]
    private string _serverDetailTitle = "Machine";

    [ObservableProperty]
    private string _serverDetailStatus = "Open a machine and refresh to collect info over SSH.";

    public ObservableCollection<ServerInfoCard> ServerInfoCards { get; } = [];
    public ObservableCollection<ServerStackCard> ServerStacks { get; } = [];
    public ObservableCollection<ServerDatabaseCard> ServerDatabases { get; } = [];

    [RelayCommand]
    private void OpenMachineDetails(InfrastructureMachine machine)
    {
        OpenMachineDetailsAt(machine, 1.0, 0.0);
    }

    public void OpenMachineDetailsAt(InfrastructureMachine machine, double originX, double originY)
    {
        if (machine is null)
        {
            return;
        }

        ServerDetailServerId = machine.ServerId;
        ServerDetailTitle = "Machine — " + machine.ServerId;
        ServerInfoCards.Clear();
        ServerStacks.Clear();
        ServerDatabases.Clear();
        EnsureReleaseBoardCacheLoaded();
        if (_releaseCache.ServerDetails.TryGetValue(machine.ServerId, out var cached) &&
            cached?.Detail is not null &&
            cached.Detail.Containers.Count > 0)
        {
            var srv = Servers.FirstOrDefault(s => string.Equals(s.Id, machine.ServerId, StringComparison.OrdinalIgnoreCase))
                ?? new ServerDefinition { Id = machine.ServerId, Host = machine.Host, Alias = machine.Alias };
            ApplyServerDetail(cached.Detail, srv, cached.CollectedAtUtc, fromCache: true);
        }
        else
        {
            ServerDetailStatus = "Click Refresh via SSH to collect machine info.";
        }

        ShowOverlay(_pages["server"], ServerDetailTitle, originX, originY);
    }

    [RelayCommand]
    private async Task RefreshServerDetailAsync()
    {
        var serverId = ServerDetailServerId;
        if (string.IsNullOrWhiteSpace(serverId))
        {
            return;
        }

        await RunOperationAsync($"Inspect {serverId} (SSH)", async ct =>
        {
            var ws = await _runtime.WorkspaceStore.LoadAsync(ct).ConfigureAwait(true);
            var srv = ws.FindServer(serverId);
            if (srv is null)
            {
                return $"Server '{serverId}' not found in workspace.";
            }

            var session = await _runtime.SshExecutor.GetSessionAsync(ws, srv, ct).ConfigureAwait(true);
            var detail = await ServerInventoryCollector.CollectAsync(session, srv, ct).ConfigureAwait(true);
            var collectedAt = DateTimeOffset.UtcNow;
            ApplyServerDetail(detail, srv, collectedAt, fromCache: false);
            EnsureReleaseBoardCacheLoaded();
            _releaseCache.ServerDetails[serverId] = new ServerDetailCacheEntry
            {
                Detail = detail,
                CollectedAtUtc = collectedAt
            };
            PersistReleaseBoardCache();
            return $"Collected {detail.Containers.Count} container(s) from {srv.Host} over SSH.";
        }).ConfigureAwait(true);
    }

    private void ApplyServerDetail(ServerDetail detail, ServerDefinition srv, DateTimeOffset collectedAtUtc, bool fromCache)
    {
        ServerInfoCards.Clear();
        ServerStacks.Clear();
        ServerDatabases.Clear();

        var memPct = detail.MemoryTotalMb > 0 ? 100.0 * detail.MemoryUsedMb / detail.MemoryTotalMb : 0;
        var rootPct = detail.DiskRootTotalGb > 0 ? 100.0 * detail.DiskRootUsedGb / detail.DiskRootTotalGb : 0;
        var volPct = detail.DiskVolumeTotalGb > 0 ? 100.0 * detail.DiskVolumeUsedGb / detail.DiskVolumeTotalGb : 0;
        var running = detail.Containers.Count(c => string.Equals(c.State, "running", StringComparison.OrdinalIgnoreCase));

        ServerInfoCards.Add(new ServerInfoCard
        {
            Label = "Host",
            Value = string.IsNullOrWhiteSpace(detail.Hostname) ? srv.Id : detail.Hostname,
            Detail = string.Join(" · ", new[] { detail.Os, detail.Kernel, srv.Host }.Where(v => !string.IsNullOrWhiteSpace(v))),
            Severity = "ok"
        });
        ServerInfoCards.Add(new ServerInfoCard
        {
            Label = "Uptime & load",
            Value = string.IsNullOrWhiteSpace(detail.Uptime) ? "-" : detail.Uptime,
            Detail = $"Load {detail.Load1m.ToString("F2", CultureInfo.InvariantCulture)} · {detail.Cores} vCPU",
            Severity = detail.Cores > 0 && detail.Load1m > detail.Cores ? "warn" : "ok"
        });
        ServerInfoCards.Add(new ServerInfoCard
        {
            Label = "Memory",
            Value = detail.MemoryTotalMb > 0 ? $"{detail.MemoryUsedMb}/{detail.MemoryTotalMb} MB" : "-",
            Detail = detail.MemoryTotalMb > 0 ? $"{memPct.ToString("F0", CultureInfo.InvariantCulture)}% used" : "No data",
            Severity = memPct >= 90 ? "error" : memPct >= 75 ? "warn" : "ok"
        });
        ServerInfoCards.Add(new ServerInfoCard
        {
            Label = "Disk /",
            Value = detail.DiskRootTotalGb > 0 ? $"{detail.DiskRootUsedGb}/{detail.DiskRootTotalGb} GB" : "-",
            Detail = detail.DiskRootTotalGb > 0 ? $"{rootPct.ToString("F0", CultureInfo.InvariantCulture)}% used on root disk" : "No data",
            Severity = rootPct >= 90 ? "error" : rootPct >= 80 ? "warn" : "ok"
        });
        ServerInfoCards.Add(new ServerInfoCard
        {
            Label = "Volume /mnt/untout",
            Value = detail.DiskVolumeTotalGb > 0 ? $"{detail.DiskVolumeUsedGb}/{detail.DiskVolumeTotalGb} GB" : "n/a",
            Detail = detail.DiskVolumeTotalGb > 0 ? $"{volPct.ToString("F0", CultureInfo.InvariantCulture)}% used" : "No volume mounted",
            Severity = volPct >= 90 ? "error" : volPct >= 80 ? "warn" : detail.DiskVolumeTotalGb > 0 ? "ok" : "neutral"
        });
        ServerInfoCards.Add(new ServerInfoCard
        {
            Label = "Docker",
            Value = $"{running}/{detail.Containers.Count} running",
            Detail = string.IsNullOrWhiteSpace(detail.DockerVersion) ? "Docker version unavailable" : "Docker " + detail.DockerVersion,
            Severity = running == detail.Containers.Count ? "ok" : "warn"
        });

        var databaseContainers = detail.Containers.Where(IsDatabaseContainer).ToList();
        var appContainers = detail.Containers.Where(c => !IsDatabaseContainer(c)).ToList();

        var stacksByName = new Dictionary<string, ServerStackCard>(StringComparer.OrdinalIgnoreCase);
        var stackNetworks = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var container in appContainers)
        {
            var project = string.IsNullOrWhiteSpace(container.ComposeProject) ? "Standalone / shared" : container.ComposeProject;
            if (!stacksByName.TryGetValue(project, out var stack))
            {
                stack = new ServerStackCard { Name = project };
                stacksByName[project] = stack;
                stackNetworks[project] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            var networks = SplitCsv(container.NetworksCsv);
            foreach (var network in networks)
            {
                stackNetworks[project].Add(network);
            }

            var stateText = BuildStateText(container);
            var severity = ContainerSeverity(container);
            stack.Containers.Add(new ServerContainerCard
            {
                Name = container.Name,
                Service = string.IsNullOrWhiteSpace(container.ComposeService) ? container.Name : container.ComposeService,
                Image = container.Image,
                StateText = stateText,
                Severity = severity,
                PortsText = string.IsNullOrWhiteSpace(container.Ports) ? string.Empty : "Ports: " + container.Ports,
                NetworksText = networks.Count == 0 ? "Networks: default" : "Networks: " + string.Join(", ", networks.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)),
                DetailsText = BuildContainerDetails(container)
            });
        }

        var databases = new List<ServerDatabaseCard>();
        foreach (var container in databaseContainers)
        {
            var networks = SplitCsv(container.NetworksCsv);
            var usedBy = stacksByName.Values
                .Where(s => stackNetworks[s.Name].Overlaps(networks))
                .Select(s => s.Name)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
            databases.Add(new ServerDatabaseCard
            {
                Name = container.Name,
                Engine = DetectDatabaseEngine(container.Image, container.Name),
                Image = container.Image,
                StateText = BuildStateText(container),
                Severity = ContainerSeverity(container),
                NetworksText = networks.Count == 0 ? "default" : string.Join(", ", networks.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)),
                PortsText = string.IsNullOrWhiteSpace(container.Ports) ? "-" : container.Ports,
                MountsText = FormatMounts(container.Mounts),
                UsedByText = usedBy.Count == 0 ? "No app stack shares a network" : string.Join(", ", usedBy)
            });
        }

        foreach (var stack in stacksByName.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        {
            var networks = stackNetworks[stack.Name];
            stack.NetworksText = networks.Count == 0 ? "default" : string.Join(", ", networks.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
            var sharedDatabases = new List<string>();
            foreach (var container in databaseContainers)
            {
                var dbNetworks = SplitCsv(container.NetworksCsv);
                if (dbNetworks.Any(networks.Contains))
                {
                    sharedDatabases.Add(container.Name + " (" + DetectDatabaseEngine(container.Image, container.Name) + ")");
                }
            }

            stack.DatabasesText = sharedDatabases.Count == 0
                ? "None on shared network"
                : string.Join(", ", sharedDatabases.Distinct(StringComparer.OrdinalIgnoreCase));
            stack.Subtitle = $"{stack.Containers.Count} container(s)";
            stack.Severity = WorstSeverity(stack.Containers.Select(c => c.Severity));
            ServerStacks.Add(stack);
        }

        foreach (var db in databases.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            ServerDatabases.Add(db);
        }

        var stamp = collectedAtUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
        var summary = $"{detail.Containers.Count} container(s) · {databases.Count} database/shared service(s) · {detail.Networks.Count} network(s)";
        ServerDetailStatus = fromCache
            ? $"Cached from {stamp} · {summary} · click Refresh via SSH to update."
            : $"Collected {stamp} · {summary}";
    }

    private static bool IsDatabaseContainer(ServerContainerInfo container)
    {
        var text = (container.Image + " " + container.Name).ToLowerInvariant();
        return DatabaseImageMarkers.Any(marker => text.Contains(marker, StringComparison.Ordinal));
    }

    private static string DetectDatabaseEngine(string image, string name)
    {
        var text = (image + " " + name).ToLowerInvariant();
        foreach (var marker in DatabaseImageMarkers)
        {
            if (text.Contains(marker, StringComparison.Ordinal))
            {
                return char.ToUpperInvariant(marker[0]) + marker[1..];
            }
        }

        return "Service";
    }

    private static string BuildStateText(ServerContainerInfo container)
    {
        if (!string.IsNullOrWhiteSpace(container.Health))
        {
            return container.State + " · " + container.Health;
        }

        return container.State;
    }

    private static string ContainerSeverity(ServerContainerInfo container)
    {
        if (container.OomKilled || container.ExitCode == 137)
        {
            return "error";
        }

        if (!string.Equals(container.State, "running", StringComparison.OrdinalIgnoreCase))
        {
            return container.State.Equals("exited", StringComparison.OrdinalIgnoreCase) && container.ExitCode == 0 ? "neutral" : "error";
        }

        if (string.Equals(container.Health, "unhealthy", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(container.Health, "starting", StringComparison.OrdinalIgnoreCase) ||
            container.RestartCount > 0)
        {
            return "warn";
        }

        return "ok";
    }

    private static string WorstSeverity(IEnumerable<string> severities)
    {
        var rank = 0;
        var worst = "neutral";
        foreach (var severity in severities)
        {
            var r = severity switch
            {
                "error" => 3,
                "warn" => 2,
                "ok" => 1,
                _ => 0
            };
            if (r > rank)
            {
                rank = r;
                worst = severity;
            }
        }

        return worst;
    }

    private static string BuildContainerDetails(ServerContainerInfo container)
    {
        var parts = new List<string>();
        if (container.RestartCount > 0)
        {
            parts.Add($"restarts {container.RestartCount}");
        }

        if (container.ExitCode != 0)
        {
            parts.Add($"exit {container.ExitCode}");
        }

        if (container.OomKilled)
        {
            parts.Add("OOMKilled");
        }

        var mounts = FormatMounts(container.Mounts);
        if (!string.IsNullOrWhiteSpace(mounts) && mounts != "-")
        {
            parts.Add("volumes: " + mounts);
        }

        return string.Join(" · ", parts);
    }

    private static string FormatMounts(string mounts)
    {
        if (string.IsNullOrWhiteSpace(mounts))
        {
            return "-";
        }

        var items = mounts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(m => m.Split("->")[^1])
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();
        return items.Count == 0 ? "-" : string.Join(", ", items);
    }

    private static List<string> SplitCsv(string csv)
    {
        return [.. (csv ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }
}
