using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Localee.App.ViewModels;
using Localee.Core.Models;
using Localee.Executors.Ops;
using Localee.Store;
using Xunit;

namespace Localee.App.Tests;

public sealed class MainViewModelLoadTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"localee-app-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task InitializeLoadsWorkspaceAndDefaultsToAllAppsFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_tempDir);
        var wsStore = new JsonWorkspaceStore(paths);
        var ws = new Workspace
        {
            Servers = [new ServerDefinition { Id = "srv-1", Host = "10.0.0.1" }],
            Apps =
            [
                new AppDefinition { Id = "app-a", Name = "App A" },
                new AppDefinition { Id = "app-b", Name = "App B" }
            ],
            Environments =
            [
                new EnvironmentDefinition { Id = "app-a@prod", AppId = "app-a", ServerId = "srv-1", Name = "prod", DeployPath = "/srv/a", Domains = ["a.example.com"] },
                new EnvironmentDefinition { Id = "app-b@prod", AppId = "app-b", ServerId = "srv-1", Name = "prod", DeployPath = "/srv/b", Domains = ["b.example.com"] },
                new EnvironmentDefinition { Id = "app-b@staging", AppId = "app-b", ServerId = "srv-1", Name = "staging", DeployPath = "/srv/b-stg", Domains = ["staging.b.example.com"] }
            ]
        };
        await wsStore.SaveAsync(ws, null, ct);

        await using var runtime = new LocaleeRuntime(_tempDir);
        using var vm = new MainViewModel(runtime, new AppSettings());
        await vm.InitializeAsync();

        Assert.Equal(2, vm.Apps.Count);
        Assert.Equal("app-a", vm.SelectedApp.Id);
        Assert.Single(vm.FilteredEnvironments);
        Assert.Equal("app-a", vm.FilteredEnvironments[0].AppId);
        Assert.NotNull(vm.SelectedEnvironment);
        Assert.Equal("app-a@prod", vm.SelectedEnvironment.Id);
        Assert.Equal("prod", vm.SelectedEnvironment.Name);
        Assert.Contains("2 app(s)", vm.WorkspaceSummaryText, StringComparison.Ordinal);
        Assert.Contains("3 environment(s)", vm.WorkspaceSummaryText, StringComparison.Ordinal);

        // Selecting a specific app filters environments to that app only
        vm.SelectedApp = vm.Apps[1];
        Assert.Equal(2, vm.FilteredEnvironments.Count);
        Assert.All(vm.FilteredEnvironments, e => Assert.Equal("app-b", e.AppId));
        Assert.Equal("prod", vm.SelectedEnvironment.Name);
        Assert.NotEqual("prod", vm.SelectedEnvironment.Id);
        Assert.Equal("staging", vm.PromoteSourceEnvironment.Name);
    }

    [Fact]
    public async Task AutoLoadsLocalRepoEnvAndImportsSensitiveKeysIntoVault()
    {
        var ct = TestContext.Current.CancellationToken;
        var repoDir = Path.Combine(_tempDir, "repo");
        Directory.CreateDirectory(repoDir);
        await File.WriteAllTextAsync(Path.Combine(repoDir, ".env.prod"),
            "APP_ENV=production\nDB_PASSWORD=SuperSecretLocalPass!123\nSITE_URL=https://example.com\nDATABASE_URL=postgres://u:urlpass123@pg/db\n",
            ct);

        var paths = new LocaleePaths(_tempDir);
        var wsStore = new JsonWorkspaceStore(paths);
        await wsStore.SaveAsync(new Workspace
        {
            Servers = [new ServerDefinition { Id = "srv-1", Host = "10.0.0.1" }],
            Apps = [new AppDefinition { Id = "app", Name = "App", LocalRepoPath = repoDir }],
            Environments = [new EnvironmentDefinition { Id = "app@prod", AppId = "app", ServerId = "srv-1", Name = "prod", EnvFile = ".env.prod", DeployPath = "/srv/app" }]
        }, null, ct);

        await using var runtime = new LocaleeRuntime(_tempDir);
        using var vm = new MainViewModel(runtime, new AppSettings());
        await vm.InitializeAsync();

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline &&
               (!vm.EnvVarRows.Any(r => r.Key == "DB_PASSWORD") ||
                !vm.EnvParamsSourceStatus.Contains("local", StringComparison.OrdinalIgnoreCase)))
        {
            await Task.Delay(50, ct);
        }

        Assert.Contains(vm.EnvVarRows, r => r.Key == "APP_ENV" && r.Value == "production" && !r.IsSecretRef);
        Assert.Contains(vm.EnvVarRows, r => r.Key == "SITE_URL" && r.Value == "https://example.com" && !r.IsSecretRef);
        Assert.Contains(vm.EnvVarRows, r => r.Key == "DB_PASSWORD" && r.Value == "${secret:app/prod/DB_PASSWORD}" && r.IsSecretRef);
        Assert.Contains(vm.EnvVarRows, r => r.Key == "DATABASE_URL" && r.Value == "${secret:app/prod/DATABASE_URL}" && r.IsSecretRef);
        Assert.Equal("SuperSecretLocalPass!123", await runtime.Vault.GetSecretAsync("app/prod/DB_PASSWORD", false, ct));
        Assert.Equal("postgres://u:urlpass123@pg/db", await runtime.Vault.GetSecretAsync("app/prod/DATABASE_URL", false, ct));
        Assert.DoesNotContain("SuperSecretLocalPass!123", vm.EnvRenderedPreview, StringComparison.Ordinal);
        Assert.Contains("local", vm.EnvParamsSourceStatus, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CanCreateThenUpdateExistingSecretFromViewModelForm()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_tempDir);
        await using var runtime = new LocaleeRuntime(_tempDir);
        using var vm = new MainViewModel(runtime, new AppSettings());
        await vm.InitializeAsync();

        vm.NewSecretId = "global/TEST_SECRET";
        vm.NewSecretValue = "first-secret-value-123";
        await vm.SaveSecretCommand.ExecuteAsync(null);
        Assert.Equal("first-secret-value-123", await runtime.Vault.GetSecretAsync("global/TEST_SECRET", false, ct));

        vm.SelectedSecret = vm.Secrets.First(s => s.Id == "global/TEST_SECRET");
        vm.LoadSelectedSecretIntoFormCommand.Execute(null);
        Assert.Equal("global/TEST_SECRET", vm.NewSecretId);
        Assert.Equal(string.Empty, vm.NewSecretValue);

        vm.NewSecretDescription = "updated description";
        vm.NewSecretExpiresDays = "30";
        vm.NewSecretValue = "second-secret-value-456";
        await vm.SaveSecretCommand.ExecuteAsync(null);

        Assert.Equal("second-secret-value-456", await runtime.Vault.GetSecretAsync("global/TEST_SECRET", false, ct));
        var meta = (await runtime.Vault.ListMetadataAsync(ct)).Single(m => m.Id == "global/TEST_SECRET");
        Assert.Equal("updated description", meta.Description);
        Assert.NotNull(meta.ExpiresAtUtc);
        Assert.True(meta.Versions.Count >= 2);

        // Metadata-only update keeps existing value when value box is left blank
        vm.NewSecretValue = string.Empty;
        vm.NewSecretDescription = "renamed";
        await vm.SaveSecretCommand.ExecuteAsync(null);
        Assert.Equal("second-secret-value-456", await runtime.Vault.GetSecretAsync("global/TEST_SECRET", false, ct));
        var meta2 = (await runtime.Vault.ListMetadataAsync(ct)).Single(m => m.Id == "global/TEST_SECRET");
        Assert.Equal("renamed", meta2.Description);
    }

    [Fact]
    public async Task CaseInsensitiveWorkspaceJsonLoadsGithubRepoAndApps()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_tempDir);
        paths.EnsureDirectories();
        var json = """
            {
              "schemaVersion": 1,
              "servers": [{ "id": "s1", "host": "10.0.0.1" }],
              "apps": [{ "id": "myapp", "name": "My App", "githubRepo": "lans-untout/myapp" }],
              "environments": [{ "id": "myapp@prod", "appId": "myapp", "serverId": "s1", "deployPath": "/srv/myapp" }]
            }
            """;
        await File.WriteAllTextAsync(paths.WorkspacePath, json, ct);

        var store = new JsonWorkspaceStore(paths);
        var loaded = await store.LoadAsync(ct);
        Assert.Single(loaded.Apps);
        Assert.Equal("lans-untout/myapp", loaded.Apps[0].GitHubRepo);
    }

    [Fact]
    public async Task AppLockRequiresPasswordAtStartupAndAfterLock()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var runtime = new LocaleeRuntime(_tempDir);
        using var vm = new MainViewModel(runtime, new AppSettings());
        vm.BeginLocked();

        Assert.True(vm.IsLocked);
        Assert.True(vm.IsAuthSetupRequired);
        Assert.False(await vm.SubmitAuthAsync("short", "short"));
        Assert.False(await vm.SubmitAuthAsync("Secret#123", "Different#123"));
        Assert.True(vm.IsLocked);

        Assert.True(await vm.SubmitAuthAsync("Secret#123", "Secret#123"));
        Assert.False(vm.IsLocked);
        Assert.False(vm.IsAuthSetupRequired);
        Assert.True(vm.IsVaultUnlocked);

        vm.LockApp("inactivity test");
        Assert.True(vm.IsLocked);
        Assert.False(vm.IsVaultUnlocked);
        Assert.False(await vm.SubmitAuthAsync("Wrong#123"));
        Assert.True(vm.IsLocked);
        Assert.True(await vm.SubmitAuthAsync("Secret#123"));
        Assert.False(vm.IsLocked);
        Assert.True(vm.IsVaultUnlocked);
        Assert.True(await runtime.AppLock.VerifyPasswordAsync("Secret#123", ct));
    }

    [Fact]
    public async Task ReleaseBoardShowsAllEnvironmentsDeployedVersionsAndDeploySheet()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_tempDir);
        var wsStore = new JsonWorkspaceStore(paths);
        await wsStore.SaveAsync(new Workspace
        {
            Servers = [new ServerDefinition { Id = "srv-1", Host = "10.0.0.1" }],
            Apps = [new AppDefinition { Id = "app-a", Name = "App A", GitHubRepo = "lans-untout/app-a" }],
            Environments =
            [
                new EnvironmentDefinition
                {
                    Id = "app-a@prod",
                    AppId = "app-a",
                    ServerId = "srv-1",
                    Name = "prod",
                    CurrentRelease = new ReleaseRecord
                    {
                        Tag = "v1.4.2",
                        Digests = new Dictionary<string, string> { ["api"] = "sha256:11112222333344445555666677778888" },
                        DeployedAtUtc = DateTimeOffset.UtcNow.AddDays(-2)
                    },
                    ReleaseHistory = [new ReleaseRecord { Tag = "v1.4.1" }]
                },
                new EnvironmentDefinition
                {
                    Id = "app-a@staging",
                    AppId = "app-a",
                    ServerId = "srv-1",
                    Name = "staging",
                    CurrentRelease = new ReleaseRecord
                    {
                        Tag = "v1.5.0-rc.1",
                        Digests = new Dictionary<string, string> { ["api"] = "sha256:99990000111122223333444455556666" },
                        DeployedAtUtc = DateTimeOffset.UtcNow.AddHours(-5)
                    },
                    ReleaseHistory = [new ReleaseRecord { Tag = "v1.4.2" }]
                }
            ]
        }, null, ct);

        await using var runtime = new LocaleeRuntime(_tempDir);
        using var vm = new MainViewModel(runtime, new AppSettings());
        await vm.InitializeAsync();

        Assert.Equal(2, vm.ReleaseEnvironments.Count);
        var prod = vm.ReleaseEnvironments.Single(e => e.Name == "prod");
        Assert.Equal("v1.4.2", prod.DeployedTag);
        Assert.StartsWith("sha256:", prod.DigestText, StringComparison.Ordinal);
        Assert.True(prod.CanRollback);
        Assert.Contains("v1.4.1", prod.RollbackText, StringComparison.Ordinal);

        Assert.Contains(vm.ReleaseVersionRows, r => r.Tag == "v1.4.2");
        Assert.Contains(vm.ReleaseVersionRows, r => r.Tag == "v1.5.0-rc.1");
        var v142Row = vm.ReleaseVersionRows.Single(r => r.Tag == "v1.4.2");
        Assert.True(v142Row.Cells.Single(c => c.EnvName == "prod").IsDeployed);
        Assert.False(v142Row.Cells.Single(c => c.EnvName == "staging").IsDeployed);

        vm.SelectDeployCellCommand.Execute(v142Row.Cells.Single(c => c.EnvName == "staging"));
        Assert.True(vm.IsDeploySheetVisible);
        Assert.Equal("staging", vm.SheetEnvName);
        Assert.Equal("v1.4.2", vm.SheetTargetTag);
        Assert.Contains("→", vm.SheetFlowText, StringComparison.Ordinal);
        Assert.True(vm.IsSheetConfigDiffAvailable);
        Assert.Equal("app-a@prod", vm.SheetPromotionSourceEnvId);

        vm.VersionSearchText = "v1.4";
        Assert.Single(vm.VisibleReleaseVersions);
        Assert.Equal("v1.4.2", vm.VisibleReleaseVersions[0].Tag);
        vm.VersionSearchText = string.Empty;
        Assert.Equal(2, vm.VisibleReleaseVersions.Count);

        vm.CloseDeploySheetCommand.Execute(null);
        Assert.False(vm.IsDeploySheetVisible);

        var stagingCard = vm.ReleaseEnvironments.Single(e => e.Name == "staging");
        vm.SelectReleaseEnvironmentCommand.Execute(stagingCard);
        Assert.Equal("staging", vm.SelectedEnvironment.Name);
        Assert.True(vm.ReleaseEnvironments.Single(e => e.Name == "staging").IsSelected);
    }

    [Fact]
    public async Task GitHubTokenIsStoredGloballyInVaultForAllApps()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_tempDir);
        var wsStore = new JsonWorkspaceStore(paths);
        await wsStore.SaveAsync(new Workspace
        {
            Servers = [new ServerDefinition { Id = "srv-1", Host = "10.0.0.1" }],
            Apps = [new AppDefinition { Id = "app-a", Name = "App A", GitHubRepo = "lans-untout/app-a" }],
            Environments = [new EnvironmentDefinition { Id = "app-a@prod", AppId = "app-a", ServerId = "srv-1", Name = "prod", DeployPath = "/srv/a" }]
        }, null, ct);

        await using var runtime = new LocaleeRuntime(_tempDir);
        using var vm = new MainViewModel(runtime, new AppSettings());
        await vm.InitializeAsync();

        vm.OpenAppSettingsCommand.Execute(null);
        Assert.True(vm.IsAppSettingsOpen);
        Assert.False(await vm.SaveGitHubTokenAsync(string.Empty));
        Assert.True(await vm.SaveGitHubTokenAsync("classic-pat-123"));

        Assert.Equal("classic-pat-123", await runtime.Vault.GetSecretAsync("global/GITHUB_TOKEN", false, ct));
        Assert.Contains("global/GITHUB_TOKEN", vm.AppCredentialsStatus, StringComparison.Ordinal);
        Assert.Contains("Saved", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);

        vm.CloseAppSettingsCommand.Execute(null);
        Assert.False(vm.IsAppSettingsOpen);
    }

    [Fact]
    public async Task SelectingAppWithoutEnvironmentsClearsReleaseBoard()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_tempDir);
        var wsStore = new JsonWorkspaceStore(paths);
        await wsStore.SaveAsync(new Workspace
        {
            Servers = [new ServerDefinition { Id = "srv-1", Host = "10.0.0.1" }],
            Apps =
            [
                new AppDefinition { Id = "app-a", Name = "App A" },
                new AppDefinition { Id = "untout-yeux", Name = "untout-yeux" }
            ],
            Environments =
            [
                new EnvironmentDefinition { Id = "app-a@prod", AppId = "app-a", ServerId = "srv-1", Name = "prod", DeployPath = "/srv/a" }
            ]
        }, null, ct);

        await using var runtime = new LocaleeRuntime(_tempDir);
        using var vm = new MainViewModel(runtime, new AppSettings());
        await vm.InitializeAsync();
        Assert.NotEmpty(vm.ReleaseEnvironments);

        vm.SelectedApp = vm.Apps.Single(a => a.Id == "untout-yeux");

        Assert.Null(vm.SelectedEnvironment);
        Assert.Empty(vm.ReleaseEnvironments);
        Assert.Empty(vm.VisibleReleaseVersions);
        Assert.Contains("untout-yeux", vm.ReleaseAppTitle, StringComparison.Ordinal);
        Assert.Contains("No environments", vm.ReleaseBoardStatus, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_tempDir))
        {
            return;
        }

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
                return;
            }
            catch (IOException)
            {
                System.Threading.Thread.Sleep(50);
            }
        }
    }
}
