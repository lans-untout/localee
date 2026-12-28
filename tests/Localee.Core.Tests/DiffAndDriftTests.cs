using System.Collections.Generic;
using System.Linq;
using Localee.Core.Diff;
using Localee.Core.Models;
using Xunit;

namespace Localee.Core.Tests;

public sealed class DiffAndDriftTests
{
    [Fact]
    public void DotEnvPreservesCommentsAndUpdatesKeys()
    {
        var src = "# Header\nAPP_ENV=staging\nDB_PASS=\"old pass\"\n";
        var doc = DotEnvDocument.Parse(src);
        doc.Set("APP_ENV", "prod");
        doc.Set("NEW_KEY", "val");

        var rendered = doc.Render();
        Assert.Contains("# Header", rendered);
        Assert.Contains("APP_ENV=prod", rendered);
        Assert.Contains("NEW_KEY=val", rendered);

        var map = DotEnvDocument.Parse(rendered).ToDictionary();
        Assert.Equal("prod", map["APP_ENV"]);
        Assert.Equal("old pass", map["DB_PASS"]);
        Assert.Equal("val", map["NEW_KEY"]);
    }

    [Fact]
    public void UnifiedDiffDetectsChangesAndProducesHunks()
    {
        var diff = UnifiedDiffBuilder.Build(".env.prod", "A=1\nB=2\nC=3\n", "A=1\nB=20\nC=3\nD=4\n");
        Assert.True(diff.HasChanges);
        Assert.Contains("-B=2", diff.UnifiedDiff);
        Assert.Contains("+B=20", diff.UnifiedDiff);
        Assert.Contains("+D=4", diff.UnifiedDiff);
        Assert.NotEqual(diff.OldHashSha256, diff.NewHashSha256);
    }

    [Fact]
    public void CrossEnvDiffFlagsMissingKeysAndMasksSecrets()
    {
        var staging = new EnvironmentDefinition
        {
            Id = "app@staging",
            Settings = new EnvironmentSettings
            {
                EnvVars = new()
                {
                    ["APP_ENV"] = "staging",
                    ["NEW_FEATURE_FLAG"] = "true",
                    ["API_SECRET"] = "plaintext-secret-value"
                }
            }
        };
        var prod = new EnvironmentDefinition
        {
            Id = "app@prod",
            Settings = new EnvironmentSettings
            {
                EnvVars = new()
                {
                    ["APP_ENV"] = "prod",
                    ["API_SECRET"] = "${secret:app/prod/API_SECRET}"
                }
            }
        };

        var report = CrossEnvDiffAnalyzer.Compare(staging, prod);
        Assert.True(report.HasMissingInTarget);
        Assert.Contains(report.Items, i => i.Key == "NEW_FEATURE_FLAG" && i.Status == "MissingInTarget");
        var secretItem = report.Items.Single(i => i.Key == "API_SECRET");
        Assert.Equal("••••••••", secretItem.SourceValueMasked);
        Assert.Equal("${secret:app/prod/API_SECRET}", secretItem.TargetValueMasked);
    }

    [Fact]
    public void DriftAnalyzerDetectsDigestsConfigsMissingOrphansAndTimers()
    {
        var env = new EnvironmentDefinition
        {
            Id = "kissidougou@prod",
            Services =
            [
                new ServiceDefinition { Name = "api", ContainerName = "k-api" },
                new ServiceDefinition { Name = "worker", ContainerName = "k-worker" }
            ]
        };
        var release = new ReleaseRecord
        {
            Tag = "v1.0",
            Digests = new() { ["api"] = "sha256:aaa" },
            ConfigHashes = new() { [".env.prod"] = "sha256:111" }
        };
        var live = new[]
        {
            new ContainerStatus { Service = "api", Name = "k-api", State = "running", ImageDigest = "sha256:bbb" },
            new ContainerStatus { Service = "debug", Name = "k-debug", State = "running" }
        };
        var hashes = new Dictionary<string, string> { [".env.prod"] = "sha256:222" };
        var timers = new[] { new TimerStatus { UnitName = "localee-backup.timer", Installed = true, IsStale = true } };

        var report = DriftAnalyzer.Analyze(env, release, live, hashes, timers);

        Assert.True(report.HasDrift);
        Assert.Contains(report.Items, i => i.Category == DriftCategory.ImageDigestMismatch && i.Subject == "api");
        Assert.Contains(report.Items, i => i.Category == DriftCategory.MissingContainer && i.Subject == "worker");
        Assert.Contains(report.Items, i => i.Category == DriftCategory.OrphanContainer && i.Subject == "k-debug");
        Assert.Contains(report.Items, i => i.Category == DriftCategory.ConfigFileChanged && i.Subject == ".env.prod");
        Assert.Contains(report.Items, i => i.Category == DriftCategory.TimerDrift);
    }

    [Fact]
    public void TopologicalSortOrdersDependenciesBeforeDependents()
    {
        var infra = new AppDefinition { Id = "untout-infra" };
        var app = new AppDefinition { Id = "kissidougou", DependsOnAppIds = ["untout-infra"] };
        var sorted = SettingsSchemaValidator.TopologicalSortApps([app, infra]);

        Assert.Equal("untout-infra", sorted[0].Id);
        Assert.Equal("kissidougou", sorted[1].Id);
    }

    [Fact]
    public void ValidatesComposeYaml()
    {
        Assert.True(SettingsSchemaValidator.TryValidateComposeYaml("services:\n  web:\n    image: nginx:alpine\n", out _));
        Assert.False(SettingsSchemaValidator.TryValidateComposeYaml("version: '3'\n", out var err));
        Assert.Contains("services", err);
    }
}
