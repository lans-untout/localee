using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;
using Localee.Core.Pipeline;
using Localee.Executors.Probes;
using Localee.Executors.Registry;
using Localee.Executors.Ssh;
using Xunit;

namespace Localee.Executors.Tests;

public sealed class TransportAndProbesTests
{
    [Fact]
    public async Task RemoteLockManagerHandlesAcquireContentionAndForceUnlock()
    {
        var ct = TestContext.Current.CancellationToken;
        var fakeSsh = new StatefulMockSshSession();
        var lockMgr = new RemoteLockManager();
        var env = new EnvironmentDefinition { Id = "kissidougou@prod", DeployPath = "/mnt/untout/kissidougou" };

        await using var lease = await lockMgr.AcquireAsync(fakeSsh, env, "run-1", TimeSpan.FromMinutes(10), ct);

        var inspected = await lockMgr.InspectAsync(fakeSsh, env, ct);
        Assert.NotNull(inspected);
        Assert.Equal("run-1", inspected.RunId);
        Assert.False(inspected.IsStale);

        // Second concurrent acquisition must throw RemoteLockHeldException
        await Assert.ThrowsAsync<RemoteLockHeldException>(() =>
            lockMgr.AcquireAsync(fakeSsh, env, "run-2", TimeSpan.FromMinutes(10), ct));

        // Force unlock clears it
        await lockMgr.ForceUnlockAsync(fakeSsh, env, "operator override", ct);
        Assert.Null(await lockMgr.InspectAsync(fakeSsh, env, ct));
    }

    [Fact]
    public async Task TunnelManagerOpensTracksAndClosesLoopbackTunnels()
    {
        var ct = TestContext.Current.CancellationToken;
        var fakeExec = new FakeSshExecutor();
        await using var mgr = new TunnelManager(fakeExec);

        var ws = new Workspace();
        var srv = new ServerDefinition { Id = "kisous-infra", Host = "10.0.0.5" };
        var info = await mgr.OpenTunnelAsync(ws, srv, "Postgres", "untout-postgres", 5432, localPort: 0, environmentId: "kissidougou@prod", ct);

        Assert.Single(mgr.ActiveTunnels);
        Assert.StartsWith("127.0.0.1:", info.LocalEndpoint, StringComparison.Ordinal);
        Assert.True(info.LocalPort > 0);

        await mgr.CloseTunnelAsync(info.Id, ct);
        Assert.Empty(mgr.ActiveTunnels);
    }

    [Fact]
    public void TerminalLauncherBuildsSafeJumpAndDockerExecArguments()
    {
        var ws = new Workspace
        {
            Servers =
            [
                new ServerDefinition { Id = "bastion", Host = "1.2.3.4", Port = 2222, Username = "ops" },
                new ServerDefinition { Id = "app-srv", Host = "10.0.0.5", Port = 22, Username = "deploy", JumpHostId = "bastion", KeyPath = @"C:\keys\id_ed25519" }
            ]
        };

        var sshArgs = WindowsTerminalLauncher.BuildSshArguments(ws, ws.Servers[1]);
        Assert.Contains("-J ops@1.2.3.4:2222", sshArgs);
        Assert.Contains("-i \"C:\\keys\\id_ed25519\"", sshArgs);
        Assert.Contains("deploy@10.0.0.5", sshArgs);

        var dockerArgs = WindowsTerminalLauncher.BuildSshArguments(ws, ws.Servers[1], "docker exec -it api-1 /bin/sh");
        Assert.Contains("-t", dockerArgs);
        Assert.Contains("docker exec -it api-1 /bin/sh", dockerArgs);
    }

    [Fact]
    public void TlsProbeClassifiesThresholdsAndFingerprintFormatsSha256()
    {
        Assert.Equal(CertThresholdState.Healthy, TlsProbe.ClassifyDaysLeft(45, 21, 7));
        Assert.Equal(CertThresholdState.Warning, TlsProbe.ClassifyDaysLeft(15, 21, 7));
        Assert.Equal(CertThresholdState.Critical, TlsProbe.ClassifyDaysLeft(5, 21, 7));
        Assert.Equal(CertThresholdState.Expired, TlsProbe.ClassifyDaysLeft(0, 21, 7));

        var fp = SshNetExecutor.FormatSha256Fingerprint(Encoding.UTF8.GetBytes("test-host-key"));
        Assert.StartsWith("SHA256:", fp, StringComparison.Ordinal);
        Assert.DoesNotContain('=', fp);
    }

    [Fact]
    public async Task HttpProbeGhcrAndGitHubReleaseNotesWorkWithMockHttp()
    {
        var ct = TestContext.Current.CancellationToken;
        using var http = new HttpClient(new StubHttpHandler());

        var probe = new HttpProbe(http);
        var ok = await probe.ProbeAsync("https://kissidougou.com/health", 200, "healthy", ct: ct);
        Assert.True(ok.Success);
        Assert.Equal(200, ok.StatusCode);

        var ghcr = new GhcrRegistryClient(http);
        var tags = await ghcr.ListTagsAsync("ghcr.io/lans-untout/kissidougou-api", "pat-123", ct);
        Assert.Equal(2, tags.Count);
        Assert.Equal("v2.0", tags[0].Tag);

        var digest = await ghcr.ResolveDigestAsync("ghcr.io/lans-untout/kissidougou-api", "v2.0", "pat-123", ct);
        Assert.Equal("sha256:deadbeef1234", digest);

        var gh = new GitHubReleaseNotesClient(http);
        var notes = await gh.CompareAsync("lans-untout/kissidougou", "v1.0", "v2.0", "pat-123", ct);
        Assert.Null(notes.Error);
        Assert.Equal(2, notes.AheadBy);
        Assert.Single(notes.Commits);
        Assert.Equal("Fix cache header", notes.Commits[0].Message);
    }

    [Fact]
    public async Task GitHubActionsClientListsWorkflowsRunsAndDispatchesWorkflow()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new GitHubActionsStubHandler();
        using var http = new HttpClient(handler);
        var client = new GitHubActionsClient(http);

        var workflows = await client.ListWorkflowsAsync("lans-untout/kissidougou", "pat-123", ct);
        Assert.Single(workflows);
        Assert.Equal("Build and Push", workflows[0].DisplayName);
        Assert.Equal(42, workflows[0].Id);

        var runs = await client.ListRunsAsync("lans-untout/kissidougou", "pat-123", 10, ct);
        Assert.Single(runs);
        Assert.Equal("Build and Push", runs[0].WorkflowName);
        Assert.Equal("main", runs[0].Branch);
        Assert.Equal("completed (success)", runs[0].StateText);
        Assert.StartsWith("https://github.com/", runs[0].HtmlUrl, StringComparison.Ordinal);

        await client.TriggerWorkflowAsync("lans-untout/kissidougou", "42", "release", "pat-123", ct);
        Assert.Contains("\"ref\":\"release\"", handler.LastDispatchBody, StringComparison.Ordinal);
        Assert.Equal("Bearer pat-123", handler.LastAuthorization);
    }

    private sealed class GitHubActionsStubHandler : HttpMessageHandler
    {
        public string LastDispatchBody { get; private set; } = string.Empty;
        public string LastAuthorization { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            if (request.Method == HttpMethod.Post && url.Contains("/dispatches", StringComparison.Ordinal))
            {
                LastDispatchBody = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                LastAuthorization = request.Headers.Authorization?.ToString() ?? string.Empty;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (url.Contains("/actions/workflows?", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "total_count": 1,
                          "workflows": [
                            { "id": 42, "name": "Build and Push", "path": ".github/workflows/build.yml", "state": "active", "html_url": "https://github.com/lans-untout/kissidougou/actions/workflows/build.yml" }
                          ]
                        }
                        """, Encoding.UTF8, "application/json")
                };
            }

            if (url.Contains("/actions/runs?", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "total_count": 1,
                          "workflow_runs": [
                            { "id": 99, "name": "Build and Push", "display_title": "Build main", "event": "push", "head_branch": "main", "status": "completed", "conclusion": "success", "created_at": "2026-06-01T10:00:00Z", "updated_at": "2026-06-01T10:05:00Z", "html_url": "https://github.com/lans-untout/kissidougou/actions/runs/99" }
                          ]
                        }
                        """, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class StatefulMockSshSession : ISshSession
    {
        private bool _lockHeld;
        private string _lockJson;

        public ServerDefinition Server { get; } = new() { Id = "mock-srv" };

        public Task<CommandResult> RunAsync(RemoteCommand command, IProgress<OutputLine> output = null, CancellationToken ct = default)
        {
            var script = command.RawScript ?? string.Empty;
            if (script.Contains("if mkdir", StringComparison.Ordinal))
            {
                if (_lockHeld)
                {
                    return Task.FromResult(new CommandResult { ExitCode = 42 });
                }

                _lockHeld = true;
                var start = script.IndexOf("printf '%s\\n' '", StringComparison.Ordinal);
                if (start >= 0)
                {
                    start += "printf '%s\\n' '".Length;
                    var end = script.IndexOf("' >", start, StringComparison.Ordinal);
                    if (end > start)
                    {
                        _lockJson = script[start..end].Replace("'\"'\"'", "'", StringComparison.Ordinal);
                    }
                }

                return Task.FromResult(new CommandResult { ExitCode = 0 });
            }

            if (script.Contains("cat ", StringComparison.Ordinal))
            {
                return Task.FromResult(new CommandResult { ExitCode = 0, StdOut = _lockHeld ? _lockJson ?? string.Empty : string.Empty });
            }

            if (script.Contains("rm -rf", StringComparison.Ordinal))
            {
                _lockHeld = false;
                _lockJson = null;
                return Task.FromResult(new CommandResult { ExitCode = 0 });
            }

            return Task.FromResult(new CommandResult { ExitCode = 0 });
        }

        public Task<byte[]> ReadFileAsync(string remotePath, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task<bool> FileExistsAsync(string remotePath, CancellationToken ct = default) => Task.FromResult(false);
        public Task WriteFileAtomicAsync(string remotePath, ReadOnlyMemory<byte> content, int unixModeOctal = 420, bool createRemoteBackup = true, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IAsyncDisposable> OpenLocalForwardAsync(int localPort, string remoteHost, int remotePort, CancellationToken ct = default) =>
            Task.FromResult<IAsyncDisposable>(new DummyDisposable());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        private sealed class DummyDisposable : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }

    private sealed class FakeSshExecutor : ISshExecutor
    {
        public Task<ISshSession> GetSessionAsync(Workspace workspace, ServerDefinition server, CancellationToken ct = default) =>
            Task.FromResult<ISshSession>(new StatefulMockSshSession());
        public Task<(bool Ok, string Message, string ObservedFingerprint, string Algorithm)> TestConnectionAsync(Workspace workspace, ServerDefinition server, CancellationToken ct = default) =>
            Task.FromResult((true, "OK", "SHA256:abc", "ssh-ed25519"));
        public Task InvalidatePoolAsync(string serverId) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            if (url.Contains("/health", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"status\":\"healthy\"}")
                });
            }

            if (url.Contains("/token?", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"token\":\"registry-jwt\"}")
                });
            }

            if (url.Contains("/tags/list", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"name\":\"lans-untout/kissidougou-api\",\"tags\":[\"v1.0\",\"v2.0\"]}")
                });
            }

            if (url.Contains("/manifests/", StringComparison.Ordinal))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK);
                resp.Headers.Add("Docker-Content-Digest", "sha256:deadbeef1234");
                return Task.FromResult(resp);
            }

            if (url.Contains("api.github.com/repos/", StringComparison.Ordinal))
            {
                var json = """
                    {
                      "ahead_by": 2,
                      "behind_by": 0,
                      "commits": [
                        {
                          "sha": "abcdef1234567890",
                          "commit": {
                            "message": "Fix cache header\n\nDetails",
                            "author": { "name": "Lans", "date": "2026-06-01T10:00:00Z" }
                          }
                        }
                      ]
                    }
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
