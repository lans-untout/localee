using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Shell;

namespace Localee.Executors.Ssh;

public sealed class TunnelManager : ITunnelManager
{
    private readonly ISshExecutor _sshExecutor;
    private readonly ConcurrentDictionary<string, ActiveTunnel> _tunnels = new(StringComparer.OrdinalIgnoreCase);

    public TunnelManager(ISshExecutor sshExecutor)
    {
        _sshExecutor = sshExecutor;
    }

    public IReadOnlyList<TunnelInfo> ActiveTunnels => [.. _tunnels.Values.Select(t => t.Info)];

    public async Task<TunnelInfo> OpenTunnelAsync(
        Workspace workspace,
        ServerDefinition server,
        string label,
        string remoteHost,
        int remotePort,
        int localPort = 0,
        string environmentId = null,
        CancellationToken ct = default)
    {
        var chosenLocalPort = localPort > 0 ? localPort : FindFreeLoopbackPort();
        var session = await _sshExecutor.GetSessionAsync(workspace, server, ct).ConfigureAwait(false);
        var handle = await session.OpenLocalForwardAsync(chosenLocalPort, remoteHost, remotePort, ct).ConfigureAwait(false);

        var actualPort = handle is LocalForwardHandle lfh ? lfh.BoundPort : chosenLocalPort;
        var info = new TunnelInfo
        {
            ServerId = server.Id,
            EnvironmentId = environmentId,
            Label = string.IsNullOrWhiteSpace(label) ? $"{remoteHost}:{remotePort}" : label,
            LocalPort = actualPort,
            RemoteHost = remoteHost,
            RemotePort = remotePort
        };

        _tunnels[info.Id] = new ActiveTunnel(info, handle);
        return info;
    }

    public async Task CloseTunnelAsync(string tunnelId, CancellationToken ct = default)
    {
        if (_tunnels.TryRemove(tunnelId, out var tunnel))
        {
            await tunnel.Handle.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task CloseAllAsync(CancellationToken ct = default)
    {
        foreach (var kv in _tunnels)
        {
            await kv.Value.Handle.DisposeAsync().ConfigureAwait(false);
        }

        _tunnels.Clear();
    }

    public ValueTask DisposeAsync()
    {
        return new ValueTask(CloseAllAsync());
    }

    private static int FindFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed record ActiveTunnel(TunnelInfo Info, IAsyncDisposable Handle);
}

public sealed class WindowsTerminalLauncher : ITerminalLauncher
{
    public static string BuildSshArguments(Workspace workspace, ServerDefinition server, string remoteCommand = null)
    {
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(server.KeyPath))
        {
            args.Add($"-i \"{Environment.ExpandEnvironmentVariables(server.KeyPath)}\"");
        }

        if (server.Port > 0 && server.Port != 22)
        {
            args.Add($"-p {server.Port.ToString(CultureInfo.InvariantCulture)}");
        }

        if (!string.IsNullOrWhiteSpace(server.JumpHostId))
        {
            var jump = workspace.FindServer(server.JumpHostId);
            if (jump is not null)
            {
                var jumpPort = jump.Port > 0 ? jump.Port : 22;
                args.Add($"-J {jump.Username}@{jump.Host}:{jumpPort.ToString(CultureInfo.InvariantCulture)}");
            }
        }

        if (!string.IsNullOrWhiteSpace(remoteCommand))
        {
            args.Add("-t");
        }

        args.Add($"{server.Username}@{server.Host}");

        if (!string.IsNullOrWhiteSpace(remoteCommand))
        {
            args.Add($"\"{remoteCommand.Replace("\"", "\\\"", StringComparison.Ordinal)}\"");
        }

        return string.Join(' ', args);
    }

    public void OpenSshTerminal(Workspace workspace, ServerDefinition server)
    {
        var sshArgs = BuildSshArguments(workspace, server);
        LaunchInTerminal($"SSH: {server.Alias}", "ssh", sshArgs);
    }

    public void OpenDockerExecTerminal(Workspace workspace, ServerDefinition server, string containerName, string shell = "/bin/sh")
    {
        var remoteCmd = PosixShell.FormatCommand("docker", ["exec", "-it", containerName, shell]);
        var sshArgs = BuildSshArguments(workspace, server, remoteCmd);
        LaunchInTerminal($"Docker: {containerName}", "ssh", sshArgs);
    }

    private static void LaunchInTerminal(string title, string exe, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "wt.exe",
                Arguments = $"--title \"{title}\" {exe} {arguments}",
                UseShellExecute = true
            };
            Process.Start(psi);
        }
        catch
        {
            // Fallback to direct ssh console if Windows Terminal is unavailable
            var fallback = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments,
                UseShellExecute = true
            };
            Process.Start(fallback);
        }
    }
}
