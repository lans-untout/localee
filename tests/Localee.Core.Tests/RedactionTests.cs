using System;
using System.Text;
using Localee.Core.Security;
using Xunit;

namespace Localee.Core.Tests;

public sealed class RedactionTests
{
    [Fact]
    public void RedactsRawUrlEncodedAndBase64Variants()
    {
        var redactor = new SecretRedactor();
        const string secret = "Sup3r/S3cr3t+P@ss=word!";
        redactor.RegisterSecret("kissidougou/prod/DB_PASSWORD", secret);

        var urlEnc = Uri.EscapeDataString(secret);
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(secret));
        var sample = $"raw={secret} url={urlEnc} b64={b64}";

        var redacted = redactor.Redact(sample, out var count);

        Assert.True(count >= 3);
        Assert.DoesNotContain(secret, redacted);
        Assert.DoesNotContain(urlEnc, redacted);
        Assert.DoesNotContain(b64, redacted);
        Assert.Contains("[REDACTED:kissidougou/prod/DB_PASSWORD]", redacted);
    }

    [Fact]
    public void RedactsGenericTokensUrlsAndPrivateKeys()
    {
        var redactor = new SecretRedactor();
        var log = """
            Authorization: Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.payload.sig
            token=ghp_1234567890abcdefghij1234567890abcdef
            postgres://appuser:PlainDbPass99@untout-postgres:5432/appdb
            -----BEGIN OPENSSH PRIVATE KEY-----
            b3BlbnNzaC1rZXktdjEAAAAABG5vbmUAAAAEbm9uZQAAAAAAAAAB
            -----END OPENSSH PRIVATE KEY-----
            SAFE_REF=${secret:kissidougou/prod/DB_PASSWORD}
            """;

        var redacted = redactor.Redact(log);

        Assert.DoesNotContain("eyJhbGciOi", redacted);
        Assert.DoesNotContain("ghp_1234567890", redacted);
        Assert.DoesNotContain("PlainDbPass99", redacted);
        Assert.DoesNotContain("b3BlbnNzaC1rZXktdjE", redacted);
        Assert.Contains("${secret:kissidougou/prod/DB_PASSWORD}", redacted);
    }

    [Fact]
    public void StreamingBufferRedactsSecretSplitAcrossChunks()
    {
        var redactor = new SecretRedactor();
        const string secret = "MyVeryLongSplitSecretValue123456";
        redactor.RegisterSecret("APP_SECRET", secret);

        var buffer = new RedactingTextBuffer(redactor);
        var fullInput = $"start line\nvalue={secret}\nend line\n";
        var sb = new StringBuilder();

        // Feed in 5-character chunks so secret is split across multiple reads
        for (var i = 0; i < fullInput.Length; i += 5)
        {
            var chunk = fullInput.Substring(i, Math.Min(5, fullInput.Length - i));
            sb.Append(buffer.AppendChunk(chunk));
        }
        sb.Append(buffer.Flush());

        var output = sb.ToString();
        Assert.DoesNotContain(secret, output);
        Assert.Contains("[REDACTED:APP_SECRET]", output);
        Assert.Contains("start line", output);
        Assert.Contains("end line", output);
    }

    [Fact]
    public void ContainsAnySecretDetectsRawLeak()
    {
        var redactor = new SecretRedactor();
        redactor.RegisterSecret("API_KEY", "TopSecretApiKey987654");

        Assert.True(redactor.ContainsAnySecret("{\"key\":\"TopSecretApiKey987654\"}"));
        Assert.False(redactor.ContainsAnySecret("{\"key\":\"${secret:API_KEY}\"}"));
    }
}
