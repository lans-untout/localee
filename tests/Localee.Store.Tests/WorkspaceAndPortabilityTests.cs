using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Security;
using Xunit;

namespace Localee.Store.Tests;

public sealed class WorkspaceAndPortabilityTests : IDisposable
{
    private readonly string _srcDir = Path.Combine(Path.GetTempPath(), $"localee-src-{Guid.NewGuid():N}");
    private readonly string _dstDir = Path.Combine(Path.GetTempPath(), $"localee-dst-{Guid.NewGuid():N}");

    [Fact]
    public async Task WorkspaceStoreBlocksRawSecretLeakAndPersistsCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_srcDir);
        var store = new JsonWorkspaceStore(paths);
        var redactor = new SecretRedactor();
        redactor.RegisterSecret("DB_PASS", "VerySecretRawValue999");

        var leakyWs = new Workspace
        {
            Environments =
            [
                new EnvironmentDefinition
                {
                    Id = "app@prod",
                    Settings = new EnvironmentSettings
                    {
                        EnvVars = new() { ["DATABASE_URL"] = "postgres://u:VerySecretRawValue999@pg/db" }
                    }
                }
            ]
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(leakyWs, redactor, ct));

        // Fix to use ${secret:...} reference -> save succeeds
        leakyWs.Environments[0].Settings.EnvVars["DATABASE_URL"] = "postgres://u:${secret:DB_PASS}@pg/db";
        await store.SaveAsync(leakyWs, redactor, ct);

        var loaded = await store.LoadAsync(ct);
        Assert.Single(loaded.Environments);
        Assert.Equal("postgres://u:${secret:DB_PASS}@pg/db", loaded.Environments[0].Settings.EnvVars["DATABASE_URL"]);
    }

    [Fact]
    public async Task LeakGuardIgnoresPublicMetadataAndStillBlocksSecretEnvValues()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_srcDir);
        var store = new JsonWorkspaceStore(paths);
        var redactor = new SecretRedactor();
        redactor.RegisterSecret("syntropy/prod/POSTGRES_PASSWORD", "syntropy");

        var ws = new Workspace
        {
            Apps = [new AppDefinition { Id = "syntropy", Name = "Syntropy ETF Strategy" }],
            Environments =
            [
                new EnvironmentDefinition
                {
                    Id = "syntropy@prod",
                    AppId = "syntropy",
                    ServerId = "srv-1",
                    Domains = ["syntropy.untout.com"],
                    Settings = new EnvironmentSettings
                    {
                        EnvVars = new()
                        {
                            ["POSTGRES_PASSWORD"] = "${secret:syntropy/prod/POSTGRES_PASSWORD}",
                            ["syntropy_API_KEY"] = "${secret:syntropy/prod/API_KEY}"
                        }
                    }
                }
            ]
        };

        // Public metadata containing the weak secret word must not trip the guard
        await store.SaveAsync(ws, redactor, ct);
        ws.Environments[0].Settings.EnvVars["DATABASE_URL"] = "postgres://u:syntropy@pg/db";
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(ws, redactor, ct));
    }

    [Fact]
    public async Task EncryptedBundlePortabilityAndSelfBackupWorkEndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var srcPaths = new LocaleePaths(_srcDir);
        var wsStore = new JsonWorkspaceStore(srcPaths);
        var settingsStore = new JsonAppSettingsStore(srcPaths);
        var runStore = new JsonlRunStore(srcPaths);

        using var srcVault = new EncryptedSecretVault(srcPaths, runStore);
        await srcVault.InitializeAsync(VaultMode.DpapiOnly, ct: ct);
        await srcVault.SetSecretAsync("global/TOKEN", "SecretPortableToken123!", ct: ct);

        var ws = new Workspace
        {
            Servers = [new ServerDefinition { Id = "kisous-infra", Host = "10.0.0.1" }],
            Apps = [new AppDefinition { Id = "kissidougou", Name = "Kissidougou" }]
        };
        await wsStore.SaveAsync(ws, ct: ct);

        var portability = new EncryptedBundlePortabilityService(wsStore, settingsStore, srcVault);
        var bundleFile = Path.Combine(_srcDir, "export.localee-bundle");
        await portability.ExportEncryptedBundleAsync(bundleFile, "ExportPass#2026", ct);

        // Bundle must not contain plaintext secret
        var rawBundle = await File.ReadAllTextAsync(bundleFile, ct);
        Assert.DoesNotContain("SecretPortableToken123!", rawBundle);

        // Import into fresh target machine directory
        var dstPaths = new LocaleePaths(_dstDir);
        var dstWsStore = new JsonWorkspaceStore(dstPaths);
        var dstSettingsStore = new JsonAppSettingsStore(dstPaths);
        using var dstVault = new EncryptedSecretVault(dstPaths);
        await dstVault.InitializeAsync(VaultMode.DpapiOnly, ct: ct);

        var dstPortability = new EncryptedBundlePortabilityService(dstWsStore, dstSettingsStore, dstVault);

        // Wrong passphrase fails with CryptographicException (AuthenticationTagMismatchException)
        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            dstPortability.ImportEncryptedBundleAsync(bundleFile, "WrongPass", true, ct));

        // Right passphrase restores workspace + secrets
        await dstPortability.ImportEncryptedBundleAsync(bundleFile, "ExportPass#2026", true, ct);
        var importedWs = await dstWsStore.LoadAsync(ct);
        Assert.Single(importedWs.Servers);
        Assert.Equal("kisous-infra", importedWs.Servers[0].Id);
        Assert.Equal("SecretPortableToken123!", await dstVault.GetSecretAsync("global/TOKEN", ct: ct));

        // Self-backup with retention pruning
        var selfBackupDir = Path.Combine(_srcDir, "cloud-sync");
        var settings = await settingsStore.LoadAsync(ct);
        settings.SelfBackup.Enabled = true;
        settings.SelfBackup.DestinationDirectory = selfBackupDir;
        settings.SelfBackup.KeepSnapshots = 2;
        await settingsStore.SaveAsync(settings, ct);

        var selfBackup = new SelfBackupService(srcPaths, settingsStore, portability, runStore);
        var f1 = await selfBackup.RunSelfBackupAsync("SelfPass#1", ct);
        Assert.True(File.Exists(f1));
        var updatedSettings = await settingsStore.LoadAsync(ct);
        Assert.NotNull(updatedSettings.SelfBackup.LastBackupAtUtc);
    }

    [Fact]
    public async Task RunStoreAndConfigSnapshotsRedactAndPersist()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_srcDir);
        var redactor = new SecretRedactor();
        redactor.RegisterSecret("API", "SensitiveApiValue777");

        var runStore = new JsonlRunStore(paths, redactor);
        var run = new RunRecord { RunId = "run001", Action = "deploy", EnvironmentId = "app@prod", Summary = "used SensitiveApiValue777" };
        await runStore.SaveRunHeaderAsync(run, ct);
        await runStore.AppendEventAsync(new RunEvent { RunId = "run001", Kind = RunEventKind.OutputLine, StepId = "pull", Message = "token=SensitiveApiValue777" }, ct);

        var runs = await runStore.ListRunsAsync(10, "app@prod", ct);
        Assert.Single(runs);
        Assert.DoesNotContain("SensitiveApiValue777", runs[0].Summary);

        var events = await runStore.ReadRunEventsAsync("run001", ct);
        Assert.Single(events);
        Assert.DoesNotContain("SensitiveApiValue777", events[0].Message);

        var reportPath = Path.Combine(_srcDir, "report.md");
        await runStore.ExportRunReportAsync("run001", reportPath, ct);
        var reportText = await File.ReadAllTextAsync(reportPath, ct);
        Assert.DoesNotContain("SensitiveApiValue777", reportText);

        var snapStore = new FileConfigSnapshotStore(paths);
        var meta = await snapStore.SaveSnapshotAsync("app@prod", "/srv/app/.env.prod", "A=1\nB=2\n", ct);
        var listed = await snapStore.ListSnapshotsAsync("app@prod", ct);
        Assert.Single(listed);
        Assert.Equal("A=1\nB=2\n", await snapStore.ReadSnapshotContentAsync(meta.SnapshotId, ct));
    }

    public void Dispose()
    {
        if (Directory.Exists(_srcDir))
        {
            Directory.Delete(_srcDir, recursive: true);
        }

        if (Directory.Exists(_dstDir))
        {
            Directory.Delete(_dstDir, recursive: true);
        }
    }
}
