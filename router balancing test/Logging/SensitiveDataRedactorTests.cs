using System.Text.Json;
using RouterBalancing.Core.Logging;

namespace router_balancing_test.Logging;

public sealed class SensitiveDataRedactorTests
{
    [Fact]
    public void Redact_UpdateDiagnostics_RemovesCredentialsPromptResponseAndPrivateKey()
    {
        const string input = """
            {"apiKey":"sk-live-secret","capability":"cap-secret","privateKey":"-----BEGIN EC PRIVATE KEY-----\nABC\n-----END EC PRIVATE KEY-----","prompt":"private prompt","response":"private response","releaseId":"1.13.5"}
            """;

        var redacted = SensitiveDataRedactor.Redact(input)!;

        Assert.DoesNotContain("sk-live-secret", redacted);
        Assert.DoesNotContain("cap-secret", redacted);
        Assert.DoesNotContain("ABC", redacted);
        Assert.DoesNotContain("private prompt", redacted);
        Assert.DoesNotContain("private response", redacted);
        Assert.Contains("1.13.5", redacted);
        Assert.Contains("[redacted]", redacted, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Redact_NestedAndSerializedJsonBodies_AreRedacted()
    {
        const string nestedJson = "{\"capability\":\"cap-secret\",\"response\":{\"choices\":[{\"message\":{\"content\":\"private response\"}}]}}";
        var snapshot = JsonSerializer.Serialize(new { failureReason = nestedJson });

        var redacted = SensitiveDataRedactor.Redact(snapshot)!;

        Assert.DoesNotContain("cap-secret", redacted);
        Assert.DoesNotContain("private response", redacted);
        Assert.Contains("[redacted]", redacted, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Redact_JsonCredentialAliasesAndPemBlocks_AreRedacted()
    {
        const string json = "{\"x-api-key\":\"header-secret\",\"private_key\":\"key-secret\",\"request_body\":{\"text\":\"private body\"}}";
        const string pem = "releaseId=1.13.5\n-----BEGIN RSA PRIVATE KEY-----\nABC\n-----END RSA PRIVATE KEY-----";

        var redactedJson = SensitiveDataRedactor.Redact(json)!;
        var redactedPem = SensitiveDataRedactor.Redact(pem)!;

        Assert.DoesNotContain("header-secret", redactedJson);
        Assert.DoesNotContain("key-secret", redactedJson);
        Assert.DoesNotContain("private body", redactedJson);
        Assert.DoesNotContain("ABC", redactedPem);
        Assert.Contains("1.13.5", redactedPem);
    }

    [Fact]
    public void Redact_JsonScalarSecretsAndWrappedNestedJson_AreRedacted()
    {
        const string scalarJson = "{\"failureReason\":\"apiKey=plain-secret\",\"diagnostic\":\"sk-live-secret\",\"pem\":\"-----BEGIN EC PRIVATE KEY-----\\nABC\\n-----END EC PRIVATE KEY-----\"}";
        const string wrapped = "STDOUT\n{\"response\":{\"choices\":[{\"message\":{\"content\":\"private response\"}}]},\"releaseId\":\"1.13.5\"}\nSTDERR";

        var redactedScalar = SensitiveDataRedactor.Redact(scalarJson)!;
        var redactedWrapped = SensitiveDataRedactor.Redact(wrapped)!;

        Assert.DoesNotContain("plain-secret", redactedScalar);
        Assert.DoesNotContain("sk-live-secret", redactedScalar);
        Assert.DoesNotContain("ABC", redactedScalar);
        Assert.DoesNotContain("private response", redactedWrapped);
        Assert.Contains("1.13.5", redactedWrapped);
        Assert.Contains("STDOUT", redactedWrapped);
        Assert.Contains("STDERR", redactedWrapped);
    }

    [Fact]
    public void Redact_PublicReleaseMetadata_IsPreserved()
    {
        const string input = "releaseId=1.13.5; publicKeyBase64=MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEcI9ZZi0rhTQuTeJGbueLkI7wRmp5GO0WZYNxZy/43krgXMWB92VH+aNyixgq4lP6TTmiqU+03saoK2jygeBMnA==";

        var redacted = SensitiveDataRedactor.Redact(input);

        Assert.Equal(input, redacted);
    }
}
