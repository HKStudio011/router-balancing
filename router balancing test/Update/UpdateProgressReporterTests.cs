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
