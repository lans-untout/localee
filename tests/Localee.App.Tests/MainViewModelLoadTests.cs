using System;
using System.IO;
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

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
