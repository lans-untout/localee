using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using DnsClient;
using Localee.Core.Abstractions;
using Localee.Core.Models;

namespace Localee.Executors.Probes;

public sealed class TlsProbe : ITlsProbe
{
    public async Task<CertStatus> ProbeAsync(
        string domain,
        int port = 443,
        int warnDays = 21,
        int criticalDays = 7,
        CancellationToken ct = default)
    {
        var status = new CertStatus { Domain = domain };
        try
        {
            using var tcp = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            await tcp.ConnectAsync(domain, port, timeoutCts.Token).ConfigureAwait(false);

            X509Certificate2 capturedCert = null;
            SslPolicyErrors policyErrors = SslPolicyErrors.None;
#pragma warning disable CA5359 // Diagnostic TLS expiry probe must inspect expired/misconfigured certs to report status
            using var ssl = new SslStream(
                tcp.GetStream(),
                leaveInnerStreamOpen: false,
                (_, cert, _, errors) =>
                {
                    policyErrors = errors;
                    if (cert is not null)
                    {
                        capturedCert = new X509Certificate2(cert);
                    }

                    return true;
                });
#pragma warning restore CA5359

            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions { TargetHost = domain },
                timeoutCts.Token).ConfigureAwait(false);

            if (capturedCert is null)
            {
                status.State = CertThresholdState.Error;
                status.Error = "Remote server did not present a TLS certificate.";
                return status;
            }

            using (capturedCert)
            {
                var notBefore = new DateTimeOffset(capturedCert.NotBefore.ToUniversalTime(), TimeSpan.Zero);
                var notAfter = new DateTimeOffset(capturedCert.NotAfter.ToUniversalTime(), TimeSpan.Zero);
                var daysLeft = (int)Math.Floor((notAfter - DateTimeOffset.UtcNow).TotalDays);

                status.NotBeforeUtc = notBefore;
                status.NotAfterUtc = notAfter;
                status.DaysLeft = daysLeft;
                status.Issuer = capturedCert.Issuer;
                status.Subject = capturedCert.Subject;
                status.Sans = ExtractSans(capturedCert);
                status.State = ClassifyDaysLeft(daysLeft, warnDays, criticalDays);
                if (policyErrors != SslPolicyErrors.None)
                {
                    status.Error = $"TLS policy warning: {policyErrors}";
                }
            }

            return status;
        }
        catch (Exception ex)
        {
            status.State = CertThresholdState.Error;
            status.Error = ex.Message;
            return status;
        }
    }

    public static CertThresholdState ClassifyDaysLeft(int daysLeft, int warnDays = 21, int criticalDays = 7)
    {
        if (daysLeft <= 0)
        {
            return CertThresholdState.Expired;
        }

        if (daysLeft <= criticalDays)
        {
            return CertThresholdState.Critical;
        }

        if (daysLeft <= warnDays)
        {
            return CertThresholdState.Warning;
        }

        return CertThresholdState.Healthy;
    }

    private static List<string> ExtractSans(X509Certificate2 cert)
    {
        var sans = new List<string>();
        foreach (var ext in cert.Extensions)
        {
            if (ext.Oid?.Value == "2.5.29.17")
            {
                var formatted = ext.Format(multiLine: true);
                foreach (var line in formatted.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (line.StartsWith("DNS Name=", StringComparison.OrdinalIgnoreCase))
                    {
                        sans.Add(line["DNS Name=".Length..].Trim());
                    }
                }
            }
        }

        return sans;
    }
}

public sealed class HttpProbe : IHttpProbe
{
    private readonly HttpClient _http;

    public HttpProbe(HttpClient httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
    }

    public async Task<HttpProbeResult> ProbeAsync(
        string url,
        int expectedStatus = 200,
        string expectedBodyContains = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(15));

        try
        {
            using var resp = await _http.GetAsync(new Uri(url), cts.Token).ConfigureAwait(false);
            var statusCode = (int)resp.StatusCode;
            var ok = statusCode == expectedStatus;
            string error = null;

            if (!ok)
            {
                error = $"Expected HTTP {expectedStatus}, got {statusCode}.";
            }
            else if (!string.IsNullOrEmpty(expectedBodyContains))
            {
                var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                if (!body.Contains(expectedBodyContains, StringComparison.OrdinalIgnoreCase))
                {
                    ok = false;
                    error = $"Response body did not contain expected text '{expectedBodyContains}'.";
                }
            }

            return new HttpProbeResult
            {
                Url = url,
                StatusCode = statusCode,
                LatencyMs = sw.ElapsedMilliseconds,
                Success = ok,
                Error = error
            };
        }
        catch (Exception ex)
        {
            return new HttpProbeResult
            {
                Url = url,
                LatencyMs = sw.ElapsedMilliseconds,
                Success = false,
                Error = ex.Message
            };
        }
    }
}

public sealed class DnsProbe : IDnsProbe
{
    private readonly ILookupClient _lookup;

    public DnsProbe(ILookupClient lookupClient = null)
    {
        _lookup = lookupClient ?? new LookupClient(new LookupClientOptions
        {
            Timeout = TimeSpan.FromSeconds(5),
            Retries = 1,
            UseCache = false
        });
    }

    public async Task<DnsCheckResult> CheckAsync(
        string domain,
        string expectedIp = null,
        bool checkMailRecords = false,
        CancellationToken ct = default)
    {
        var result = new DnsCheckResult
        {
            Domain = domain,
            ExpectedIp = expectedIp
        };

        try
        {
            var aResp = await _lookup.QueryAsync(domain, QueryType.A, cancellationToken: ct).ConfigureAwait(false);
            result.ARecords = [.. aResp.Answers.ARecords().Select(r => r.Address.ToString())];

            var aaaaResp = await _lookup.QueryAsync(domain, QueryType.AAAA, cancellationToken: ct).ConfigureAwait(false);
            result.AaaaRecords = [.. aaaaResp.Answers.AaaaRecords().Select(r => r.Address.ToString())];

            var cnameResp = await _lookup.QueryAsync(domain, QueryType.CNAME, cancellationToken: ct).ConfigureAwait(false);
            result.CnameRecords = [.. cnameResp.Answers.CnameRecords().Select(r => r.CanonicalName.Value.TrimEnd('.'))];

            var caaResp = await _lookup.QueryAsync(domain, QueryType.CAA, cancellationToken: ct).ConfigureAwait(false);
            result.CaaRecords = [.. caaResp.Answers.CaaRecords().Select(r => $"{r.Tag}={r.Value}")];

            if (!string.IsNullOrWhiteSpace(expectedIp))
            {
                result.PointsToExpectedIp =
                    result.ARecords.Contains(expectedIp, StringComparer.OrdinalIgnoreCase) ||
                    result.AaaaRecords.Contains(expectedIp, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                result.PointsToExpectedIp = result.ARecords.Count > 0 || result.AaaaRecords.Count > 0 || result.CnameRecords.Count > 0;
            }

            if (checkMailRecords)
            {
                var mxResp = await _lookup.QueryAsync(domain, QueryType.MX, cancellationToken: ct).ConfigureAwait(false);
                result.MxRecords = [.. mxResp.Answers.MxRecords().Select(r => r.Exchange.Value.TrimEnd('.'))];

                var txtResp = await _lookup.QueryAsync(domain, QueryType.TXT, cancellationToken: ct).ConfigureAwait(false);
                result.TxtRecords = [.. txtResp.Answers.TxtRecords().SelectMany(r => r.Text)];
                result.HasSpf = result.TxtRecords.Any(t => t.Contains("v=spf1", StringComparison.OrdinalIgnoreCase));

                var dmarcResp = await _lookup.QueryAsync($"_dmarc.{domain}", QueryType.TXT, cancellationToken: ct).ConfigureAwait(false);
                result.HasDkim = dmarcResp.Answers.TxtRecords().SelectMany(r => r.Text).Any(t => t.Contains("v=DMARC1", StringComparison.OrdinalIgnoreCase));
            }

            result.Summary = result.PointsToExpectedIp
                ? $"DNS OK ({string.Join(", ", result.ARecords.Concat(result.AaaaRecords))})"
                : $"DNS mismatch for {domain}: expected {expectedIp ?? "any IP"}, got [{string.Join(", ", result.ARecords.Concat(result.AaaaRecords))}]";
        }
        catch (Exception ex)
        {
            result.PointsToExpectedIp = false;
            result.Summary = $"DNS lookup failed for {domain}: {ex.Message}";
        }

        return result;
    }
}
