using System;
using Localee.Core.Models;
using Localee.Core.Security;
using Xunit;

namespace Localee.Core.Tests;

public sealed class SecretLifecycleTests
{
    [Fact]
    public void ExtractsAndResolvesSecretReferences()
    {
        var template = "postgres://app:${secret:kissidougou/prod/DB_PASS}@pg/db?token=${secret:global/MISSING}";
        var ids = SecretReferences.ExtractAllIds(template);
        Assert.Equal(2, ids.Count);

        var resolved = SecretReferences.ResolveString(
            template,
            id => id == "kissidougou/prod/DB_PASS" ? "s3cr3t!" : null,
            out var missing,
            out var values);

        Assert.Contains("postgres://app:s3cr3t!@pg/db", resolved);
        Assert.Single(missing);
        Assert.Equal("global/MISSING", missing[0]);
        Assert.Equal("s3cr3t!", values["kissidougou/prod/DB_PASS"]);
    }

    [Fact]
    public void GeneratesHighEntropySecrets()
    {
        var s1 = SecretGenerator.Generate(40, SecretCharset.UrlSafe);
        var s2 = SecretGenerator.Generate(40, SecretCharset.UrlSafe);
        var b64 = SecretGenerator.GenerateBase64Url(32);

        Assert.Equal(40, s1.Length);
        Assert.NotEqual(s1, s2);
        Assert.True(b64.Length >= 40);
        Assert.DoesNotContain('+', b64);
        Assert.DoesNotContain('/', b64);
    }

    [Fact]
    public void FindsWhereSecretsAreUsedAndExpiringAlerts()
    {
        var ws = new Workspace
        {
            Servers = [new ServerDefinition { Id = "srv-1", PassphraseSecretRef = "${secret:global/SSH_PASS}" }],
            Environments =
            [
                new EnvironmentDefinition
                {
                    Id = "kissidougou@prod",
                    GhcrTokenSecretRef = "${secret:global/GHCR_PAT}",
                    Settings = new EnvironmentSettings
                    {
                        EnvVars = new() { ["DATABASE_URL"] = "postgres://u:${secret:kissidougou/prod/DB}@pg/db" }
                    }
                },
                new EnvironmentDefinition
                {
                    Id = "silatigui@prod",
                    GhcrTokenSecretRef = "${secret:global/GHCR_PAT}"
                }
            ]
        };

        var ghcrUsages = SecretLifecycleAnalyzer.FindWhereUsed(ws, filterSecretId: "global/GHCR_PAT");
        Assert.Equal(2, ghcrUsages.Count);

        var now = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var metas = new[]
        {
            new SecretMetadata { Id = "global/GHCR_PAT", ExpiresAtUtc = now.AddDays(5) },
            new SecretMetadata { Id = "global/OLD_PAT", ExpiresAtUtc = now.AddDays(-2) },
            new SecretMetadata { Id = "global/LONG_LIVED", ExpiresAtUtc = now.AddDays(120) }
        };

        var alerts = SecretLifecycleAnalyzer.FindExpiringSecrets(metas, now, warnDays: 30);
        Assert.Equal(2, alerts.Count);
        Assert.True(alerts[0].IsExpired);
        Assert.Equal("global/OLD_PAT", alerts[0].SecretId);
        Assert.Equal("global/GHCR_PAT", alerts[1].SecretId);
    }
}
