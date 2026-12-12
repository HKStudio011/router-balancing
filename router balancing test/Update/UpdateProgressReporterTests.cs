using System.Text.Json;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.Core.Update;

namespace router_balancing_test.Update;

public sealed class UpdateProgressReporterTests
{
    [Fact]
    public void Report_PhaseHasTimestampAndRedactsSensitiveValues()
    {
        var reporter = new UpdateProgressReporter();

        reporter.Report("Downloading", new
        {
            percent = 42,
            apiKey = "sk-live-secret",
            capability = "capability-secret",
            prompt = "private prompt",
            response = "private response",
        });

        var entry = Assert.Single(reporter.Events);
        Assert.NotEqual(default, entry.At);
        var json = JsonSerializer.Serialize(entry);
        Assert.DoesNotContain("sk-live-secret", json);
        Assert.DoesNotContain("capability-secret", json);
        Assert.DoesNotContain("private prompt", json);
        Assert.DoesNotContain("private response", json);
        Assert.Contains("[redacted]", json);
    }

    [Fact]
    public void Report_CommonCredentialAndPromptAliases_AreRedactedRecursively()
    {
        var reporter = new UpdateProgressReporter();
        reporter.Report("recovery", new
        {
            AccessToken = "plaintext-access",
            RefreshToken = "plaintext-refresh",
            IdToken = "plaintext-id",
            ClientSecret = "plaintext-client-secret",
            ApiSecret = "plaintext-api-secret",
            Credential = "plaintext-credential",
            Credentials = "plaintext-credentials",
            Messages = "plaintext-messages",
            Input = "plaintext-input",
            ReleaseId = "1.13.5",
        });

        var json = JsonSerializer.Serialize(Assert.Single(reporter.Events).Details);
        Assert.DoesNotContain("plaintext", json);
        Assert.Contains("1.13.5", json);
    }

    [Fact]
    public void Report_NestedArraysAndObjects_PreservesStructureWithoutThrowing()
    {
        var reporter = new UpdateProgressReporter();
        reporter.Report("recovery", new
        {
            Items = new object[] { "safe-scalar", new { Value = "safe-object" } },
            Nested = new { Value = "safe-nested" },
        });

        var details = Assert.Single(reporter.Events).Details;
        Assert.Equal("safe-scalar", details!["Items"]![0]!.GetValue<string>());
        Assert.Equal("safe-object", details["Items"]![1]!["Value"]!.GetValue<string>());
        Assert.Equal("safe-nested", details["Nested"]!["Value"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(ComponentUpdateOutcome.Committed)]
    [InlineData(ComponentUpdateOutcome.RolledBack)]
    public void Complete_WithoutReadiness_ReturnsRecoveryRequired(ComponentUpdateOutcome outcome)
    {
        var reporter = new UpdateProgressReporter();

        var terminal = reporter.Complete(ready: false, outcome);

        Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, terminal);
        Assert.Equal(terminal, reporter.TerminalOutcome);
    }

    [Fact]
    public void Complete_WithReadiness_SetsRequestedTerminalOutcome()
    {
        var reporter = new UpdateProgressReporter();
        reporter.Report("Starting application");

        var terminal = reporter.Complete(ready: true, ComponentUpdateOutcome.Committed);

        Assert.Equal(ComponentUpdateOutcome.Committed, terminal);
        Assert.Equal(ComponentUpdateOutcome.Committed, reporter.TerminalOutcome);
        Assert.Equal(2, reporter.Events.Count);
    }
}
