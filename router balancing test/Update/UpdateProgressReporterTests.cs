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
            diagnostic = "apiKey=diagnostic-secret",
            wrappedDiagnostic = "Included updater failed: {\"response\":{\"choices\":[{\"content\":\"nested private response\"}]}}",
        });

        var entry = Assert.Single(reporter.Events);
        Assert.NotEqual(default, entry.At);
        var json = JsonSerializer.Serialize(entry);
        Assert.DoesNotContain("sk-live-secret", json);
        Assert.DoesNotContain("capability-secret", json);
        Assert.DoesNotContain("private prompt", json);
        Assert.DoesNotContain("private response", json);
        Assert.DoesNotContain("diagnostic-secret", json);
        Assert.DoesNotContain("nested private response", json);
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

    [Fact]
    public void Journal_NewReporterInstance_ReadsCrossProcessProgressAndOutcome()
    {
        var root = Directory.CreateTempSubdirectory("rb-progress-journal-");
        var path = Path.Combine(root.FullName, "update-progress.jsonl");
        try
        {
            var first = new UpdateProgressReporter(path);
            first.Report("Download", new { bytes = 1024, total = 2048 });
            first.Complete(ready: true, ComponentUpdateOutcome.RolledBack);

            var second = new UpdateProgressReporter(path);

            Assert.Equal(2, second.Events.Count);
            Assert.Equal("Download", second.Events[0].Phase);
            Assert.Equal(1024, second.Events[0].Details!["bytes"]!.GetValue<int>());
            Assert.Equal(ComponentUpdateOutcome.RolledBack, second.TerminalOutcome);
            Assert.Contains("\"outcome\":\"RolledBack\"", File.ReadAllText(path));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Journal_SecretsAreRedactedBeforePersistence()
    {
        var root = Directory.CreateTempSubdirectory("rb-progress-redaction-");
        var path = Path.Combine(root.FullName, "update-progress.jsonl");
        try
        {
            var reporter = new UpdateProgressReporter(path);
            reporter.Report("Download", new { apiKey = "sk-live-secret", prompt = "private prompt" });

            var journal = File.ReadAllText(path);
            Assert.DoesNotContain("sk-live-secret", journal);
            Assert.DoesNotContain("private prompt", journal);
            Assert.Contains("[redacted]", journal);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Journal_WriteFailure_DoesNotChangeUpdateBehavior()
    {
        var root = Directory.CreateTempSubdirectory("rb-progress-readonly-");
        var path = Path.Combine(root.FullName, "journal-is-directory");
        Directory.CreateDirectory(path);
        var reporter = new UpdateProgressReporter(path);

        reporter.Report("Download");
        reporter.Complete(ready: false, ComponentUpdateOutcome.RecoveryRequired);

        Assert.Equal(2, reporter.Events.Count);
        Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, reporter.TerminalOutcome);
        root.Delete(recursive: true);
    }

    [Fact]
    public void Journal_MalformedLines_AreSkippedWithoutHidingValidEvents()
    {
        var root = Directory.CreateTempSubdirectory("rb-progress-malformed-");
        var path = Path.Combine(root.FullName, "update-progress.jsonl");
        try
        {
            var writer = new UpdateProgressReporter(path);
            writer.Report("Valid");
            File.WriteAllText(path, "{}\n[]\n" + File.ReadAllText(path));

            var reader = new UpdateProgressReporter(path);

            Assert.Equal("Valid", Assert.Single(reader.Events).Phase);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Journal_NormalReportAfterAnotherReporterCommits_DoesNotRestoreOldOutcome()
    {
        var root = Directory.CreateTempSubdirectory("rb-progress-outcome-order-");
        var path = Path.Combine(root.FullName, "update-progress.jsonl");
        try
        {
            var first = new UpdateProgressReporter(path);
            var second = new UpdateProgressReporter(path);
            first.Complete(ready: false, ComponentUpdateOutcome.RecoveryRequired);
            second.Complete(ready: true, ComponentUpdateOutcome.Committed);

            first.Report("Cleanup");

            var reader = new UpdateProgressReporter(path);
            Assert.Equal(ComponentUpdateOutcome.Committed, reader.TerminalOutcome);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Journal_WriteFailureAfterPreviousOutcome_UsesLatestMemoryTerminal()
    {
        var root = Directory.CreateTempSubdirectory("rb-progress-terminal-write-failure-");
        var path = Path.Combine(root.FullName, "update-progress.jsonl");
        try
        {
            var reporter = new UpdateProgressReporter(path);
            reporter.Complete(ready: true, ComponentUpdateOutcome.Committed);
            File.SetAttributes(path, FileAttributes.ReadOnly);

            reporter.Complete(ready: false, ComponentUpdateOutcome.RecoveryRequired);

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, reporter.TerminalOutcome);
        }
        finally
        {
            if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Journal_AbandonedMutex_StillWritesAndReleasesForNextEvent()
    {
        var root = Directory.CreateTempSubdirectory("rb-progress-abandoned-");
        var path = Path.Combine(root.FullName, "update-progress.jsonl");
        var mutexName = "Local\\RouterBalancing.UpdateProgress." + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        var abandoned = new Thread(() =>
        {
            var mutex = new Mutex(false, mutexName);
            mutex.WaitOne();
        });
        abandoned.Start();
        abandoned.Join();
        var reporter = new UpdateProgressReporter(path);
        try
        {
            reporter.Report("Recovered");
            reporter.Report("Next");

            Assert.Equal(2, File.ReadAllLines(path).Length);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Journal_PartialTail_StartsNextEventOnNewLine()
    {
        var root = Directory.CreateTempSubdirectory("rb-progress-tail-");
        var path = Path.Combine(root.FullName, "update-progress.jsonl");
        try
        {
            File.WriteAllText(path, "{\"phase\":\"interrupted\"");
            var reporter = new UpdateProgressReporter(path);

            reporter.Report("Recovered");

            var lines = File.ReadAllLines(path);
            Assert.Equal(2, lines.Length);
            Assert.Equal("Recovered", JsonDocument.Parse(lines[1]).RootElement.GetProperty("phase").GetString());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Journal_ExistingReader_SeesEventsWrittenLaterByAnotherProcess()
    {
        var root = Directory.CreateTempSubdirectory("rb-progress-live-read-");
        var path = Path.Combine(root.FullName, "update-progress.jsonl");
        try
        {
            var reader = new UpdateProgressReporter(path);
            var writer = new UpdateProgressReporter(path);
            Assert.Empty(reader.Events);

            writer.Report("StartupReadiness");
            writer.Complete(ready: true, ComponentUpdateOutcome.Committed);

            Assert.Contains("StartupReadiness", reader.Events.Select(entry => entry.Phase));
            Assert.Equal(ComponentUpdateOutcome.Committed, reader.TerminalOutcome);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Journal_ConcurrentReporters_DoNotInterleaveLines()
    {
        var root = Directory.CreateTempSubdirectory("rb-progress-concurrent-");
        var path = Path.Combine(root.FullName, "update-progress.jsonl");
        try
        {
            var first = new UpdateProgressReporter(path);
            var second = new UpdateProgressReporter(path);
            Parallel.For(0, 40, index =>
            {
                var reporter = index % 2 == 0 ? first : second;
                reporter.Report("ComponentUpdate", new { index });
            });

            var lines = File.ReadAllLines(path);
            Assert.Equal(40, lines.Length);
            Assert.All(lines, line => Assert.NotNull(JsonDocument.Parse(line)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
