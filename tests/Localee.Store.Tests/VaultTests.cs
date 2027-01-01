using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Security;
using Xunit;

namespace Localee.Store.Tests;

public sealed class VaultTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"localee-vault-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task DpapiOnlyModeRoundTripsSecretsAndMetadata()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_tempDir);
        var runStore = new JsonlRunStore(paths);

        using (var vault = new EncryptedSecretVault(paths, runStore))
        {
            await vault.InitializeAsync(VaultMode.DpapiOnly, ct: ct);
            await vault.SetSecretAsync(
                "kissidougou/prod/DB_PASSWORD",
                "SuperSecretDbPass!99",
                new SecretMetadata { Id = "kissidougou/prod/DB_PASSWORD", Scope = "env:kissidougou@prod" },
                "initial",
                ct);
            await vault.SetSecretAsync("kissidougou/prod/DB_PASSWORD", "RotatedDbPass!100", versionNote: "rotated", ct: ct);
        }

        // Verify disk file does not contain plaintext
        var rawDisk = await File.ReadAllTextAsync(paths.VaultPath, ct);
        Assert.DoesNotContain("RotatedDbPass!100", rawDisk);
        Assert.DoesNotContain("SuperSecretDbPass!99", rawDisk);

        // Reopen and verify unlock + reveal audit
        using (var vault2 = new EncryptedSecretVault(paths, runStore))
        {
            Assert.False(vault2.IsUnlocked);
            Assert.True(await vault2.UnlockAsync(ct: ct));

            var val = await vault2.GetSecretAsync("kissidougou/prod/DB_PASSWORD", recordRevealAudit: true, ct: ct);
            Assert.Equal("RotatedDbPass!100", val);

            var metas = await vault2.ListMetadataAsync(ct);
            Assert.Single(metas);
            Assert.Equal(2, metas[0].Versions.Count);

            var redactor = new SecretRedactor();
            await vault2.PopulateRedactorAsync(redactor, ct);
            Assert.DoesNotContain("RotatedDbPass!100", redactor.Redact("leak=RotatedDbPass!100"));

            vault2.Lock();
            Assert.False(vault2.IsUnlocked);
            await Assert.ThrowsAsync<InvalidOperationException>(() => vault2.GetSecretAsync("kissidougou/prod/DB_PASSWORD", ct: ct));
        }

        var audits = await runStore.ListAuditAsync(50, ct);
        Assert.Contains(audits, a => a.Action == "SecretRevealed" && a.Details.Contains("kissidougou/prod/DB_PASSWORD", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MasterPasswordModeRejectsWrongPasswordAndTamperedCiphertext()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_tempDir);

        using (var vault = new EncryptedSecretVault(paths))
        {
            await vault.InitializeAsync(VaultMode.DpapiAndMasterPassword, "MyStrongMasterPass#1", ct);
            await vault.SetSecretAsync("global/GHCR_PAT", "ghp_0123456789abcdefghij0123456789abcdef", ct: ct);
        }

        using (var vault2 = new EncryptedSecretVault(paths))
        {
            Assert.False(await vault2.UnlockAsync("WrongPassword", ct));
            Assert.False(vault2.IsUnlocked);

            Assert.True(await vault2.UnlockAsync("MyStrongMasterPass#1", ct));
            Assert.Equal("ghp_0123456789abcdefghij0123456789abcdef", await vault2.GetSecretAsync("global/GHCR_PAT", ct: ct));

            await vault2.ChangeMasterPasswordAsync("MyStrongMasterPass#1", "NewMasterPass#2", ct);
        }

        using (var vault3 = new EncryptedSecretVault(paths))
        {
            Assert.False(await vault3.UnlockAsync("MyStrongMasterPass#1", ct));
            Assert.True(await vault3.UnlockAsync("NewMasterPass#2", ct));
        }

        // Tamper with ciphertext -> GCM auth tag must reject
        var json = await File.ReadAllTextAsync(paths.VaultPath, ct);
        var idx = json.IndexOf("\"ciphertext\": \"", StringComparison.Ordinal) + 15;
        var tamperedChar = json[idx] == 'A' ? 'B' : 'A';
        var tampered = string.Concat(json.AsSpan(0, idx), tamperedChar.ToString(), json.AsSpan(idx + 1));
        await File.WriteAllTextAsync(paths.VaultPath, tampered, ct);

        using (var vault4 = new EncryptedSecretVault(paths))
        {
            Assert.False(await vault4.UnlockAsync("NewMasterPass#2", ct));
        }
    }

    [Fact]
    public async Task AppLockServiceHashesPasswordAndVerifiesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_tempDir);
        var lockService = new AppLockService(paths);

        Assert.False(lockService.HasPassword);
        await Assert.ThrowsAsync<ArgumentException>(() => lockService.SetPasswordAsync("12345", ct));

        await lockService.SetPasswordAsync("CorrectHorse#1", ct);
        Assert.True(lockService.HasPassword);

        var raw = await File.ReadAllTextAsync(paths.AuthPath, ct);
        Assert.DoesNotContain("CorrectHorse#1", raw, StringComparison.Ordinal);
        Assert.True(await lockService.VerifyPasswordAsync("CorrectHorse#1", ct));
        Assert.False(await lockService.VerifyPasswordAsync("wrong-password", ct));
        Assert.False(await lockService.VerifyPasswordAsync(string.Empty, ct));

        var reloaded = new AppLockService(paths);
        Assert.True(await reloaded.VerifyPasswordAsync("CorrectHorse#1", ct));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
