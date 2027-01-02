using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Core.Security;
using Localee.Core.Shell;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Localee.Executors.Ssh;

public sealed class SshNetExecutor : ISshExecutor
{
    private readonly ISecretVault _vault;
    private readonly IRedactor _redactor;
    private readonly SshAccessLogger _sshLog;
    private readonly ConcurrentDictionary<string, PooledSession> _pool = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _connectGate = new(1, 1);

    public SshNetExecutor(ISecretVault vault, IRedactor redactor, SshAccessLogger sshLog = null)
    {
        _vault = vault;
        _redactor = redactor;
        _sshLog = sshLog;
    }

    public async Task<ISshSession> GetSessionAsync(Workspace workspace, ServerDefinition server, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(server);

        if (_pool.TryGetValue(server.Id, out var existing) && existing.IsConnected)
        {
            return existing.Session;
        }

        await _connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_pool.TryGetValue(server.Id, out existing) && existing.IsConnected)
            {
                return existing.Session;
            }

            if (existing is not null)
            {
                _pool.TryRemove(server.Id, out _);
                await existing.DisposeAsync().ConfigureAwait(false);
            }

            var created = await ConnectInternalAsync(workspace, server, new HashSet<string>(StringComparer.OrdinalIgnoreCase), ct)
                .ConfigureAwait(false);
            _pool[server.Id] = created;
            return created.Session;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public async Task<(bool Ok, string Message, string ObservedFingerprint, string Algorithm)> TestConnectionAsync(
        Workspace workspace,
        ServerDefinition server,
        CancellationToken ct = default)
    {
        try
        {
            var session = await GetSessionAsync(workspace, server, ct).ConfigureAwait(false);
            var res = await session.RunAsync(new RemoteCommand
            {
                Executable = "uname",
                Arguments = ["-sr"],
                Timeout = TimeSpan.FromSeconds(15)
            }, null, ct).ConfigureAwait(false);

            if (res.Succeeded)
            {
                return (true, $"Connected ({res.StdOut.Trim()})", server.HostKeyFingerprintSha256, server.HostKeyAlgorithm);
            }

            return (false, $"SSH command exited {res.ExitCode}: {res.StdErr.Trim()}", server.HostKeyFingerprintSha256, server.HostKeyAlgorithm);
        }
        catch (HostKeyUnpinnedException ex)
        {
            return (false, ex.Message, ex.Fingerprint, ex.Algorithm);
        }
        catch (HostKeyMismatchException ex)
        {
            return (false, ex.Message, ex.ActualFingerprint, server.HostKeyAlgorithm);
        }
        catch (Exception ex)
        {
            return (false, _redactor.Redact(ex.Message), null, null);
        }
    }

    public async Task InvalidatePoolAsync(string serverId)
    {
        if (_pool.TryRemove(serverId, out var pooled))
        {
            await pooled.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var kv in _pool)
        {
            await kv.Value.DisposeAsync().ConfigureAwait(false);
        }

        _pool.Clear();
        _connectGate.Dispose();
    }

    private async Task<PooledSession> ConnectInternalAsync(
        Workspace workspace,
        ServerDefinition server,
        HashSet<string> visited,
        CancellationToken ct)
    {
        if (!visited.Add(server.Id))
        {
            throw new InvalidOperationException($"Cyclic jump-host chain detected involving server '{server.Id}'.");
        }

        var targetHost = server.Host;
        var targetPort = server.Port <= 0 ? 22 : server.Port;
        LocalForwardHandle jumpForward = null;

        if (!string.IsNullOrWhiteSpace(server.JumpHostId))
        {
            var jumpServer = workspace.FindServer(server.JumpHostId)
                ?? throw new InvalidOperationException($"Jump host '{server.JumpHostId}' not found for server '{server.Id}'.");
            var jumpSession = await GetSessionAsync(workspace, jumpServer, ct).ConfigureAwait(false);
            var forwardHandle = (LocalForwardHandle)await jumpSession.OpenLocalForwardAsync(0, targetHost, targetPort, ct).ConfigureAwait(false);
            jumpForward = forwardHandle;
            targetHost = "127.0.0.1";
            targetPort = forwardHandle.BoundPort;
        }

        var authMethods = await BuildAuthMethodsAsync(server, ct).ConfigureAwait(false);
        var connInfo = new ConnectionInfo(targetHost, targetPort, server.Username, authMethods)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };

        var sshClient = new SshClient(connInfo)
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30)
        };
        var sftpClient = new SftpClient(connInfo)
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30)
        };

        HostKeyUnpinnedException unpinnedEx = null;
        HostKeyMismatchException mismatchEx = null;

        void VerifyHostKey(object sender, HostKeyEventArgs e)
        {
            var fp = FormatSha256Fingerprint(e.HostKey);
            var algo = e.HostKeyName ?? "unknown";

            if (string.IsNullOrWhiteSpace(server.HostKeyFingerprintSha256))
            {
                unpinnedEx = new HostKeyUnpinnedException(server.Host, algo, fp);
                e.CanTrust = false;
                return;
            }

            if (!string.Equals(server.HostKeyFingerprintSha256.Trim(), fp, StringComparison.Ordinal))
            {
                mismatchEx = new HostKeyMismatchException(server.Host, server.HostKeyFingerprintSha256, fp);
                e.CanTrust = false;
                return;
            }

            e.CanTrust = true;
        }

        sshClient.HostKeyReceived += VerifyHostKey;
        sftpClient.HostKeyReceived += VerifyHostKey;

        _sshLog?.Log(server, $"CONNECT {server.Username}@{server.Host}:{targetPort}" + (string.IsNullOrWhiteSpace(server.JumpHostId) ? string.Empty : $" via jump '{server.JumpHostId}'"));
        try
        {
            await sshClient.ConnectAsync(ct).ConfigureAwait(false);
            await sftpClient.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            sshClient.Dispose();
            sftpClient.Dispose();
            if (jumpForward is not null)
            {
                await jumpForward.DisposeAsync().ConfigureAwait(false);
            }

            _sshLog?.Log(server, "CONNECT FAILED: " + _redactor.Redact(ex.Message));
            if (mismatchEx is not null)
            {
                throw mismatchEx;
            }

            if (unpinnedEx is not null)
            {
                throw unpinnedEx;
            }

            throw;
        }

        _sshLog?.Log(server, $"CONNECTED {server.Username}@{server.Host}:{server.Port}");
        var session = new SshNetSession(server, sshClient, sftpClient, _redactor, _sshLog);
        return new PooledSession(session, sshClient, sftpClient, jumpForward);
    }

    private async Task<AuthenticationMethod[]> BuildAuthMethodsAsync(ServerDefinition server, CancellationToken ct)
    {
        var methods = new List<AuthenticationMethod>();

        string resolvedSecret = null;
        if (!string.IsNullOrWhiteSpace(server.PassphraseSecretRef) && _vault is not null && _vault.IsUnlocked)
        {
            if (SecretReferences.TryExtractSingleId(server.PassphraseSecretRef, out var secretId))
            {
                resolvedSecret = await _vault.GetSecretAsync(secretId, false, ct).ConfigureAwait(false);
            }
            else
            {
                resolvedSecret = await _vault.GetSecretAsync(server.PassphraseSecretRef, false, ct).ConfigureAwait(false);
            }

            if (!string.IsNullOrEmpty(resolvedSecret))
            {
                _redactor.RegisterSecret($"ssh:{server.Id}", resolvedSecret);
            }
        }

        if (!string.IsNullOrWhiteSpace(server.KeyPath))
        {
            var expandedPath = Environment.ExpandEnvironmentVariables(server.KeyPath);
            if (!File.Exists(expandedPath))
            {
                throw new FileNotFoundException($"SSH private key file not found: {expandedPath}", expandedPath);
            }

            var keyFile = string.IsNullOrEmpty(resolvedSecret)
                ? new PrivateKeyFile(expandedPath)
                : new PrivateKeyFile(expandedPath, resolvedSecret);
            methods.Add(new PrivateKeyAuthenticationMethod(server.Username, keyFile));
        }
        else if (!string.IsNullOrEmpty(resolvedSecret))
        {
            methods.Add(new PasswordAuthenticationMethod(server.Username, resolvedSecret));
        }

        if (methods.Count == 0)
        {
            throw new InvalidOperationException(
                $"Server '{server.Id}' has no SSH key path or password secret reference configured.");
        }

        return [.. methods];
    }

    public static string FormatSha256Fingerprint(byte[] hostKey)
    {
        var hash = SHA256.HashData(hostKey);
        return "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
    }

    private sealed class PooledSession : IAsyncDisposable
    {
        public SshNetSession Session { get; }
        private readonly SshClient _ssh;
        private readonly SftpClient _sftp;
        private readonly IAsyncDisposable _jumpForward;

        public bool IsConnected => _ssh.IsConnected && _sftp.IsConnected;

        public PooledSession(SshNetSession session, SshClient ssh, SftpClient sftp, IAsyncDisposable jumpForward)
        {
            Session = session;
            _ssh = ssh;
            _sftp = sftp;
            _jumpForward = jumpForward;
        }

        public async ValueTask DisposeAsync()
        {
            _sftp.Dispose();
            _ssh.Dispose();
            if (_jumpForward is not null)
            {
                await _jumpForward.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}

public sealed class LocalForwardHandle : IAsyncDisposable
{
    private readonly SshClient _client;
    private readonly ForwardedPortLocal _port;
    private bool _disposed;

    public int BoundPort => (int)_port.BoundPort;

    public LocalForwardHandle(SshClient client, ForwardedPortLocal port)
    {
        _client = client;
        _port = port;
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        try
        {
            if (_port.IsStarted)
            {
                _port.Stop();
            }

            _client.RemoveForwardedPort(_port);
        }
        catch
        {
            // Ignore cleanup errors on closed connection
        }

        _port.Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed class SshNetSession : ISshSession
{
    private readonly SshClient _ssh;
    private readonly SftpClient _sftp;
    private readonly IRedactor _redactor;
    private readonly SshAccessLogger _sshLog;
    private readonly SemaphoreSlim _sftpGate = new(1, 1);

    public ServerDefinition Server { get; }

    public SshNetSession(ServerDefinition server, SshClient ssh, SftpClient sftp, IRedactor redactor, SshAccessLogger sshLog = null)
    {
        Server = server;
        _ssh = ssh;
        _sftp = sftp;
        _redactor = redactor;
        _sshLog = sshLog;
    }

    public async Task<CommandResult> RunAsync(RemoteCommand command, IProgress<OutputLine> output = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var sw = Stopwatch.StartNew();
        var commandSummary = command.RawScript is not null
            ? "script: " + (command.RawScript.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty).Trim()
            : PosixShell.FormatCommand(command.Executable, command.Arguments);
        _sshLog?.Log(Server, _redactor.Redact("EXEC " + commandSummary));

        string tempSecretPath = null;
        string tempStdinPath = null;

        try
        {
            if (command.TempEnvSecrets is not null && command.TempEnvSecrets.Count > 0)
            {
                _redactor.RegisterSecrets(command.TempEnvSecrets);
                tempSecretPath = $"/tmp/localee-env-{Guid.NewGuid():N}.env";
                var envSb = new StringBuilder();
                foreach (var (k, v) in command.TempEnvSecrets)
                {
                    envSb.Append("export ").Append(k).Append('=').Append(PosixShell.Quote(v)).Append('\n');
                }

                await UploadTempFile0600Async(tempSecretPath, Encoding.UTF8.GetBytes(envSb.ToString()), ct).ConfigureAwait(false);
            }

            if (command.StdinBytes is not null && command.StdinBytes.Length > 0)
            {
                tempStdinPath = $"/tmp/localee-stdin-{Guid.NewGuid():N}.bin";
                await UploadTempFile0600Async(tempStdinPath, command.StdinBytes, ct).ConfigureAwait(false);
            }

            var cmdLine = BuildShellCommand(command, tempSecretPath, tempStdinPath);

            using var sshCmd = _ssh.CreateCommand(cmdLine);
            sshCmd.CommandTimeout = command.Timeout;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(command.Timeout);

            var stdOutSb = new StringBuilder();
            var stdErrSb = new StringBuilder();
            var outRedactor = new RedactingTextBuffer(_redactor);
            var errRedactor = new RedactingTextBuffer(_redactor);

            var execTask = sshCmd.ExecuteAsync(timeoutCts.Token);

            var outPump = PumpStreamAsync(sshCmd.OutputStream, stdOutSb, outRedactor, output, isStdErr: false, timeoutCts.Token);
            var errPump = PumpStreamAsync(sshCmd.ExtendedOutputStream, stdErrSb, errRedactor, output, isStdErr: true, timeoutCts.Token);

            await Task.WhenAll(execTask, outPump, errPump).ConfigureAwait(false);

            var tailOut = outRedactor.Flush();
            if (!string.IsNullOrEmpty(tailOut))
            {
                stdOutSb.Append(tailOut);
                output?.Report(new OutputLine(DateTimeOffset.UtcNow, tailOut, false));
            }

            var tailErr = errRedactor.Flush();
            if (!string.IsNullOrEmpty(tailErr))
            {
                stdErrSb.Append(tailErr);
                output?.Report(new OutputLine(DateTimeOffset.UtcNow, tailErr, true));
            }

            var exitCode = sshCmd.ExitStatus ?? -1;
            var stderrText = stdErrSb.ToString();
            _sshLog?.Log(
                Server,
                _redactor.Redact($"EXEC DONE exit={exitCode} duration={sw.ElapsedMilliseconds}ms{(exitCode == 0 ? string.Empty : " stderr=" + Truncate(stderrText, 300))}"));

            return new CommandResult
            {
                ExitCode = exitCode,
                StdOut = stdOutSb.ToString(),
                StdErr = stderrText,
                Duration = sw.Elapsed
            };
        }
        catch (Exception ex)
        {
            _sshLog?.Log(Server, "EXEC FAILED: " + _redactor.Redact(ex.Message));
            throw;
        }
        finally
        {
            await DeleteTempFileBestEffortAsync(tempSecretPath).ConfigureAwait(false);
            await DeleteTempFileBestEffortAsync(tempStdinPath).ConfigureAwait(false);
        }
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim().Replace('\r', ' ').Replace('\n', ' ');
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "...";
    }

    public async Task<byte[]> ReadFileAsync(string remotePath, CancellationToken ct = default)
    {
        await _sftpGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _sshLog?.Log(Server, $"SFTP READ {remotePath}");
            using var ms = new MemoryStream();
            await Task.Run(() => _sftp.DownloadFile(remotePath, ms), ct).ConfigureAwait(false);
            return ms.ToArray();
        }
        finally
        {
            _sftpGate.Release();
        }
    }

    public async Task<bool> FileExistsAsync(string remotePath, CancellationToken ct = default)
    {
        await _sftpGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => _sftp.Exists(remotePath), ct).ConfigureAwait(false);
        }
        finally
        {
            _sftpGate.Release();
        }
    }

    public async Task WriteFileAtomicAsync(
        string remotePath,
        ReadOnlyMemory<byte> content,
        int unixModeOctal = 0x1A4,
        bool createRemoteBackup = true,
        CancellationToken ct = default)
    {
        _sshLog?.Log(Server, $"SFTP WRITE {remotePath} ({content.Length} bytes, mode 0{Convert.ToString(unixModeOctal, 8)})");
        var dir = remotePath.Contains('/') ? remotePath[..remotePath.LastIndexOf('/')] : "/";
        if (string.IsNullOrEmpty(dir))
        {
            dir = "/";
        }

        var tmpPath = $"{remotePath}.localee.tmp.{Guid.NewGuid():N}";
        var octalStr = Convert.ToString(unixModeOctal, 8).PadLeft(4, '0');

        // Ensure parent directory exists
        await RunAsync(new RemoteCommand
        {
            Executable = "mkdir",
            Arguments = ["-p", dir],
            RequirePrivilege = Server.PrivilegeMode == PrivilegeMode.Sudo && dir.StartsWith("/etc/", StringComparison.Ordinal)
        }, null, ct).ConfigureAwait(false);

        if (createRemoteBackup && await FileExistsAsync(remotePath, ct).ConfigureAwait(false))
        {
            var ts = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
            var bakPath = $"{remotePath}.localee.{ts}.bak";
            await RunAsync(new RemoteCommand
            {
                Executable = "cp",
                Arguments = ["-p", remotePath, bakPath],
                RequirePrivilege = Server.PrivilegeMode == PrivilegeMode.Sudo && remotePath.StartsWith("/etc/", StringComparison.Ordinal)
            }, null, ct).ConfigureAwait(false);
        }

        // Upload to /tmp first if target dir may require sudo, otherwise direct tmp in target dir
        var needsSudoMove = Server.PrivilegeMode == PrivilegeMode.Sudo && !remotePath.StartsWith("/tmp/", StringComparison.Ordinal);
        var uploadPath = needsSudoMove ? $"/tmp/localee-upload-{Guid.NewGuid():N}" : tmpPath;

        await _sftpGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                using var ms = new MemoryStream(content.ToArray());
                _sftp.UploadFile(ms, uploadPath, canOverride: true);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _sftpGate.Release();
        }

        var finalizeScript = $"chmod {octalStr} {PosixShell.Quote(uploadPath)} && mv -f {PosixShell.Quote(uploadPath)} {PosixShell.Quote(remotePath)}";
        var res = await RunAsync(new RemoteCommand
        {
            RawScript = finalizeScript,
            RequirePrivilege = needsSudoMove
        }, null, ct).ConfigureAwait(false);

        if (!res.Succeeded)
        {
            await DeleteTempFileBestEffortAsync(uploadPath).ConfigureAwait(false);
            throw new IOException($"Atomic remote write failed for '{remotePath}' (exit {res.ExitCode}): {res.StdErr}");
        }
    }

    public Task<IAsyncDisposable> OpenLocalForwardAsync(int localPort, string remoteHost, int remotePort, CancellationToken ct = default)
    {
        var port = new ForwardedPortLocal("127.0.0.1", (uint)Math.Max(0, localPort), remoteHost, (uint)remotePort);
        _ssh.AddForwardedPort(port);
        port.Start();
        return Task.FromResult<IAsyncDisposable>(new LocalForwardHandle(_ssh, port));
    }

    public ValueTask DisposeAsync()
    {
        // Session lifetime is managed by SshNetExecutor pool
        return ValueTask.CompletedTask;
    }

    private string BuildShellCommand(RemoteCommand command, string tempSecretPath, string tempStdinPath)
    {
        var inner = !string.IsNullOrWhiteSpace(command.RawScript)
            ? command.RawScript
            : PosixShell.FormatCommand(command.Executable, command.Arguments);

        if (!string.IsNullOrWhiteSpace(command.WorkingDirectory))
        {
            inner = $"cd {PosixShell.Quote(command.WorkingDirectory)} && {inner}";
        }

        if (!string.IsNullOrEmpty(tempStdinPath))
        {
            inner = $"({inner}) < {PosixShell.Quote(tempStdinPath)}";
        }

        var sb = new StringBuilder();
        sb.Append("umask 077; ");

        var cleanupTargets = new List<string>();
        if (!string.IsNullOrEmpty(tempSecretPath))
        {
            cleanupTargets.Add(PosixShell.Quote(tempSecretPath));
        }

        if (!string.IsNullOrEmpty(tempStdinPath))
        {
            cleanupTargets.Add(PosixShell.Quote(tempStdinPath));
        }

        if (cleanupTargets.Count > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"trap 'rm -f {string.Join(' ', cleanupTargets)}' EXIT; ");
        }

        if (!string.IsNullOrEmpty(tempSecretPath))
        {
            sb.Append(CultureInfo.InvariantCulture, $"set -a; . {PosixShell.Quote(tempSecretPath)}; set +a; ");
        }

        if (command.RequirePrivilege && Server.PrivilegeMode == PrivilegeMode.Sudo)
        {
            sb.Append(CultureInfo.InvariantCulture, $"sudo -n /bin/bash -c {PosixShell.Quote(inner)}");
        }
        else
        {
            sb.Append(inner);
        }

        return sb.ToString();
    }

    private async Task UploadTempFile0600Async(string remotePath, byte[] bytes, CancellationToken ct)
    {
        await _sftpGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                using var ms = new MemoryStream(bytes);
                _sftp.UploadFile(ms, remotePath, canOverride: true);
                _sftp.ChangePermissions(remotePath, 600);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _sftpGate.Release();
        }
    }

    private async Task DeleteTempFileBestEffortAsync(string remotePath)
    {
        if (string.IsNullOrEmpty(remotePath))
        {
            return;
        }

        try
        {
            await _sftpGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_sftp.IsConnected && _sftp.Exists(remotePath))
                {
                    _sftp.DeleteFile(remotePath);
                }
            }
            finally
            {
                _sftpGate.Release();
            }
        }
        catch
        {
            // Defense-in-depth remote trap also cleans up temp file
        }
    }

    private static async Task PumpStreamAsync(
        Stream stream,
        StringBuilder sink,
        RedactingTextBuffer buffer,
        IProgress<OutputLine> progress,
        bool isStdErr,
        CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        var chunk = new char[2048];
        while (true)
        {
            int read;
            try
            {
                read = await reader.ReadAsync(chunk.AsMemory(0, chunk.Length), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (read == 0)
            {
                break;
            }

            var safe = buffer.AppendChunk(new string(chunk, 0, read));
            if (!string.IsNullOrEmpty(safe))
            {
                sink.Append(safe);
                progress?.Report(new OutputLine(DateTimeOffset.UtcNow, safe, isStdErr));
            }
        }
    }
}
