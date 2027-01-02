using System;
using System.IO;
using Localee.Core.Models;

namespace Localee.Executors.Ssh;

/// <summary>
/// Dedicated append-only log for all SSH connections, commands and SFTP transfers.
/// Written to its own ssh-YYYYMMDD.log file, separate from the application log.
/// </summary>
public sealed class SshAccessLogger
{
    private readonly string _logsDirectory;
    private readonly object _sync = new();

    public SshAccessLogger(string logsDirectory)
    {
        _logsDirectory = logsDirectory;
    }

    public string CurrentLogPath => Path.Combine(_logsDirectory ?? string.Empty, $"ssh-{DateTimeOffset.UtcNow:yyyyMMdd}.log");

    public void Log(ServerDefinition server, string message)
    {
        Log(server?.Id ?? "-", message);
    }

    public void Log(string serverId, string message)
    {
        if (string.IsNullOrWhiteSpace(_logsDirectory))
        {
            return;
        }

        try
        {
            lock (_sync)
            {
                Directory.CreateDirectory(_logsDirectory);
                var line = $"{DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)}Z [{serverId}] {message}{Environment.NewLine}";
                File.AppendAllText(CurrentLogPath, line);
            }
        }
        catch
        {
            // Best-effort logging only.
        }
    }
}
