using System;
using System.Collections.Generic;
using System.Globalization;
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
        return await ResolveDigestWithBearerAsync(registry, repoPath, tag, bearer, ct).ConfigureAwait(false);
    }

    public async Task<(string Digest, DateTimeOffset? CreatedAtUtc)> ResolveTagMetadataAsync(
        string imageRepository,
        string tag,
        string ghcrToken,
        CancellationToken ct = default)
    {
        var (registry, repoPath) = ParseRepository(imageRepository);
        var bearer = await GetRegistryBearerTokenAsync(registry, repoPath, ghcrToken, ct).ConfigureAwait(false);
        var manifestUrl = $"https://{registry}/v2/{repoPath}/manifests/{Uri.EscapeDataString(tag)}";
        string digest = null;
        string manifestJson = null;

        using (var headReq = new HttpRequestMessage(HttpMethod.Head, manifestUrl))
        {
            AddManifestAccept(headReq);
            if (!string.IsNullOrEmpty(bearer))
            {
                headReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            }

            using var headResp = await _http.SendAsync(headReq, ct).ConfigureAwait(false);
            if (headResp.IsSuccessStatusCode && headResp.Headers.TryGetValues("Docker-Content-Digest", out var values))
            {
                digest = values.FirstOrDefault();
            }
        }

        using (var getReq = new HttpRequestMessage(HttpMethod.Get, manifestUrl))
        {
            AddManifestAccept(getReq);
            if (!string.IsNullOrEmpty(bearer))
            {
                getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            }

            using var getResp = await _http.SendAsync(getReq, ct).ConfigureAwait(false);
            if (!getResp.IsSuccessStatusCode)
            {
                return (digest, null);
            }

            if (digest is null && getResp.Headers.TryGetValues("Docker-Content-Digest", out var values))
            {
                digest = values.FirstOrDefault();
            }

            manifestJson = await getResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }

        DateTimeOffset? createdAt = null;
        try
        {
            using var manifestDoc = JsonDocument.Parse(manifestJson);
            var manifestRoot = manifestDoc.RootElement;
            string configDigest = null;

            if (manifestRoot.TryGetProperty("manifests", out var manifests) && manifests.ValueKind == JsonValueKind.Array)
            {
                string selectedDigest = null;
                foreach (var m in manifests.EnumerateArray())
                {
                    var d = m.TryGetProperty("digest", out var dEl) ? dEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(d))
                    {
                        continue;
                    }

                    if (selectedDigest is null)
                    {
                        selectedDigest = d;
                    }

                    if (m.TryGetProperty("platform", out var platform) &&
                        platform.TryGetProperty("os", out var osEl) &&
                        platform.TryGetProperty("architecture", out var archEl) &&
                        string.Equals(osEl.GetString(), "linux", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(archEl.GetString(), "amd64", StringComparison.OrdinalIgnoreCase))
                    {
                        selectedDigest = d;
                        break;
                    }
                }

                if (!string.IsNullOrWhiteSpace(selectedDigest))
                {
                    using var childReq = new HttpRequestMessage(HttpMethod.Get, $"https://{registry}/v2/{repoPath}/manifests/{Uri.EscapeDataString(selectedDigest)}");
                    AddManifestAccept(childReq);
                    if (!string.IsNullOrEmpty(bearer))
                    {
                        childReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                    }

                    using var childResp = await _http.SendAsync(childReq, ct).ConfigureAwait(false);
                    if (childResp.IsSuccessStatusCode)
                    {
                        var childJson = await childResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        using var childDoc = JsonDocument.Parse(childJson);
                        if (childDoc.RootElement.TryGetProperty("config", out var childConfig) &&
                            childConfig.TryGetProperty("digest", out var childDigestEl))
                        {
                            configDigest = childDigestEl.GetString();
                        }
                    }
                }
            }
            else if (manifestRoot.TryGetProperty("config", out var config) &&
                     config.TryGetProperty("digest", out var configDigestEl))
            {
                configDigest = configDigestEl.GetString();
            }

            if (!string.IsNullOrWhiteSpace(configDigest))
            {
                using var blobReq = new HttpRequestMessage(HttpMethod.Get, $"https://{registry}/v2/{repoPath}/blobs/{Uri.EscapeDataString(configDigest)}");
                blobReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.oci.image.config.v1+json"));
                blobReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.docker.container.image.v1+json"));
                if (!string.IsNullOrEmpty(bearer))
                {
                    blobReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                }

                using var blobResp = await _http.SendAsync(blobReq, ct).ConfigureAwait(false);
                if (blobResp.IsSuccessStatusCode)
                {
                    var blobJson = await blobResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var blobDoc = JsonDocument.Parse(blobJson);
                    if (blobDoc.RootElement.TryGetProperty("created", out var createdEl) &&
                        DateTimeOffset.TryParse(createdEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                    {
                        createdAt = parsed;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Metadata enrichment is best-effort; digest is still returned.
        }

        return (digest, createdAt);
    }

    private async Task<string> ResolveDigestWithBearerAsync(string registry, string repoPath, string tag, string bearer, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Head, $"https://{registry}/v2/{repoPath}/manifests/{Uri.EscapeDataString(tag)}");
        AddManifestAccept(req);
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

    private static void AddManifestAccept(HttpRequestMessage req)
    {
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.oci.image.index.v1+json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.docker.distribution.manifest.list.v2+json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.docker.distribution.manifest.v2+json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.oci.image.manifest.v1+json"));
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

    public async Task<string> GetFileAtRefAsync(
        string gitHubRepo,
        string path,
        string gitRef,
        string gitHubToken,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gitHubRepo) || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(gitRef))
        {
            throw new InvalidOperationException("Repository, file path, and git ref are required.");
        }

        var normalizedRepo = gitHubRepo.Trim().Trim('/');
        var normalizedPath = string.Join("/", path.Trim().Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        var url = $"https://api.github.com/repos/{normalizedRepo}/contents/{normalizedPath}?ref={Uri.EscapeDataString(gitRef.Trim())}";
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
            throw new InvalidOperationException(
                $"GitHub contents API returned HTTP {(int)resp.StatusCode} for '{normalizedRepo}/{normalizedPath}' at '{gitRef}'.");
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("content", out var contentEl)
            || !doc.RootElement.TryGetProperty("encoding", out var encodingEl)
            || !string.Equals(encodingEl.GetString(), "base64", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"GitHub contents response for '{normalizedRepo}/{normalizedPath}' at '{gitRef}' did not contain base64 file content.");
        }

        var base64 = (contentEl.GetString() ?? string.Empty).Replace("\n", string.Empty, StringComparison.Ordinal).Replace("\r", string.Empty, StringComparison.Ordinal);
        var bytes = Convert.FromBase64String(base64);
        return Encoding.UTF8.GetString(bytes);
    }
}
