using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Localee.Store;

public sealed class LocaleePaths
{
    public string RootDirectory { get; }
    public string WorkspacePath => Path.Combine(RootDirectory, "workspace.json");
    public string VaultPath => Path.Combine(RootDirectory, "secrets.vault");
    public string SettingsPath => Path.Combine(RootDirectory, "settings.json");
    public string AuthPath => Path.Combine(RootDirectory, "auth.json");
    public string RunsDirectory => Path.Combine(RootDirectory, "runs");
    public string AuditPath => Path.Combine(RunsDirectory, "audit.jsonl");
    public string BackupsDirectory => Path.Combine(RootDirectory, "backups");
    public string LogsDirectory => Path.Combine(RootDirectory, "logs");
    public string SelfBackupsDirectory => Path.Combine(RootDirectory, "self-backups");

    public LocaleePaths(string rootDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(rootDirectory))
        {
            RootDirectory = Path.GetFullPath(rootDirectory);
        }
        else
        {
            var envHome = Environment.GetEnvironmentVariable("LOCALEE_HOME");
            if (!string.IsNullOrWhiteSpace(envHome))
            {
                RootDirectory = Path.GetFullPath(envHome);
            }
            else
            {
                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(localAppData))
                {
                    localAppData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                }

                RootDirectory = Path.Combine(localAppData, "Localee");
            }
        }
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(RunsDirectory);
        Directory.CreateDirectory(BackupsDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(SelfBackupsDirectory);
    }
}

public static class StoreJson
{
    public static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static readonly JsonSerializerOptions Compact = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };
}

public static class AtomicFileStore
{
    public static async Task WriteAllBytesAtomicAsync(string targetPath, byte[] bytes, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmpPath = $"{targetPath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        var prevPath = $"{targetPath}.prev";

        try
        {
            await using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(targetPath))
            {
                File.Replace(tmpPath, targetPath, prevPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tmpPath, targetPath, overwrite: true);
            }
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try
                {
                    File.Delete(tmpPath);
                }
                catch
                {
                    // Best-effort temp cleanup
                }
            }
        }
    }

    public static Task WriteAllTextAtomicAsync(string targetPath, string content, CancellationToken ct = default)
    {
        return WriteAllBytesAtomicAsync(targetPath, Encoding.UTF8.GetBytes(content), ct);
    }
}

/// <summary>
/// Cross-process lock ensuring Localee.App and Localee.Cli serialize writes to the same store files.
/// </summary>
public sealed class CrossProcessLock : IDisposable
{
    private readonly FileStream _lockStream;
    private readonly Mutex _mutex;
    private bool _disposed;

    private CrossProcessLock(Mutex mutex, FileStream lockStream)
    {
        _mutex = mutex;
        _lockStream = lockStream;
    }

    public static CrossProcessLock Acquire(string rootDirectory, string lockKey, TimeSpan? timeout = null)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(15);
        Directory.CreateDirectory(rootDirectory);

        if (OperatingSystem.IsWindows())
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{rootDirectory}|{lockKey}")))[..16];
            var mutex = new Mutex(initiallyOwned: false, name: $@"Local\Localee.{lockKey}.{hash}");
            try
            {
                var acquired = false;
                try
                {
                    acquired = mutex.WaitOne(wait);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!acquired)
                {
                    mutex.Dispose();
                    throw new TimeoutException($"Timed out acquiring cross-process lock '{lockKey}'.");
                }

                return new CrossProcessLock(mutex, null);
            }
            catch
            {
                mutex.Dispose();
                throw;
            }
        }

        var lockFilePath = Path.Combine(rootDirectory, $".{lockKey}.lock");
        var deadline = DateTimeOffset.UtcNow + wait;
        while (true)
        {
            try
            {
                var stream = new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return new CrossProcessLock(null, stream);
            }
            catch (IOException)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw new TimeoutException($"Timed out acquiring file lock '{lockKey}'.");
                }

                Thread.Sleep(25);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_mutex is not null)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if already released
            }

            _mutex.Dispose();
        }

        _lockStream?.Dispose();
    }
}
