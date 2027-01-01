using System;
using System.Collections.Generic;
using System.Globalization;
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
/// GitHub Actions API client: lists workflows and recent runs, and triggers workflow_dispatch builds.
/// </summary>
public sealed class GitHubActionsClient : IGitHubActionsClient
{
    private readonly HttpClient _http;

    public GitHubActionsClient(HttpClient httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
    }

    public async Task<IReadOnlyList<GitHubWorkflowInfo>> ListWorkflowsAsync(string gitHubRepo, string gitHubToken, CancellationToken ct = default)
    {
        var repo = NormalizeRepo(gitHubRepo);
        using var req = CreateRequest(HttpMethod.Get, $"https://api.github.com/repos/{repo}/actions/workflows?per_page=100", gitHubToken);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(BuildApiError("list workflows", resp, json));
        }

        var workflows = new List<GitHubWorkflowInfo>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("workflows", out var workflowsEl) && workflowsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var w in workflowsEl.EnumerateArray())
            {
                workflows.Add(new GitHubWorkflowInfo
                {
                    Id = TryGetInt64(w, "id"),
                    Name = TryGetString(w, "name"),
                    Path = TryGetString(w, "path"),
                    State = TryGetString(w, "state"),
                    HtmlUrl = TryGetString(w, "html_url")
                });
            }
        }

        return workflows;
    }

    public async Task<IReadOnlyList<GitHubWorkflowRunInfo>> ListRunsAsync(string gitHubRepo, string gitHubToken, int limit = 20, CancellationToken ct = default)
    {
        var repo = NormalizeRepo(gitHubRepo);
        var perPage = Math.Clamp(limit, 1, 100);
        using var req = CreateRequest(HttpMethod.Get, $"https://api.github.com/repos/{repo}/actions/runs?per_page={perPage.ToString(CultureInfo.InvariantCulture)}", gitHubToken);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(BuildApiError("list workflow runs", resp, json));
        }

        var runs = new List<GitHubWorkflowRunInfo>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("workflow_runs", out var runsEl) && runsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in runsEl.EnumerateArray())
            {
                var workflowName = TryGetString(r, "name");
                var title = TryGetString(r, "display_title");
                runs.Add(new GitHubWorkflowRunInfo
                {
                    Id = TryGetInt64(r, "id"),
                    WorkflowName = workflowName,
                    Title = string.IsNullOrWhiteSpace(title) ? workflowName : title,
                    Event = TryGetString(r, "event"),
                    Branch = TryGetString(r, "head_branch"),
                    Status = TryGetString(r, "status"),
                    Conclusion = TryGetString(r, "conclusion"),
                    CreatedAtUtc = TryGetTimestamp(r, "created_at"),
                    UpdatedAtUtc = TryGetTimestamp(r, "updated_at") ?? TryGetTimestamp(r, "created_at"),
                    HtmlUrl = TryGetString(r, "html_url")
                });
            }
        }

        return runs;
    }

    public async Task TriggerWorkflowAsync(string gitHubRepo, string workflowIdOrPath, string gitRef, string gitHubToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gitHubToken))
        {
            throw new InvalidOperationException("A GitHub token is required to trigger a workflow dispatch.");
        }

        if (string.IsNullOrWhiteSpace(workflowIdOrPath))
        {
            throw new InvalidOperationException("Select a workflow to build.");
        }

        var repo = NormalizeRepo(gitHubRepo);
        var reference = string.IsNullOrWhiteSpace(gitRef) ? "main" : gitRef.Trim();
        var workflow = Uri.EscapeDataString(workflowIdOrPath.Trim());
        using var req = CreateRequest(HttpMethod.Post, $"https://api.github.com/repos/{repo}/actions/workflows/{workflow}/dispatches", gitHubToken);
        var body = JsonSerializer.Serialize(new Dictionary<string, string> { ["ref"] = reference });
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException(BuildApiError("trigger workflow", resp, json));
        }
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string token)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.UserAgent.ParseAdd("Localee/1.0");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (!string.IsNullOrWhiteSpace(token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return req;
    }

    private static string NormalizeRepo(string gitHubRepo)
    {
        var repo = (gitHubRepo ?? string.Empty).Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(repo))
        {
            throw new InvalidOperationException("Configure a GitHub repository (owner/name) on the app first.");
        }

        return repo;
    }

    private static string BuildApiError(string action, HttpResponseMessage resp, string json)
    {
        var message = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("message", out var msgEl))
            {
                message = msgEl.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // Body is not JSON; fall back to the raw excerpt.
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = (json ?? string.Empty).Trim();
        }

        if (message.Length > 240)
        {
            message = message[..240];
        }

        return string.IsNullOrWhiteSpace(message)
            ? $"GitHub Actions API could not {action} (HTTP {(int)resp.StatusCode})."
            : $"GitHub Actions API could not {action} (HTTP {(int)resp.StatusCode}): {message}";
    }

    private static string TryGetString(JsonElement obj, string propertyName)
    {
        return obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;
    }

    private static long TryGetInt64(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out var el))
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var number))
            {
                return number;
            }

            if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return 0;
    }

    private static DateTimeOffset? TryGetTimestamp(JsonElement obj, string propertyName)
    {
        var text = TryGetString(obj, propertyName);
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed;
        }

        return null;
    }
}
