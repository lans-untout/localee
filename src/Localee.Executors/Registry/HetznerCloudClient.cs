using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Localee.Core.Models;

namespace Localee.Executors.Registry;

/// <summary>
/// Hetzner Cloud API client for reading server status/specs without SSH.
/// </summary>
public sealed class HetznerCloudClient
{
    private readonly HttpClient _http;

    public HetznerCloudClient(HttpClient httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
    }

    public async Task<HetznerServerInfo> GetServerAsync(string serverId, string apiToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverId))
        {
            throw new InvalidOperationException("Hetzner Cloud server ID is required.");
        }

        if (string.IsNullOrWhiteSpace(apiToken))
        {
            throw new InvalidOperationException("Hetzner Cloud API token is required.");
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.hetzner.cloud/v1/servers/{Uri.EscapeDataString(serverId.Trim())}");
        req.Headers.UserAgent.ParseAdd("Localee/1.0");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiToken.Trim());

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(BuildApiError(resp, json));
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("server", out var server) || server.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Hetzner Cloud API response did not contain a server object.");
        }

        var info = new HetznerServerInfo
        {
            ServerId = TryGetScalar(server, "id"),
            Name = TryGetString(server, "name"),
            Status = TryGetString(server, "status")
        };

        if (server.TryGetProperty("public_net", out var publicNet) && publicNet.ValueKind == JsonValueKind.Object &&
            publicNet.TryGetProperty("ipv4", out var ipv4) && ipv4.ValueKind == JsonValueKind.Object)
        {
            info.PublicIpv4 = TryGetString(ipv4, "ip");
        }

        if (server.TryGetProperty("server_type", out var serverType) && serverType.ValueKind == JsonValueKind.Object)
        {
            info.ServerTypeName = TryGetString(serverType, "name");
            info.Cores = TryGetInt(serverType, "cores");
            info.MemoryGb = TryGetInt(serverType, "memory");
            info.DiskGb = TryGetInt(serverType, "disk");
        }

        if (server.TryGetProperty("datacenter", out var datacenter) && datacenter.ValueKind == JsonValueKind.Object)
        {
            if (datacenter.TryGetProperty("location", out var location) && location.ValueKind == JsonValueKind.Object)
            {
                info.Location = TryGetString(location, "name");
            }

            if (string.IsNullOrWhiteSpace(info.Location))
            {
                info.Location = TryGetString(datacenter, "name");
            }
        }

        return info;
    }

    private static string BuildApiError(HttpResponseMessage resp, string json)
    {
        var message = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                message = TryGetString(err, "message");
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body.
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = "Check the Hetzner API token and server ID.";
        }

        return $"Hetzner Cloud API request failed (HTTP {(int)resp.StatusCode}): {message}";
    }

    private static string TryGetString(JsonElement obj, string propertyName)
    {
        return obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;
    }

    private static string TryGetScalar(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var el))
        {
            return string.Empty;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var number))
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }

        return el.ValueKind == JsonValueKind.String ? el.GetString() ?? string.Empty : string.Empty;
    }

    private static int TryGetInt(JsonElement obj, string propertyName)
    {
        return obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var number)
            ? number
            : 0;
    }
}
