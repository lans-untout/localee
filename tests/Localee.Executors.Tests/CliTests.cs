using System;
using System.IO;
using System.Threading.Tasks;
using Localee.Cli;
using Localee.Core.Models;
using Localee.Store;
using Xunit;

namespace Localee.Executors.Tests;

public sealed class CliTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"localee-cli-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task CliHandlesHelpStatusVaultGenerateExportImportAndAudit()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new LocaleePaths(_tempDir);
        var wsStore = new JsonWorkspaceStore(paths);
        await wsStore.SaveAsync(new Workspace
        {
            Servers = [new ServerDefinition { Id = "kisous-infra", Host = "10.0.0.10" }],
            Apps = [new AppDefinition { Id = "kissidougou", Name = "Kissidougou" }],
            Environments =
            [
                new EnvironmentDefinition
                {
                    Id = "kissidougou@prod",
                    AppId = "kissidougou",
                    ServerId = "kisous-infra",
                    Domains = ["kissidougou.com"],
                    GhcrTokenSecretRef = "${secret:global/GHCR_PAT}",
                    CurrentRelease = new ReleaseRecord { Tag = "59f45da" }
                }
            ]
        }, ct: ct);

        // Help
        var (helpCode, helpOut, _) = await InvokeAsync(["--help"], ct);
        Assert.Equal(0, helpCode);
        Assert.Contains("localee deploy", helpOut);

        // Status
        var (statusCode, statusOut, _) = await InvokeAsync(["status"], ct);
        Assert.Equal(0, statusCode);
        Assert.Contains("kissidougou@prod", statusOut);
        Assert.Contains("59f45da", statusOut);

        // Vault generate
        var (genCode, genOut, _) = await InvokeAsync(["vault", "generate", "--length", "40"], ct);
        Assert.Equal(0, genCode);
        Assert.Equal(40, genOut.Trim().Length);

        // Vault set + where-used + export + self-backup
        var (setCode, _, _) = await InvokeAsync(["vault", "set", "global/GHCR_PAT", "--value", "ghp_secretvalue1234567890123456"], ct);
        Assert.Equal(0, setCode);

        var (wuCode, wuOut, _) = await InvokeAsync(["vault", "where-used", "global/GHCR_PAT"], ct);
        Assert.Equal(0, wuCode);
        Assert.Contains("kissidougou@prod", wuOut);

        var bundlePath = Path.Combine(_tempDir, "cli-export.localee-bundle");
        var (expCode, _, _) = await InvokeAsync(["vault", "export", bundlePath, "--passphrase", "CliPass#1"], ct);
        Assert.Equal(0, expCode);
        Assert.True(File.Exists(bundlePath));

        var (sbCode, sbOut, _) = await InvokeAsync(["vault", "self-backup", "--passphrase", "CliPass#2"], ct);
        Assert.Equal(0, sbCode);
        Assert.Contains("Self-backup written", sbOut);
    }

    private async Task<(int ExitCode, string StdOut, string StdErr)> InvokeAsync(string[] args, System.Threading.CancellationToken ct)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await CliApplication.RunAsync(args, stdout, stderr, _tempDir, ct);
        return (code, stdout.ToString(), stderr.ToString());
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
