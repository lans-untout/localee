using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Localee.Store;

/// <summary>
/// Stores a salted PBKDF2-SHA512 hash of the app lock password used to authenticate
/// the desktop app at startup and after inactivity.
/// </summary>
public sealed class AppLockService
{
    private const int DefaultIterations = 600_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    private readonly LocaleePaths _paths;

    public AppLockService(LocaleePaths paths)
    {
        _paths = paths;
    }

    public bool HasPassword => File.Exists(_paths.AuthPath);

    public async Task SetPasswordAsync(string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 6)
        {
            throw new ArgumentException("Password must be at least 6 characters.", nameof(password));
        }

        _paths.EnsureDirectories();
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = DeriveHash(password, salt, DefaultIterations, HashBytes);
        try
        {
            var record = new AppLockRecord
            {
                SchemaVersion = 1,
                Algorithm = "PBKDF2-SHA512",
                Iterations = DefaultIterations,
                Salt = Convert.ToBase64String(salt),
                Hash = Convert.ToBase64String(hash)
            };

            using (CrossProcessLock.Acquire(_paths.RootDirectory, "applock"))
            {
                var json = JsonSerializer.Serialize(record, StoreJson.Indented);
                await AtomicFileStore.WriteAllTextAtomicAsync(_paths.AuthPath, json, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    public async Task<bool> VerifyPasswordAsync(string password, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(password) || !File.Exists(_paths.AuthPath))
        {
            return false;
        }

        AppLockRecord record;
        try
        {
            var json = await File.ReadAllTextAsync(_paths.AuthPath, ct).ConfigureAwait(false);
            record = JsonSerializer.Deserialize<AppLockRecord>(json, StoreJson.Indented);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return false;
        }

        if (record is null || string.IsNullOrWhiteSpace(record.Salt) || string.IsNullOrWhiteSpace(record.Hash))
        {
            return false;
        }

        byte[] salt;
        byte[] expected;
        try
        {
            salt = Convert.FromBase64String(record.Salt);
            expected = Convert.FromBase64String(record.Hash);
        }
        catch (FormatException)
        {
            return false;
        }

        var iterations = record.Iterations > 0 ? record.Iterations : DefaultIterations;
        var actual = DeriveHash(password, salt, iterations, expected.Length);
        try
        {
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(actual);
        }
    }

    private static byte[] DeriveHash(string password, byte[] salt, int iterations, int length)
    {
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, iterations, HashAlgorithmName.SHA512, length);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    private sealed class AppLockRecord
    {
        public int SchemaVersion { get; set; } = 1;
        public string Algorithm { get; set; } = "PBKDF2-SHA512";
        public int Iterations { get; set; } = DefaultIterations;
        public string Salt { get; set; } = string.Empty;
        public string Hash { get; set; } = string.Empty;
    }
}
