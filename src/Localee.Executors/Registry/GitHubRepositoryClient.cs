using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Models;

namespace Localee.Executors.Registry;

/// <summary>
/// Lists GitHub repositories for an owner (organization first, then user fallback) so Localee projects can follow GitHub.
/// </summary>
public sealed class GitHubRepositoryClient
{
    private readonly HttpClient _http;

    public GitHubRepositoryClient(HttpClient httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
    }

    public async Task<IReadOnlyList<GitHubRepositoryInfo>> ListRepositoriesAsync(string owner, string gitHubToken, CancellationToken ct = default)
    {
        var normalizedOwner = (owner ?? string.Empty).Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(normalizedOwner))
        {
            throw new InvalidOperationException("GitHub owner is required.");
        }

        var accessible = await TryListAsync(
            "https://api.github.com/user/repos?per_page=100&affiliation=owner,collaborator,organization_member&sort=full_name",
            gitHubToken,
            ct).ConfigureAwait(false);
        if (accessible is not null)
        {
            var ownerRepos = new List<GitHubRepositoryInfo>();
            foreach (var repo in accessible)
            {
                if (repo.FullName.StartsWith(normalizedOwner + "/", StringComparison.OrdinalIgnoreCase))
                {
                    ownerRepos.Add(repo);
                }
            }

            if (ownerRepos.Count > 0)
            {
                return ownerRepos;
            }
        }

        var repos = await TryListAsync($"https://api.github.com/orgs/{Uri.EscapeDataString(normalizedOwner)}/repos?per_page=100&type=all", gitHubToken, ct).ConfigureAwait(false);
        if (repos is not null)
        {
            return repos;
        }

        repos = await TryListAsync($"https://api.github.com/users/{Uri.EscapeDataString(normalizedOwner)}/repos?per_page=100", gitHubToken, ct).ConfigureAwait(false);
        return repos ?? throw new InvalidOperationException($"Could not list GitHub repositories for '{normalizedOwner}'.");
    }

    private async Task<IReadOnlyList<GitHubRepositoryInfo>> TryListAsync(string url, string gitHubToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("Localee/1.0");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (!string.IsNullOrWhiteSpace(gitHubToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gitHubToken);
        }

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var repos = new List<GitHubRepositoryInfo>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return repos;
        }

        foreach (var repo in doc.RootElement.EnumerateArray())
        {
            var name = TryGetString(repo, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            repos.Add(new GitHubRepositoryInfo
            {
                Name = name,
                FullName = TryGetString(repo, "full_name"),
                Description = TryGetString(repo, "description"),
                HtmlUrl = TryGetString(repo, "html_url"),
                Archived = TryGetBool(repo, "archived"),
                Fork = TryGetBool(repo, "fork")
            });
        }

        return repos;
    }

    private static string TryGetString(JsonElement obj, string propertyName)
    {
        return obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;
    }

    private static bool TryGetBool(JsonElement obj, string propertyName)
    {
        return obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.True;
    }
}
