using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Abstractions;
using Localee.Core.Models;

namespace Localee.Executors.Registry;

/// <summary>
/// Read-only GHCR Registry v2 client (lists tags and resolves immutable sha256 digests).
/// Never pushes or mutates images.
/// </summary>
public sealed class GhcrRegistryClient : IRegistryClient
{
    private readonly HttpClient _http;

    public GhcrRegistryClient(HttpClient httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
    }

    public async Task<IReadOnlyList<GhcrTagInfo>> ListTagsAsync(string imageRepository, string ghcrToken, CancellationToken ct = default)
    {
        var (registry, repoPath) = ParseRepository(imageRepository);
        var bearer = await GetRegistryBearerTokenAsync(registry, repoPath, ghcrToken, ct).ConfigureAwait(false);

        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://{registry}/v2/{repoPath}/tags/list");
        if (!string.IsNullOrEmpty(bearer))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"GHCR request for '{imageRepository}' failed with HTTP {(int)resp.StatusCode}. " +
                "Check the Localee token in Releases → Settings (classic PAT with repo + read:packages).");
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var tags = new List<GhcrTagInfo>();
        if (doc.RootElement.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var tagEl in tagsEl.EnumerateArray())
            {
                var tag = tagEl.GetString();
                if (!string.IsNullOrWhiteSpace(tag))
                {
                    tags.Add(new GhcrTagInfo { Repository = imageRepository, Tag = tag });
                }
            }
        }

        return [.. tags.OrderByDescending(t => t.Tag, StringComparer.OrdinalIgnoreCase)];
    }

    public async Task<string> ResolveDigestAsync(string imageRepository, string tag, string ghcrToken, CancellationToken ct = default)
    {
        var (registry, repoPath) = ParseRepository(imageRepository);
        var bearer = await GetRegistryBearerTokenAsync(registry, repoPath, ghcrToken, ct).ConfigureAwait(false);

        using var req = new HttpRequestMessage(HttpMethod.Head, $"https://{registry}/v2/{repoPath}/manifests/{Uri.EscapeDataString(tag)}");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.oci.image.index.v1+json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.docker.distribution.manifest.list.v2+json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.docker.distribution.manifest.v2+json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.oci.image.manifest.v1+json"));
        if (!string.IsNullOrEmpty(bearer))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        if (resp.Headers.TryGetValues("Docker-Content-Digest", out var values))
        {
            return values.FirstOrDefault();
        }

        return null;
    }

    public static (string Registry, string RepoPath) ParseRepository(string imageRepository)
    {
        var trimmed = imageRepository.Trim().TrimStart('/');
        var firstSlash = trimmed.IndexOf('/');
        if (firstSlash > 0 && trimmed[..firstSlash].Contains('.'))
        {
            return (trimmed[..firstSlash], trimmed[(firstSlash + 1)..]);
        }

        return ("ghcr.io", trimmed);
    }

    private async Task<string> GetRegistryBearerTokenAsync(string registry, string repoPath, string pat, CancellationToken ct)
    {
        var tokenUrl = $"https://{registry}/token?service={Uri.EscapeDataString(registry)}&scope={Uri.EscapeDataString($"repository:{repoPath}:pull")}";
        using var req = new HttpRequestMessage(HttpMethod.Get, tokenUrl);
        if (!string.IsNullOrWhiteSpace(pat))
        {
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"token:{pat}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        }

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return pat;
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("token", out var tok))
        {
            return tok.GetString();
        }

        return pat;
    }
}

/// <summary>
/// Read-only GitHub compare API client showing commits between deployed and target tags/SHAs.
/// </summary>
public sealed class GitHubReleaseNotesClient : IReleaseNotesClient
{
    private readonly HttpClient _http;

    public GitHubReleaseNotesClient(HttpClient httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
    }

    public async Task<ReleaseNotesDiff> CompareAsync(
        string gitHubRepo,
        string baseRef,
        string headRef,
        string gitHubToken,
        CancellationToken ct = default)
    {
        var diff = new ReleaseNotesDiff
        {
            Repository = gitHubRepo,
            BaseRef = baseRef,
            HeadRef = headRef
        };

        if (string.IsNullOrWhiteSpace(gitHubRepo) || string.IsNullOrWhiteSpace(baseRef) || string.IsNullOrWhiteSpace(headRef))
        {
            diff.Error = "Repository, baseRef, and headRef are required.";
            return diff;
        }

        try
        {
            var url = $"https://api.github.com/repos/{gitHubRepo.Trim('/')}/compare/{Uri.EscapeDataString(baseRef)}...{Uri.EscapeDataString(headRef)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("Localee/1.0");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            if (!string.IsNullOrWhiteSpace(gitHubToken))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gitHubToken);
            }

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                diff.Error = $"GitHub compare API returned HTTP {(int)resp.StatusCode}.";
                return diff;
            }

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("ahead_by", out var ahead))
            {
                diff.AheadBy = ahead.GetInt32();
            }

            if (root.TryGetProperty("behind_by", out var behind))
            {
                diff.BehindBy = behind.GetInt32();
            }

            if (root.TryGetProperty("commits", out var commitsEl) && commitsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in commitsEl.EnumerateArray())
                {
                    var sha = c.TryGetProperty("sha", out var sEl) ? sEl.GetString() ?? string.Empty : string.Empty;
                    var msg = string.Empty;
                    var author = string.Empty;
                    var date = DateTimeOffset.MinValue;

                    if (c.TryGetProperty("commit", out var commitObj))
                    {
                        if (commitObj.TryGetProperty("message", out var mEl))
                        {
                            msg = (mEl.GetString() ?? string.Empty).Split('\n')[0];
                        }

                        if (commitObj.TryGetProperty("author", out var aObj))
                        {
                            if (aObj.TryGetProperty("name", out var nEl))
                            {
                                author = nEl.GetString() ?? string.Empty;
                            }

                            if (aObj.TryGetProperty("date", out var dEl) && DateTimeOffset.TryParse(dEl.GetString(), out var parsed))
                            {
                                date = parsed;
                            }
                        }
                    }

                    diff.Commits.Add(new CommitSummary
                    {
                        Sha = sha,
                        Message = msg,
                        Author = author,
                        DateUtc = date
                    });
                }
            }
        }
        catch (Exception ex)
        {
            diff.Error = ex.Message;
        }

        return diff;
    }
}
