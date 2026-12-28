#pragma warning disable xUnit1051 // Fixture infrastructure process helpers do not need a test cancellation token
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Models;
using Xunit;

namespace Localee.Integration.Tests;

/// <summary>
/// Starts an isolated local OpenSSH server (sshd) on a random loopback port with a fresh ed25519 host key
/// and client key, giving real end-to-end SSH/SFTP/forwarding integration coverage without production servers.
/// Runs inside Linux test containers (e.g. mcr.microsoft.com/dotnet/sdk:10.0 with openssh-server installed).
/// </summary>
public sealed class OpenSshDockerFixture : IAsyncLifetime
{
    private Process _sshdProcess;
    private string _tempDir;

    public bool Available { get; private set; }
    public int Port { get; private set; }
    public string KeyPath { get; private set; }
    public string Username { get; private set; } = "root";
    public string UnavailableReason { get; private set; } = "not initialized";

    public async ValueTask InitializeAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            UnavailableReason = "Local sshd fixture is supported on Linux test containers.";
            return;
        }

        var sshdPath = FindSshdPath();
        if (sshdPath is null)
        {
            UnavailableReason = "sshd binary not found (install openssh-server in the test container).";
            return;
        }

        try
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"localee-sshd-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            Directory.CreateDirectory("/run/sshd");

            var hostKey = Path.Combine(_tempDir, "host_ed25519");
            var clientKey = Path.Combine(_tempDir, "client_ed25519");
            var authorizedKeys = Path.Combine(_tempDir, "authorized_keys");

            var k1 = await RunProcessAsync("ssh-keygen", $"-t ed25519 -f \"{hostKey}\" -N \"\" -q").ConfigureAwait(false);
            var k2 = await RunProcessAsync("ssh-keygen", $"-t ed25519 -f \"{clientKey}\" -N \"\" -q").ConfigureAwait(false);
            if (k1.ExitCode != 0 || k2.ExitCode != 0)
            {
                UnavailableReason = "ssh-keygen failed: " + k1.Error + " " + k2.Error;
                return;
            }

            File.Copy(clientKey + ".pub", authorizedKeys, overwrite: true);
            File.SetUnixFileMode(authorizedKeys, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(clientKey, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            KeyPath = clientKey;

            Port = FindFreeLoopbackPort();
            var configPath = Path.Combine(_tempDir, "sshd_config");
            var config = $"""
                Port {Port}
                ListenAddress 127.0.0.1
                HostKey {hostKey}
                PidFile {Path.Combine(_tempDir, "sshd.pid")}
                AuthorizedKeysFile {authorizedKeys}
                PermitRootLogin yes
                PubkeyAuthentication yes
                PasswordAuthentication no
                KbdInteractiveAuthentication no
                UsePAM no
                StrictModes no
                Subsystem sftp internal-sftp
                LogLevel ERROR
                """;
            await File.WriteAllTextAsync(configPath, config).ConfigureAwait(false);

            var currentUser = Environment.UserName;
            if (string.IsNullOrWhiteSpace(currentUser))
            {
                currentUser = "root";
            }

            var psi = new ProcessStartInfo
            {
                FileName = sshdPath,
                Arguments = $"-D -e -f \"{configPath}\"",
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            _sshdProcess = Process.Start(psi);
            if (_sshdProcess is null)
            {
                UnavailableReason = "Failed to start sshd process.";
                return;
            }

            if (!await WaitForPortAsync(Port, TimeSpan.FromSeconds(15)).ConfigureAwait(false))
            {
                UnavailableReason = "sshd did not start listening on port " + Port + " " + await ReadStderrSafeAsync(_sshdProcess).ConfigureAwait(false);
                await StopProcessAsync().ConfigureAwait(false);
                return;
            }

            Username = currentUser;
            Available = true;
            UnavailableReason = string.Empty;
        }
        catch (Exception ex)
        {
            UnavailableReason = ex.Message;
            await StopProcessAsync().ConfigureAwait(false);
            Available = false;
        }
    }

    public ServerDefinition CreateServer(string id = "it-ssh-1")
    {
        return new ServerDefinition
        {
            Id = id,
            Alias = id,
            Host = "127.0.0.1",
            Port = Port,
            Username = Username,
            KeyPath = KeyPath
        };
    }

    public async ValueTask DisposeAsync()
    {
        await StopProcessAsync().ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(_tempDir) && Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }
    }

    private async Task StopProcessAsync()
    {
        if (_sshdProcess is null)
        {
            return;
        }

        try
        {
            if (!_sshdProcess.HasExited)
            {
                _sshdProcess.Kill(entireProcessTree: true);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _sshdProcess.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort shutdown
        }
        finally
        {
            _sshdProcess.Dispose();
            _sshdProcess = null;
        }
    }

    private static async Task<string> ReadStderrSafeAsync(Process proc)
    {
        try
        {
            var task = proc.StandardError.ReadToEndAsync();
            var completed = await Task.WhenAny(task, Task.Delay(500)).ConfigureAwait(false);
            if (completed == task)
            {
                return await task.ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore diagnostic read failures
        }

        return string.Empty;
    }

    private static string FindSshdPath()
    {
        foreach (var candidate in new[] { "/usr/sbin/sshd", "/usr/local/sbin/sshd", "/sbin/sshd" })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static int FindFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<bool> WaitForPortAsync(int port, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                return true;
            }
            catch
            {
                await Task.Delay(200).ConfigureAwait(false);
            }
        }

        return false;
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunProcessAsync(string fileName, string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return (-1, string.Empty, "Failed to start " + fileName);
        }

        var output = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        var error = await proc.StandardError.ReadToEndAsync().ConfigureAwait(false);
        await proc.WaitForExitAsync().ConfigureAwait(false);
        return (proc.ExitCode, output, error);
    }
}
