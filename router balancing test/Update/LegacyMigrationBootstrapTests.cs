using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.LegacyMigrationBootstrap;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.Core.Update;

namespace router_balancing_test.Update;

public sealed class LegacyMigrationBootstrapTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-bootstrap-").FullName;
    private readonly string _state;

    public LegacyMigrationBootstrapTests()
    {
        _state = Directory.CreateTempSubdirectory("rb-bootstrap-state-").FullName;
    }

    [Fact]
    public async Task Migrate_ValidNestedPackage_CommitsAndStartsNewApp()
    {
        WriteMetadata();
        Directory.CreateDirectory(Path.Combine(_root, "Generations", "staging"));
        Directory.CreateDirectory(Path.Combine(_root, "LegacyBackup"));
        File.WriteAllText(Path.Combine(_root, "LegacyBackup", "guard.txt"), "guard");
        File.WriteAllText(Path.Combine(_root, "legacy-migration.json"), "journal");
        File.WriteAllText(Path.Combine(_root, "router-balancing-launcher.cmd"), "launcher");
        File.WriteAllText(Path.Combine(_root, "start-current-generation.ps1"), "launcher");
        File.WriteAllText(Path.Combine(_root, "LegacyRecovery.ps1"), "recovery");
        File.WriteAllText(Path.Combine(_root, "LegacyRecovery.cmd"), "recovery");
        WriteOuterBundle();
        File.WriteAllText(Path.Combine(_state, "router-balancing.db"), "user-database");
        var runner = new FakeProcessRunner();
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.True(exit == 0, File.ReadAllText(Path.Combine(_state, "legacy-bootstrap-result.json")));
        Assert.Equal(2, runner.RunCommands.Count);
        Assert.Contains("--defer-legacy-restore", runner.RunCommands[1].Arguments);
        Assert.Equal(Path.Combine(_root, "Generations", "1.13.5-legacy", "App", "router-balancing.exe"),
            runner.StartCommands[0].FileName);
        var rootApp = Path.Combine(_root, "App", "router-balancing.exe");
        Assert.Equal(rootApp, runner.StartCommands[1].FileName);
        var outcome = ReadOutcome();
        Assert.Equal("Committed", outcome.RootElement.GetProperty("state").GetString());
        Assert.Equal("1.13.5", outcome.RootElement.GetProperty("releaseId").GetString());
        Assert.Equal(_root, outcome.RootElement.GetProperty("generationDirectory").GetString());
        Assert.Equal(4242, outcome.RootElement.GetProperty("appProcessId").GetInt32());
        Assert.False(Directory.Exists(Path.Combine(_root, "LegacyMigration")));
        Assert.False(Directory.Exists(Path.Combine(_root, "LegacyBackup")));
        Assert.False(Directory.Exists(Path.Combine(_root, "Generations")));
        Assert.False(File.Exists(Path.Combine(_root, "legacy-migration.json")));
        Assert.False(File.Exists(Path.Combine(_root, "router-balancing-launcher.cmd")));
        Assert.False(File.Exists(Path.Combine(_root, "start-current-generation.ps1")));
        Assert.False(File.Exists(Path.Combine(_root, "LegacyRecovery.ps1")));
        Assert.False(File.Exists(Path.Combine(_root, "LegacyRecovery.cmd")));
        Assert.Equal("user-database", File.ReadAllText(Path.Combine(_state, "router-balancing.db")));
        GenerationPackageInspector.ValidateCurrentPayload(_root);

        var secondExit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(0, secondExit);
        Assert.Equal(2, runner.RunCommands.Count);
        Assert.Equal(3, runner.StartCommands.Count);
        Assert.Equal(rootApp, runner.StartCommands[2].FileName);
    }

    [Fact]
    public async Task Migrate_LegacyResidue_EvacuatesUnlistedFilesAndCommits()
    {
        WriteMetadata();
        Directory.CreateDirectory(Path.Combine(_root, "Generations", "staging"));
        WriteOuterBundle();
        // Residue của bản cài flat v1.12.4: updater mới giải nén đè lên nhưng không xóa file cũ.
        Directory.CreateDirectory(Path.Combine(_root, "wwwroot"));
        Directory.CreateDirectory(Path.Combine(_root, "pt-BR"));
        File.WriteAllText(Path.Combine(_root, "wwwroot", "legacy-index.html"), "legacy");
        File.WriteAllText(Path.Combine(_root, "pt-BR", "legacy.resources.dll"), "legacy");
        File.WriteAllText(Path.Combine(_root, "legacy-migration.json"), "journal");
        Directory.CreateDirectory(Path.Combine(_root, "operator-backup"));
        File.WriteAllText(Path.Combine(_root, "operator-backup", "config.json"), "operator");
        var quarantine = PreviousReleaseRecovery.ResolveQuarantineDirectory(
            _root, "legacy-flat-payload-quarantine");
        var runner = new FakeProcessRunner();
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.True(exit == 0, File.ReadAllText(Path.Combine(_state, "legacy-bootstrap-result.json")));
        Assert.Equal("Committed", ReadOutcome().RootElement.GetProperty("state").GetString());
        Assert.False(Directory.Exists(Path.Combine(_root, "wwwroot")));
        Assert.False(File.Exists(Path.Combine(_root, "pt-BR", "legacy.resources.dll")));
        Assert.False(Directory.Exists(quarantine));
        // Persistent data phải sống sót evacuation (khác residue: không nằm trong quarantine bị xóa).
        Assert.True(File.Exists(Path.Combine(_root, "operator-backup", "config.json")));
        using var stableManifest = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(_root, "bundle.json")));
        Assert.DoesNotContain("wwwroot/legacy-index.html", stableManifest.RootElement
            .GetProperty("files").EnumerateArray()
            .Select(file => file.GetProperty("path").GetString()));
        GenerationPackageInspector.ValidateCurrentPayload(_root);
    }

    [Fact]
    public async Task Migrate_LegacyResidue_RestoresQuarantinedFilesWhenCommitFails()
    {
        WriteMetadata();
        Directory.CreateDirectory(Path.Combine(_root, "Generations", "staging"));
        WriteOuterBundle();
        Directory.CreateDirectory(Path.Combine(_root, "wwwroot"));
        File.WriteAllText(Path.Combine(_root, "wwwroot", "legacy-index.html"), "legacy");
        var quarantine = PreviousReleaseRecovery.ResolveQuarantineDirectory(
            _root, "legacy-flat-payload-quarantine");
        // Call 1 = App từ nested generation; call 2 = App từ root trong CompleteAsync.
        var runner = new FakeProcessRunner { AppStartExceptionOnCall = 2 };
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(1, exit);
        var outcome = ReadOutcome();
        Assert.Equal("RecoveryRequired", outcome.RootElement.GetProperty("state").GetString());
        Assert.Contains("Root App readiness failed",
            outcome.RootElement.GetProperty("error").GetString());
        Assert.True(File.Exists(Path.Combine(_root, "wwwroot", "legacy-index.html")));
        Assert.False(Directory.Exists(quarantine));
    }

    [Fact]
    public async Task Migrate_GenerationsMoveRetriesTransientLockAndCommits()
    {
        WriteMetadata();
        Directory.CreateDirectory(Path.Combine(_root, "Generations", "staging"));
        WriteOuterBundle();
        // Process giữ CWD bên trong Generations chặn Directory.Move của cả cây — cùng cơ chế
        // với con WebView2 của nested App sống sót sau exact-PID kill (crashpad/browser).
        using var holder = Process.Start(new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.Combine(_root, "Generations", "staging"),
            ArgumentList = { "-NoProfile", "-Command", "Start-Sleep -Seconds 4" },
        })!;
        var runner = new FakeProcessRunner();
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));
        try
        {
            var exit = await orchestrator.RunAsync(CancellationToken.None);

            Assert.True(exit == 0, File.ReadAllText(Path.Combine(_state, "legacy-bootstrap-result.json")));
            Assert.Equal("Committed", ReadOutcome().RootElement.GetProperty("state").GetString());
        }
        finally
        {
            try
            {
                if (!holder.HasExited) holder.Kill(entireProcessTree: true);
                holder.WaitForExit(5000);
            }
            catch (InvalidOperationException) { }
        }
    }

    [Fact]
    public async Task Migrate_LegacyStateQuarantine_RestoresToCurrentInstallRoot()
    {
        WriteMetadata();
        Directory.CreateDirectory(Path.Combine(_root, "Generations", "staging"));
        Directory.CreateDirectory(Path.Combine(_root, "LegacyBackup"));
        WriteOuterBundle();
        var legacyQuarantine = Path.Combine(_state, "legacy-flat-payload-quarantine-webview2");
        var legacyCache = Path.Combine(legacyQuarantine, "router-balancing.exe.WebView2",
            "EBWebView", "BrowserMetrics", "legacy.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyCache)!);
        File.WriteAllText(legacyCache, "legacy-state");
        File.WriteAllText(Path.Combine(legacyQuarantine, "payload-root.txt"), _root);
        var runner = new FakeProcessRunner { AppStartExceptionOnCall = 1 };
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.True(File.Exists(Path.Combine(_root, "router-balancing.exe.WebView2",
            "EBWebView", "BrowserMetrics", "legacy.pma")));
        Assert.False(Directory.Exists(legacyQuarantine));
    }

    [Fact]
    public async Task Migrate_RootReadinessFailure_RestoresGuardStateWithoutPreviousDownload()
    {
        WriteMetadata();
        Directory.CreateDirectory(Path.Combine(_root, "Generations", "staging"));
        File.WriteAllText(Path.Combine(_root, "Generations", "staging", "candidate.tmp"), "candidate");
        WriteOuterBundle();
        Directory.CreateDirectory(Path.Combine(_state, "runtime"));
        File.WriteAllText(Path.Combine(_state, "runtime", "owner-epoch"), Guid.NewGuid().ToString());
        File.WriteAllText(Path.Combine(_state, "router-balancing.db"), "user-database");
        var runner = new FakeProcessRunner { AppStartExceptionOnCall = 2 };
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Equal("RecoveryRequired", ReadOutcome().RootElement.GetProperty("state").GetString());
        Assert.True(runner.StartCommands.Count == 2,
            File.ReadAllText(Path.Combine(_state, "legacy-bootstrap-result.json")));
        Assert.DoesNotContain(runner.StartCommands, command => command.Arguments.Contains("--restore"));
        Assert.True(File.Exists(Path.Combine(_root, "LegacyMigration", "metadata.json")));
        Assert.True(File.Exists(Path.Combine(_root, "Generations", "staging", "candidate.tmp")));
        Assert.True(File.Exists(Path.Combine(_state, "runtime", "owner-epoch")));
        Assert.Equal("user-database", File.ReadAllText(Path.Combine(_state, "router-balancing.db")));
        GenerationBundleManifestLoader.LoadAndValidate(_root, "1.13.5", "win-x64");
    }

    [Fact]
    public async Task Migrate_RootFailureThenNextStart_RerunsCleanupInsteadOfCommittingNested()
    {
        WriteMetadata();
        var generation = Path.Combine(_root, "Generations", "1.13.5-legacy");
        var runner = new FakeProcessRunner { AppStartExceptionOnCall = 2 };
        runner.RunCompleted = (_, count) =>
        {
            if (count != 2) return;
            Directory.CreateDirectory(Path.Combine(generation, "App"));
            Directory.CreateDirectory(Path.Combine(generation, "Owner"));
            File.WriteAllText(Path.Combine(generation, "App", "router-balancing.exe"), "nested-app");
            File.WriteAllText(Path.Combine(generation, "Owner", "RouterBalancing.SocketOwner.exe"), "nested-owner");
            File.WriteAllText(Path.Combine(_state, "owner-launch.json"), JsonSerializer.Serialize(new
            {
                ownerExecutablePath = Path.Combine(generation, "Owner", "RouterBalancing.SocketOwner.exe"),
                generationDirectory = generation,
                packagePath = Path.Combine(_root, "Generations", "packages", "package.zip"),
                signaturePath = Path.Combine(_root, "Generations", "packages", "package.zip.sig"),
                publicKeyBase64 = "public-key",
                port = 5280,
                roleDirectory = Path.Combine(_state, "runtime"),
            }));
        };
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));
        _ = await orchestrator.RunAsync(CancellationToken.None);
        runner.AppStartExceptionOnCall = null;

        var secondExit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(0, secondExit);
        Assert.Equal(4, runner.RunCommands.Count);
        Assert.Equal(Path.Combine(_root, "App", "router-balancing.exe"),
            runner.StartCommands[^1].FileName);
        Assert.False(Directory.Exists(Path.Combine(_root, "LegacyMigration")));
        Assert.False(Directory.Exists(Path.Combine(_root, "Generations")));
        Assert.Equal("1.13.5", ReadOutcome().RootElement.GetProperty("releaseId").GetString());
    }

    [Fact]
    public async Task Migrate_CommitDeleteFailure_PreservesEvidenceAndNextStartResumes()
    {
        WriteMetadata();
        Directory.CreateDirectory(Path.Combine(_state, "runtime"));
        File.WriteAllText(Path.Combine(_state, "runtime", "owner-epoch"), Guid.NewGuid().ToString());
        var runner = new FakeProcessRunner();
        FileStream? locked = null;
        runner.AppStarted = (_, count) =>
        {
            if (count != 2) return;
            var quarantine = Assert.Single(Directory.GetDirectories(Path.Combine(
                _state, "legacy-rollback-state")));
            locked = new FileStream(Path.Combine(quarantine, "runtime", "owner-epoch"),
                FileMode.Open, FileAccess.Read, FileShare.None);
        };
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));
        try
        {
            var firstExit = await orchestrator.RunAsync(CancellationToken.None);

            Assert.Equal(1, firstExit);
            var failure = ReadOutcome();
            Assert.Equal("RecoveryRequired", failure.RootElement.GetProperty("state").GetString());
            Assert.Equal("1.13.5", failure.RootElement.GetProperty("releaseId").GetString());
            Assert.Equal(_root, failure.RootElement.GetProperty("generationDirectory").GetString());
            Assert.Equal(4242, failure.RootElement.GetProperty("appProcessId").GetInt32());
            Assert.True(File.Exists(Path.Combine(_state, "guard-cleanup.json")));
            var quarantinePattern = $".{new DirectoryInfo(_root).Name}.guard-cleanup-*";
            Assert.Single(Directory.GetDirectories(Directory.GetParent(_root)!.FullName, quarantinePattern));
            await locked!.DisposeAsync();
            locked = null;
            runner.AppStarted = null;

            var secondExit = await orchestrator.RunAsync(CancellationToken.None);

            Assert.Equal(0, secondExit);
            Assert.False(File.Exists(Path.Combine(_state, "guard-cleanup.json")));
            Assert.Empty(Directory.GetDirectories(Directory.GetParent(_root)!.FullName, quarantinePattern));
            Assert.Equal("Committed", ReadOutcome().RootElement.GetProperty("state").GetString());
            GenerationPackageInspector.ValidateCurrentPayload(_root);
        }
        finally
        {
            if (locked is not null) await locked.DisposeAsync();
        }
    }

    [Fact]
    public async Task Cleanup_PartialManifestWrite_RestoresOuterBundleAndPayload()
    {
        WriteMetadata();
        var outer = await File.ReadAllBytesAsync(Path.Combine(_root, "bundle.json"));
        var runner = new FakeProcessRunner();
        var cleanup = new LegacyMigrationCleanup(_root, _state, runner,
            writeManifestAsync: async (path, _, _) =>
            {
                await File.WriteAllTextAsync(path, "partial");
                throw new IOException("Injected partial write.");
            });

        _ = await Assert.ThrowsAsync<IOException>(() => cleanup.CompleteAsync(
            "1.13.5-legacy", CancellationToken.None));
        await cleanup.RollbackAsync();

        Assert.Equal(outer, await File.ReadAllBytesAsync(Path.Combine(_root, "bundle.json")));
        Assert.True(File.Exists(Path.Combine(_root, "LegacyMigration", "metadata.json")));
    }

    [Fact]
    public async Task Cleanup_PendingBeforeRootCommit_NextStartRestoresAndRetries()
    {
        WriteMetadata();
        var failingCleanup = new LegacyMigrationCleanup(_root, _state, new FakeProcessRunner(),
            writeManifestAsync: async (path, _, _) =>
            {
                await File.WriteAllTextAsync(path, "partial");
                throw new IOException("Interrupted before root readiness.");
            });
        _ = await Assert.ThrowsAsync<IOException>(() => failingCleanup.CompleteAsync(
            "1.13.5-legacy", CancellationToken.None));
        var runner = new FakeProcessRunner();
        var restoredBeforeStage = false;
        runner.RunCompleted = (_, count) =>
        {
            if (count == 1) restoredBeforeStage = File.Exists(Path.Combine(
                _root, "LegacyMigration", "metadata.json"));
        };
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.True(restoredBeforeStage);
        Assert.Equal(2, runner.RunCommands.Count);
        Assert.False(File.Exists(Path.Combine(_state, "guard-cleanup.json")));
        GenerationPackageInspector.ValidateCurrentPayload(_root);
    }

    [Fact]
    public async Task Cleanup_InterruptedMidQuarantine_RestoresBeforeMigrationStage()
    {
        WriteMetadata();
        var quarantine = Path.Combine(Directory.GetParent(_root)!.FullName,
            $".{new DirectoryInfo(_root).Name}.guard-cleanup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(quarantine);
        File.WriteAllText(Path.Combine(_state, "guard-cleanup.json"), JsonSerializer.Serialize(new
        {
            phase = "Quarantining",
            quarantine,
            runtimeQuarantine = (string?)null,
        }));
        Directory.Move(Path.Combine(_root, "LegacyMigration"), Path.Combine(quarantine, "LegacyMigration"));
        var runner = new FakeProcessRunner();
        var restoredBeforeStage = false;
        runner.RunCompleted = (_, count) =>
        {
            if (count == 1) restoredBeforeStage = File.Exists(Path.Combine(
                _root, "LegacyMigration", "metadata.json"));
        };
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.True(restoredBeforeStage);
        Assert.Equal(2, runner.RunCommands.Count);
        Assert.False(File.Exists(Path.Combine(_state, "guard-cleanup.json")));
        GenerationPackageInspector.ValidateCurrentPayload(_root);
    }

    [Fact]
    public async Task Cleanup_RuntimeQuarantineFailure_RestoresAlreadyMovedState()
    {
        WriteMetadata();
        var first = Path.Combine(_state, "owner-launch.json");
        var second = Path.Combine(_state, "current-generation.json");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        var runner = new FakeProcessRunner();
        var cleanup = new LegacyMigrationCleanup(_root, _state, runner);
        await using var locked = new FileStream(second, FileMode.Open, FileAccess.Read, FileShare.None);

        _ = await Assert.ThrowsAnyAsync<Exception>(() => cleanup.CompleteAsync(
            "1.13.5-legacy", CancellationToken.None));
        await cleanup.RollbackAsync();

        Assert.Equal("first", File.ReadAllText(first));
        Assert.True(File.Exists(second));
        Assert.True(File.Exists(Path.Combine(_root, "LegacyMigration", "metadata.json")));
    }

    [Fact]
    public async Task Cleanup_InvalidOuterProtocol_DoesNotChangePayload()
    {
        WriteMetadata();
        var bundle = Path.Combine(_root, "bundle.json");
        var outer = await File.ReadAllTextAsync(bundle);
        await File.WriteAllTextAsync(bundle, outer.Replace("\"protocolMajor\":1", "\"protocolMajor\":2"));
        var runner = new FakeProcessRunner();
        var cleanup = new LegacyMigrationCleanup(_root, _state, runner);

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => cleanup.CompleteAsync(
            "1.13.5-legacy", CancellationToken.None));
        await cleanup.RollbackAsync();

        Assert.Empty(runner.StartCommands);
        Assert.True(File.Exists(Path.Combine(_root, "LegacyMigration", "metadata.json")));
        Assert.Equal(outer.Replace("\"protocolMajor\":1", "\"protocolMajor\":2"),
            await File.ReadAllTextAsync(bundle));
    }

    [Fact]
    public async Task Migrate_AppReadinessFailure_LaunchesPreviousPackageRestoreWithoutCommittedOutcome()
    {
        WriteMetadata();
        var runner = new FakeProcessRunner
        {
            LegacyReadinessException = new TimeoutException("Dashboard was not ready."),
        };
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(1, exit);
        var watcher = Assert.Single(runner.StartCommands, command => command.Arguments.Contains("--restore"));
        Assert.Contains("--download-previous", watcher.Arguments);
        Assert.Contains("true", watcher.Arguments);
        Assert.False(File.Exists(Path.Combine(_state, "legacy-bootstrap-result.json")));
    }

    [Fact]
    public async Task Migrate_DebugTrustOverride_IsForwardedToNestedUpdater()
    {
        WriteMetadata();
        Environment.SetEnvironmentVariable("ROUTER_BALANCING_RELEASE_PUBLIC_KEY", "debug-test-key");
        try
        {
            var runner = new FakeProcessRunner();
            var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
                new MigrationOutcomeStore(_state));

            var exit = await orchestrator.RunAsync(CancellationToken.None);

            Assert.Equal(0, exit);
            Assert.Contains("debug-test-key", runner.RunCommands[0].Arguments);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RELEASE_PUBLIC_KEY", null);
        }
    }

    [Fact]
    public async Task Migrate_InstallRootWithTrailingSeparator_Commits()
    {
        WriteMetadata();
        var runner = new FakeProcessRunner();
        var orchestrator = new LegacyMigrationOrchestrator(_root + Path.DirectorySeparatorChar,
            _state, runner, new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal("Committed", ReadOutcome().RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Migrate_PortOverride_IsForwardedToOwnerMigration()
    {
        WriteMetadata();
        Environment.SetEnvironmentVariable("ROUTER_BALANCING_LEGACY_MIGRATION_PORT", "5444");
        try
        {
            var runner = new FakeProcessRunner();
            var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
                new MigrationOutcomeStore(_state));

            var exit = await orchestrator.RunAsync(CancellationToken.None);

            Assert.Equal(0, exit);
            Assert.Contains("5444", runner.RunCommands[1].Arguments);
            Assert.DoesNotContain("5280", runner.RunCommands[1].Arguments);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_LEGACY_MIGRATION_PORT", null);
        }
    }

    [Fact]
    public async Task StableLaunch_CommittedRecord_StartsOnlyRecordedApp()
    {
        var generation = Path.Combine(_root, "Generations", "1.13.5-legacy");
        Directory.CreateDirectory(Path.Combine(generation, "App"));
        Directory.CreateDirectory(Path.Combine(generation, "Owner"));
        File.WriteAllText(Path.Combine(generation, "App", "router-balancing.exe"), "app");
        File.WriteAllText(Path.Combine(generation, "Owner", "RouterBalancing.SocketOwner.exe"), "owner");
        File.WriteAllText(Path.Combine(generation, "bundle.json"), "{\"releaseId\":\"1.13.5-legacy\"}");
        File.WriteAllText(Path.Combine(_state, "owner-launch.json"), JsonSerializer.Serialize(new
        {
            ownerExecutablePath = Path.Combine(generation, "Owner", "RouterBalancing.SocketOwner.exe"),
            generationDirectory = generation,
            packagePath = Path.Combine(_root, "Generations", "packages", "package.zip"),
            signaturePath = Path.Combine(_root, "Generations", "packages", "package.zip.sig"),
            publicKeyBase64 = "public-key",
            port = 5280,
            roleDirectory = Path.Combine(_state, "runtime"),
            lanAccess = false,
        }));
        var runner = new FakeProcessRunner();
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.True(exit == 0, File.ReadAllText(Path.Combine(_state, "legacy-bootstrap-result.json")));
        Assert.Empty(runner.RunCommands);
        var start = Assert.Single(runner.StartCommands);
        Assert.Equal(Path.Combine(generation, "App", "router-balancing.exe"), start.FileName);
        Assert.Equal(Path.Combine(_state, "webview2"), start.WebViewDirectory);
    }

    [Fact]
    public async Task StableLaunch_AfterAppReadiness_WritesCommittedTerminalProgress()
    {
        var generation = Path.Combine(_root, "Generations", "1.13.5-legacy");
        Directory.CreateDirectory(Path.Combine(generation, "App"));
        Directory.CreateDirectory(Path.Combine(generation, "Owner"));
        File.WriteAllText(Path.Combine(generation, "App", "router-balancing.exe"), "app");
        File.WriteAllText(Path.Combine(generation, "Owner", "RouterBalancing.SocketOwner.exe"), "owner");
        File.WriteAllText(Path.Combine(generation, "bundle.json"), "{\"releaseId\":\"1.13.5-legacy\"}");
        File.WriteAllText(Path.Combine(_state, "owner-launch.json"), JsonSerializer.Serialize(new
        {
            ownerExecutablePath = Path.Combine(generation, "Owner", "RouterBalancing.SocketOwner.exe"),
            generationDirectory = generation,
            packagePath = Path.Combine(_root, "Generations", "packages", "package.zip"),
            signaturePath = Path.Combine(_root, "Generations", "packages", "package.zip.sig"),
            publicKeyBase64 = "public-key",
            port = 5280,
            roleDirectory = Path.Combine(_state, "runtime"),
            lanAccess = false,
        }));
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, new FakeProcessRunner(),
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(0, exit);
        var progress = new UpdateProgressReporter(Path.Combine(_state, "update-progress.jsonl"));
        Assert.Equal(ComponentUpdateOutcome.Committed, progress.TerminalOutcome);
        Assert.Equal("Committed", progress.Events.Last().Phase);
    }

    [Fact]
    public async Task StableLaunch_MissingBundleIdentity_ReturnsRecoveryRequired()
    {
        var generation = Path.Combine(_root, "Generations", "1.13.5-legacy");
        Directory.CreateDirectory(Path.Combine(generation, "App"));
        Directory.CreateDirectory(Path.Combine(generation, "Owner"));
        File.WriteAllText(Path.Combine(generation, "App", "router-balancing.exe"), "app");
        File.WriteAllText(Path.Combine(generation, "Owner", "RouterBalancing.SocketOwner.exe"), "owner");
        File.WriteAllText(Path.Combine(_state, "owner-launch.json"), JsonSerializer.Serialize(new
        {
            ownerExecutablePath = Path.Combine(generation, "Owner", "RouterBalancing.SocketOwner.exe"),
            generationDirectory = generation,
            packagePath = Path.Combine(_root, "Generations", "packages", "package.zip"),
            signaturePath = Path.Combine(_root, "Generations", "packages", "package.zip.sig"),
            publicKeyBase64 = "public-key",
            port = 5280,
            roleDirectory = Path.Combine(_state, "runtime"),
        }));
        var runner = new FakeProcessRunner();
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Empty(runner.StartCommands);
        Assert.Equal("RecoveryRequired", ReadOutcome().RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task StableLaunch_RootPayloadAppFailureWithoutQuarantine_KeepsRecoveryRequired()
    {
        // Root payload sạch (không WebView2 cache, bundle.json không có danh sách file →
        // không quarantine): run này KHÔNG sửa payload → không phải "candidate đã ghi trong
        // update"; giữ hành vi cũ RecoveryRequired, không launch watcher rollback phá install
        // đã commit (OCR T040 gate).
        Directory.CreateDirectory(Path.Combine(_root, "App"));
        Directory.CreateDirectory(Path.Combine(_root, "Owner"));
        File.WriteAllText(Path.Combine(_root, "App", "router-balancing.exe"), "root-app");
        File.WriteAllText(Path.Combine(_root, "Owner", "RouterBalancing.SocketOwner.exe"), "root-owner");
        File.WriteAllText(Path.Combine(_root, "bundle.json"), """{"releaseId":"1.13.6"}""");
        var runner = new FakeProcessRunner { AppStartException = new InvalidOperationException("App launch failed") };
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.DoesNotContain(runner.StartCommands, command => command.Arguments.Contains("--restore"));
        Assert.Equal("RecoveryRequired", ReadOutcome().RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task StableLaunch_RootPayloadAppFailureWithWebViewQuarantine_LaunchesPreviousPackageRestore()
    {
        // Component layout flat-swap tại install root + WebView2 cache có sẵn → run này quarantine
        // payload (thay đổi thật). App startup failure phải trở về previous stable
        // (US3 scenario 2): watcher tải v1.12.4 từ GitHub và ghi RolledBack sau restore.
        Directory.CreateDirectory(Path.Combine(_root, "App"));
        Directory.CreateDirectory(Path.Combine(_root, "Owner"));
        File.WriteAllText(Path.Combine(_root, "App", "router-balancing.exe"), "root-app");
        File.WriteAllText(Path.Combine(_root, "Owner", "RouterBalancing.SocketOwner.exe"), "root-owner");
        File.WriteAllText(Path.Combine(_root, "bundle.json"), """{"releaseId":"1.13.6"}""");
        CreateWebViewRuntimeCache();
        var runner = new FakeProcessRunner { AppStartException = new InvalidOperationException("App launch failed") };
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));
        try
        {
            var exit = await orchestrator.RunAsync(CancellationToken.None);

            Assert.Equal(1, exit);
            var watcher = Assert.Single(runner.StartCommands, command => command.Arguments.Contains("--restore"));
            Assert.Contains("--download-previous", watcher.Arguments);
            Assert.Contains("true", watcher.Arguments);
            Assert.Contains("--release-id", watcher.Arguments);
            Assert.Contains("1.13.6", watcher.Arguments);
            Assert.False(File.Exists(Path.Combine(_state, "legacy-bootstrap-result.json")));
        }
        finally
        {
            DeleteWebViewQuarantine();
        }
    }

    [Fact]
    public async Task StableLaunch_WebViewRestoreFailure_StillLaunchesPreviousPackageRestore()
    {
        // OCR T040 HIGH: App launch recreate thư mục WebView2 cache → RestoreWebViewRuntime ném
        // khi destination tồn tại lại; rollback không được vì thế mà chặn — watcher vẫn phải
        // launch, lỗi restore được ghi vào trace.
        Directory.CreateDirectory(Path.Combine(_root, "App"));
        Directory.CreateDirectory(Path.Combine(_root, "Owner"));
        File.WriteAllText(Path.Combine(_root, "App", "router-balancing.exe"), "root-app");
        File.WriteAllText(Path.Combine(_root, "Owner", "RouterBalancing.SocketOwner.exe"), "root-owner");
        File.WriteAllText(Path.Combine(_root, "bundle.json"), """{"releaseId":"1.13.6"}""");
        var webViewRuntime = CreateWebViewRuntimeCache();
        var inner = new FakeProcessRunner { AppStartException = new InvalidOperationException("App launch failed") };
        var runner = new WebViewDestinationRecreator(inner, webViewRuntime);
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));
        try
        {
            var exit = await orchestrator.RunAsync(CancellationToken.None);

            Assert.Equal(1, exit);
            var watcher = Assert.Single(inner.StartCommands, command => command.Arguments.Contains("--restore"));
            Assert.Contains("--download-previous", watcher.Arguments);
            Assert.False(File.Exists(Path.Combine(_state, "legacy-bootstrap-result.json")));
            Assert.Contains("WebViewRestoreFailed",
                File.ReadAllText(Path.Combine(_state, "legacy-stable-trace.log")));
        }
        finally
        {
            DeleteWebViewQuarantine();
        }
    }

    [Fact]
    public async Task StableLaunch_AppStartCancellation_DoesNotTriggerRollback()
    {
        // OCR T040 LOW + plan: "Caller cancellation phải giữ OperationCanceledException" —
        // cancellation không được coi là App startup failure để trigger rollback phá install.
        Directory.CreateDirectory(Path.Combine(_root, "App"));
        Directory.CreateDirectory(Path.Combine(_root, "Owner"));
        File.WriteAllText(Path.Combine(_root, "App", "router-balancing.exe"), "root-app");
        File.WriteAllText(Path.Combine(_root, "Owner", "RouterBalancing.SocketOwner.exe"), "root-owner");
        File.WriteAllText(Path.Combine(_root, "bundle.json"), """{"releaseId":"1.13.6"}""");
        var runner = new FakeProcessRunner { LegacyReadinessException = new OperationCanceledException() };
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.DoesNotContain(runner.StartCommands, command => command.Arguments.Contains("--restore"));
        Assert.Equal("RecoveryRequired", ReadOutcome().RootElement.GetProperty("state").GetString());
    }

    private string CreateWebViewRuntimeCache()
    {
        var webViewRuntime = Path.Combine(_root, "App", "router-balancing.exe.WebView2");
        Directory.CreateDirectory(Path.Combine(webViewRuntime, "EBWebView"));
        File.WriteAllText(Path.Combine(webViewRuntime, "EBWebView", "cache.txt"), "cache");
        return webViewRuntime;
    }

    private void DeleteWebViewQuarantine()
    {
        var parent = Directory.GetParent(_root)?.FullName;
        if (parent is null) return;
        var quarantine = Path.Combine(parent,
            "." + new DirectoryInfo(_root).Name + ".legacy-flat-payload-quarantine-webview2");
        if (Directory.Exists(quarantine)) Directory.Delete(quarantine, recursive: true);
    }

    [Fact]
    public async Task StableLaunch_AfterMigrationCleanup_StartsRootAppWithoutMigrationLoop()
    {
        var installRoot = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;
        var rootEntry = Path.Combine(installRoot, "router-balancing.exe");
        var rootEntryBytes = new byte[] { 0x4d, 0x5a, 0x01 };
        File.WriteAllBytes(rootEntry, rootEntryBytes);
        var rootApp = Path.Combine(installRoot, "App", "router-balancing.exe");
        Directory.CreateDirectory(Path.Combine(installRoot, "App"));
        Directory.CreateDirectory(Path.Combine(installRoot, "Owner"));
        Directory.CreateDirectory(Path.Combine(installRoot, "Keeper"));
        File.WriteAllText(rootApp, "root-app");
        File.WriteAllText(Path.Combine(installRoot, "Owner", "RouterBalancing.SocketOwner.exe"), "root-owner");
        File.WriteAllText(Path.Combine(installRoot, "Keeper", "RouterBalancing.Keeper.exe"), "root-keeper");
        foreach (var relative in new[]
        {
            "App/hostfxr.dll", "App/router-balancing.runtimeconfig.json",
            "Keeper/hostfxr.dll", "Keeper/RouterBalancing.Keeper.runtimeconfig.json",
            "router-balancing.runtimeconfig.json", "hostfxr.dll",
        })
        {
            File.WriteAllText(Path.Combine(installRoot, relative), relative);
        }
        var generations = Path.Combine(installRoot, "Generations");
        var nested = Path.Combine(generations, "1.13.5-legacy");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(_state, "owner-launch.json"), JsonSerializer.Serialize(new
        {
            ownerExecutablePath = Path.Combine(nested, "Owner", "RouterBalancing.SocketOwner.exe"),
            generationDirectory = nested,
        }));
        Directory.CreateDirectory(Path.Combine(_state, "runtime"));
        File.WriteAllText(Path.Combine(_state, "runtime", "owner-epoch"), Guid.NewGuid().ToString());
        Directory.CreateDirectory(Path.Combine(installRoot, "LegacyMigration"));
        Directory.CreateDirectory(Path.Combine(installRoot, "LegacyBackup"));
        File.WriteAllText(Path.Combine(installRoot, "LegacyMigration", "metadata.json"), "{}");
        foreach (var relative in new[]
        {
            "legacy-migration.json", "router-balancing-launcher.cmd", "start-current-generation.ps1",
            "LegacyRecovery.ps1", "LegacyRecovery.cmd",
        })
        {
            File.WriteAllText(Path.Combine(installRoot, relative), relative);
        }
        var persistentDatabase = Path.Combine(_state, "router-balancing.db");
        File.WriteAllText(persistentDatabase, "user-database");

        // T010 spike: cleanup chỉ chạy sau khi nested processes đã dừng; persistent data không thuộc runtime cleanup.
        File.Delete(Path.Combine(_state, "owner-launch.json"));
        Directory.Delete(Path.Combine(_state, "runtime"), recursive: true);
        Directory.Delete(generations, recursive: true);
        Directory.Delete(Path.Combine(installRoot, "LegacyMigration"), recursive: true);
        Directory.Delete(Path.Combine(installRoot, "LegacyBackup"), recursive: true);
        foreach (var relative in new[]
        {
            "legacy-migration.json", "router-balancing-launcher.cmd", "start-current-generation.ps1",
            "LegacyRecovery.ps1", "LegacyRecovery.cmd",
        })
        {
            File.Delete(Path.Combine(installRoot, relative));
        }
        var stableFiles = Directory.EnumerateFiles(installRoot, "*", SearchOption.AllDirectories)
            .Select(path => new
            {
                path = Path.GetRelativePath(installRoot, path).Replace('\\', '/'),
                sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(),
            }).ToArray();
        File.WriteAllText(Path.Combine(installRoot, "bundle.json"), JsonSerializer.Serialize(new
        {
            releaseId = "1.13.5",
            runtimeIdentifier = "win-x64",
            protocolMajor = 1,
            protocolMinorMinimum = 0,
            protocolMinorMaximum = 0,
            appEntryPoint = "App/router-balancing.exe",
            keeperEntryPoint = "Keeper/RouterBalancing.Keeper.exe",
            files = stableFiles,
        }));
        var validated = GenerationPackageInspector.ValidateCurrentPayload(installRoot);
        var runner = new FakeProcessRunner();
        var orchestrator = new LegacyMigrationOrchestrator(installRoot, _state, runner,
            new MigrationOutcomeStore(_state));

        var firstExit = await orchestrator.RunAsync(CancellationToken.None);
        var secondExit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal("1.13.5", validated.ReleaseId);
        Assert.Equal(0, firstExit);
        Assert.Equal(0, secondExit);
        Assert.Empty(runner.RunCommands);
        Assert.Equal(2, runner.StartCommands.Count);
        Assert.All(runner.StartCommands, start => Assert.Equal(rootApp, start.FileName));
        Assert.Equal(rootEntryBytes, File.ReadAllBytes(rootEntry));
        Assert.Equal("user-database", File.ReadAllText(persistentDatabase));
        Assert.False(Directory.Exists(generations));
        Assert.False(Directory.Exists(Path.Combine(installRoot, "LegacyMigration")));
        Assert.False(Directory.Exists(Path.Combine(installRoot, "LegacyBackup")));
        GenerationPackageInspector.ValidateCurrentPayload(installRoot);
    }

    [Fact]
    public async Task Migrate_MissingCommittedGeneration_QuarantinesStaleStateAndMigrates()
    {
        WriteMetadata();
        WriteStaleLaunchRecord(Path.Combine(_root, "Generations", "1.13.0-legacy"));
        File.WriteAllText(Path.Combine(_state, "router-balancing.db"), "user-database");
        var runner = new FakeProcessRunner();
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal(2, runner.RunCommands.Count);
        Assert.Equal("Committed", ReadOutcome().RootElement.GetProperty("state").GetString());
        Assert.Equal(_root, ReadOutcome().RootElement.GetProperty("generationDirectory").GetString());
        var quarantineRoot = Directory.CreateDirectory(Path.Combine(_state, "legacy-rollback-state")).FullName;
        var quarantine = Assert.Single(Directory.GetDirectories(quarantineRoot));
        Assert.Contains("1.13.0-legacy", File.ReadAllText(Path.Combine(quarantine, "current-generation.json")));
        Assert.Equal("user-database", File.ReadAllText(Path.Combine(_state, "router-balancing.db")));
    }

    [Fact]
    public async Task Migrate_PartialCommittedGeneration_PreservesRecoveryState()
    {
        WriteMetadata();
        var generation = Path.Combine(_root, "Generations", "1.13.0-legacy");
        Directory.CreateDirectory(Path.Combine(generation, "App"));
        File.WriteAllText(Path.Combine(generation, "App", "router-balancing.exe"), "partial-app");
        WriteStaleLaunchRecord(generation);
        var runner = new FakeProcessRunner();
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Empty(runner.RunCommands);
        Assert.Equal("RecoveryRequired", ReadOutcome().RootElement.GetProperty("state").GetString());
        Assert.Contains("1.13.0-legacy", File.ReadAllText(Path.Combine(_state, "owner-launch.json")));
        Assert.False(Directory.Exists(Path.Combine(_state, "legacy-rollback-state")));
    }

    private void WriteStaleLaunchRecord(string generation)
    {
        var record = new
        {
            ownerExecutablePath = Path.Combine(generation, "Owner", "RouterBalancing.SocketOwner.exe"),
            generationDirectory = generation,
            packagePath = Path.Combine(_root, "Generations", "packages", "old.zip"),
            signaturePath = Path.Combine(_root, "Generations", "packages", "old.zip.sig"),
            publicKeyBase64 = "old-key",
            port = 5280,
            roleDirectory = Path.Combine(_state, "runtime"),
        };
        File.WriteAllText(Path.Combine(_state, "owner-launch.json"), JsonSerializer.Serialize(record));
        File.WriteAllText(Path.Combine(_state, "current-generation.json"), JsonSerializer.Serialize(new
        {
            releaseId = Path.GetFileName(generation),
            generationDirectory = generation,
        }));
    }

    [Fact]
    public async Task Migrate_InvalidMetadata_LaunchesRestore()
    {
        Directory.CreateDirectory(Path.Combine(_root, "LegacyMigration"));
        File.WriteAllText(Path.Combine(_root, "LegacyMigration", "metadata.json"), """
            {
              "releaseId": "1.13.5-legacy",
              "packagePath": "../package.zip",
              "signaturePath": "LegacyMigration/package.zip.sig",
              "legacyBackupPath": "LegacyBackup/v1.12.4"
            }
            """);
        var runner = new FakeProcessRunner();
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.NotEqual(0, exit);
        Assert.Empty(runner.RunCommands);
        var watcher = Assert.Single(runner.StartCommands);
        Assert.Contains("--restore", watcher.Arguments);
        Assert.True(File.Exists(watcher.FileName));
        Assert.False(File.Exists(Path.Combine(_state, "legacy-bootstrap-result.json")));
    }

    [Fact]
    public async Task Migrate_AppLaunchFailureAfterCommit_LaunchesPreviousPackageRestore()
    {
        WriteMetadata();
        var runner = new FakeProcessRunner { AppStartException = new InvalidOperationException("App launch failed") };
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(1, exit);
        var watcher = Assert.Single(runner.StartCommands, command => command.Arguments.Contains("--restore"));
        Assert.Contains("--download-previous", watcher.Arguments);
        Assert.Contains("true", watcher.Arguments);
        Assert.False(File.Exists(Path.Combine(_state, "legacy-bootstrap-result.json")));
    }

    [Fact]
    public async Task Migrate_AppFailureWhenLaunchLogCannotBeWritten_StillLaunchesPreviousPackageRestore()
    {
        WriteMetadata();
        Directory.CreateDirectory(Path.Combine(_state, "legacy-app-launch.log"));
        var runner = new FakeProcessRunner { AppStartException = new InvalidOperationException("App launch failed") };
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(1, exit);
        var watcher = Assert.Single(runner.StartCommands, command => command.Arguments.Contains("--restore"));
        Assert.Contains("--download-previous", watcher.Arguments);
        Assert.Contains("true", watcher.Arguments);
    }

    [Fact]
    public async Task Migrate_OutcomePersistenceFailureAfterCommit_RestoresGuardState()
    {
        WriteMetadata();
        Directory.CreateDirectory(Path.Combine(_state, "legacy-bootstrap-result.json"));
        var runner = new FakeProcessRunner();
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.DoesNotContain(runner.StartCommands, command => command.Arguments.Contains("--restore"));
        Assert.True(File.Exists(Path.Combine(_root, "LegacyMigration", "metadata.json")));
        Assert.Contains("RecoveryRequired", File.ReadAllText(Path.Combine(
            _state, "legacy-bootstrap-recovery.log")));
    }

    [Fact]
    public async Task SystemRunner_ProcessOutput_IsPersistedForFailureDiagnosis()
    {
        var start = new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false,
        };
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = _state;
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("Write-Output 'stdout-marker'; Write-Output 'apiKey=sk-live-secret'; " +
            "Write-Output '{\"prompt\":\"private prompt\",\"capability\":\"cap-secret\"}'; " +
            "[Console]::Error.WriteLine('stderr-marker'); exit 3");
        var runner = new SystemMigrationProcessRunner();

        var exit = await runner.RunAsync(start, CancellationToken.None);

        Assert.Equal(3, exit);
        var log = File.ReadAllText(Path.Combine(_state, "legacy-updater.log"));
        Assert.Contains("stdout-marker", log);
        Assert.Contains("stderr-marker", log);
        Assert.DoesNotContain("sk-live-secret", log);
        Assert.DoesNotContain("cap-secret", log);
        Assert.DoesNotContain("private prompt", log);
    }

    [Fact]
    public async Task SystemRunner_ChildKeepsOutputOpen_ReturnsAfterParentExit()
    {
        var existingPwshIds = Process.GetProcessesByName("pwsh").Select(process => process.Id).ToHashSet();
        var start = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            UseShellExecute = false,
        };
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = _state;
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("start /b pwsh -NoProfile -Command Start-Sleep -Seconds 30 & echo parent-done & exit");
        start.ArgumentList.Add("--migrate-legacy");
        var runner = new SystemMigrationProcessRunner();

        try
        {
            var exit = await runner.RunAsync(start, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(0, exit);
            Assert.False(start.RedirectStandardOutput);
            Assert.False(start.RedirectStandardError);
        }
        finally
        {
            var children = Process.GetProcessesByName("pwsh").Where(process => !existingPwshIds.Contains(process.Id));
            foreach (var child in children)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                child.Dispose();
            }
        }
    }

    [Fact]
    public async Task RestoreWatcher_OutcomeStoreFailure_WritesRecoveryFallback()
    {
        WriteBackupManifest();
        Directory.CreateDirectory(Path.Combine(_state, "legacy-bootstrap-result.json"));
        var runner = new FakeProcessRunner();
        var watcher = new LegacyRestoreWatcher(_root, _state, runner, new MigrationOutcomeStore(_state));

        var exit = await watcher.RunAsync(99999999, "1.13.5-legacy", CancellationToken.None);

        Assert.Equal(1, exit);
        var fallback = File.ReadAllText(Path.Combine(_state, "legacy-bootstrap-recovery.log"));
        Assert.Contains("RecoveryRequired", fallback);
    }

    [Fact]
    public async Task RestoreWatcher_LogFailure_StillPersistsOutcome()
    {
        WriteBackupManifest();
        Directory.CreateDirectory(Path.Combine(_state, "legacy-restore.log"));
        var runner = new FakeProcessRunner();
        var watcher = new LegacyRestoreWatcher(_root, _state, runner, new MigrationOutcomeStore(_state));

        var exit = await watcher.RunAsync(99999999, "1.13.5-legacy", CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal("RolledBack", ReadOutcome().RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task RestoreWatcher_AllOutcomeWritesFail_PreservesPendingMarker()
    {
        WriteBackupManifest();
        await LegacyRestorePending.MarkAsync(_state, CancellationToken.None);
        Directory.CreateDirectory(Path.Combine(_state, "legacy-bootstrap-result.json"));
        Directory.CreateDirectory(Path.Combine(_state, "legacy-bootstrap-recovery.log"));
        var restore = Directory.CreateDirectory(Path.Combine(_state, "restore")).FullName;
        var watcherCopy = Path.Combine(restore, "router-balancing.exe");
        File.WriteAllText(watcherCopy, "watcher");
        var runner = new FakeProcessRunner();
        var watcher = new LegacyRestoreWatcher(_root, _state, runner, new MigrationOutcomeStore(_state));

        var exit = await watcher.RunAsync(99999999, "1.13.5-legacy", CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.True(File.Exists(Path.Combine(_state, "legacy-restore-pending")));
        Assert.True(File.Exists(watcherCopy));
    }

    [Fact]
    public async Task RestoreLaunch_LogFailure_DoesNotClearPending()
    {
        Directory.CreateDirectory(Path.Combine(_state, "legacy-restore.log"));
        var runner = new FakeProcessRunner();

        await LegacyRestoreWatcher.LaunchAsync(_root, _state, "1.13.5-legacy", runner, CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(_state, "legacy-restore-pending")));
    }

    [Fact]
    public async Task StartAsync_InvalidExecutable_FailsBeforeNativeLaunch()
    {
        var invalid = Path.Combine(_root, "invalid.exe");
        File.WriteAllText(invalid, "not-an-executable");
        var runner = new SystemMigrationProcessRunner();
        var start = new ProcessStartInfo { FileName = invalid, UseShellExecute = false };

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => runner.StartAsync(start, CancellationToken.None));

        Assert.IsType<InvalidDataException>(exception);
    }

    [Fact]
    public async Task Migrate_CleanupFailure_DoesNotLaunchRestoreOrReportRolledBack()
    {
        WriteMetadata();
        var runner = new FakeProcessRunner();
        runner.RunExitCodes = new Queue<int>([2]);
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.NotEqual(0, exit);
        Assert.Empty(runner.StartCommands);
        Assert.Equal("RecoveryRequired", ReadOutcome().RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Migrate_MissingMetadataAndStateDirectory_StillLaunchesRestore()
    {
        Directory.Delete(_state, recursive: true);
        var runner = new FakeProcessRunner();
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.NotEqual(0, exit);
        var watcher = Assert.Single(runner.StartCommands);
        Assert.Contains("--restore", watcher.Arguments);
    }

    [Fact]
    public async Task Migrate_StageFailure_LaunchesCopiedRestoreWatcher()
    {
        WriteMetadata();
        var runner = new FakeProcessRunner();
        runner.RunExitCodes = new Queue<int>([1]);
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.NotEqual(0, exit);
        var watcher = Assert.Single(runner.StartCommands);
        Assert.Contains("--restore", watcher.Arguments);
        Assert.DoesNotContain("--download-previous", watcher.Arguments);
        Assert.StartsWith(Path.Combine(_state, "restore"), watcher.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(watcher.FileName));
        Assert.False(File.Exists(Path.Combine(_state, "legacy-bootstrap-result.json")));
        Assert.Contains("exit code 1", File.ReadAllText(Path.Combine(_state, "legacy-bootstrap-prefailure.log")));
    }

    [Fact]
    public async Task Migrate_MigrationFailure_LaunchesPreviousPackageRestore()
    {
        WriteMetadata();
        var runner = new FakeProcessRunner();
        runner.RunExitCodes = new Queue<int>([0, 1]);
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.NotEqual(0, exit);
        var watcher = Assert.Single(runner.StartCommands, command => command.Arguments.Contains("--restore"));
        Assert.Contains("--download-previous", watcher.Arguments);
        Assert.Contains("true", watcher.Arguments);
    }

    [Fact]
    public async Task RestoreWatcher_Launch_PassesParentStartTime()
    {
        var runner = new FakeProcessRunner();
        try
        {
            _ = await LegacyRestoreWatcher.LaunchAsync(_root, _state, "1.13.5-legacy",
                runner, CancellationToken.None);
            var watcher = Assert.Single(runner.StartCommands);
            var expectedTicks = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks.ToString();
            Assert.Contains("--parent-started-utc-ticks", watcher.Arguments);
            Assert.Contains(expectedTicks, watcher.Arguments);
        }
        finally
        {
            LegacyRestorePending.Complete(_state);
        }
    }

    [Fact]
    public async Task RestoreWatcher_PostCopyFailure_UsesPreviousPackageRecoveryAndStartsLegacy()
    {
        File.WriteAllText(Path.Combine(_root, "router-balancing.exe"), "failed-app");
        File.WriteAllText(Path.Combine(_root, "component-manifest.json"), "failed-manifest");
        File.WriteAllText(Path.Combine(_state, "router-balancing.db"), "user-database");
        var runner = new FakeProcessRunner();
        var watcher = new LegacyRestoreWatcher(_root, _state, runner, new MigrationOutcomeStore(_state));
        var recoveryCalled = false;

        var exit = await watcher.RunPostCopyAsync(99999999, "1.13.5-legacy", async (readiness, _) =>
        {
            recoveryCalled = true;
            File.WriteAllText(Path.Combine(_root, "router-balancing.exe"), "downloaded-legacy");
            File.Delete(Path.Combine(_root, "component-manifest.json"));
            return await readiness()
                ? ComponentUpdateOutcome.RolledBack : ComponentUpdateOutcome.RecoveryRequired;
        }, CancellationToken.None);

        Assert.True(exit == 0, File.ReadAllText(Path.Combine(_state, "legacy-restore.log")));
        Assert.True(recoveryCalled);
        Assert.Equal("downloaded-legacy", File.ReadAllText(Path.Combine(_root, "router-balancing.exe")));
        Assert.False(File.Exists(Path.Combine(_root, "component-manifest.json")));
        Assert.Equal("user-database", File.ReadAllText(Path.Combine(_state, "router-balancing.db")));
        Assert.Equal("RolledBack", ReadOutcome().RootElement.GetProperty("state").GetString());
        Assert.Equal(Path.Combine(_root, "router-balancing.exe"), Assert.Single(runner.StartCommands).FileName);
    }

    [Fact]
    public async Task RestoreWatcher_PreviousRecoveryFailure_PreservesFailedPayloadAndOutcome()
    {
        File.WriteAllText(Path.Combine(_root, "router-balancing.exe"), "failed-app");
        File.WriteAllText(Path.Combine(_root, "component-manifest.json"), "failed-manifest");
        var runner = new FakeProcessRunner();
        var watcher = new LegacyRestoreWatcher(_root, _state, runner, new MigrationOutcomeStore(_state));
        var recoveryCalled = false;

        var exit = await watcher.RunPostCopyAsync(99999999, "1.13.5-legacy", (_, _) =>
        {
            recoveryCalled = true;
            return Task.FromResult(ComponentUpdateOutcome.RecoveryRequired);
        }, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.True(recoveryCalled);
        Assert.Equal("failed-app", File.ReadAllText(Path.Combine(_root, "router-balancing.exe")));
        Assert.Equal("failed-manifest", File.ReadAllText(Path.Combine(_root, "component-manifest.json")));
        Assert.Equal("RecoveryRequired", ReadOutcome().RootElement.GetProperty("state").GetString());
        Assert.Empty(runner.StartCommands);
        var progress = new UpdateProgressReporter(Path.Combine(_state, "update-progress.jsonl"));
        Assert.Contains("Rollback", progress.Events.Select(entry => entry.Phase));
        Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, progress.TerminalOutcome);
    }

    [Fact]
    public async Task RestoreWatcherShadow_AfterOwnerExit_DeletesCopiedWatcher()
    {
        var restore = Directory.CreateDirectory(Path.Combine(_state, "restore")).FullName;
        File.WriteAllText(Path.Combine(restore, "router-balancing.exe"), "watcher");
        using var owner = Process.Start(new ProcessStartInfo
        {
            FileName = "pwsh",
            Arguments = "-NoProfile -Command \"Start-Sleep -Seconds 2\"",
            UseShellExecute = false,
        })!;

        LegacyRestoreWatcher.ScheduleRestoreDirectoryCleanup(_state, owner.Id,
            owner.StartTime.ToUniversalTime().Ticks);

        for (var attempt = 0; attempt < 100 && Directory.Exists(restore); attempt++)
            await Task.Delay(100);
        Assert.False(Directory.Exists(restore));
        await owner.WaitForExitAsync();
    }

    [Fact]
    public async Task RestoreWatcher_RestoresReleasedHashesAndStartsLegacy()
    {
        WriteBackupManifest();
        var runtime = Directory.CreateDirectory(Path.Combine(_state, "runtime")).FullName;
        File.WriteAllText(Path.Combine(_state, "owner-launch.json"), "stale-launch");
        File.WriteAllText(Path.Combine(_state, "current-generation.json"), "stale-generation");
        File.WriteAllText(Path.Combine(runtime, "owner-epoch"), "stale-epoch");
        File.WriteAllText(Path.Combine(runtime, "ui-owner.json"), "stale-ui");
        File.WriteAllText(Path.Combine(runtime, "updater-owner.json"), "stale-updater");
        File.WriteAllText(Path.Combine(_state, "router-balancing.db"), "user-database");
        var runner = new FakeProcessRunner();
        var watcher = new LegacyRestoreWatcher(_root, _state, runner, new MigrationOutcomeStore(_state));

        var exit = await watcher.RunAsync(99999999, "1.13.5-legacy", CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal("legacy-app", File.ReadAllText(Path.Combine(_root, "router-balancing.exe")));
        Assert.Equal("legacy-deps", File.ReadAllText(Path.Combine(_root, "router-balancing.deps.json")));
        Assert.Equal("legacy-config", File.ReadAllText(Path.Combine(_root, "router-balancing.runtimeconfig.json")));
        Assert.Equal("legacy-host", File.ReadAllText(Path.Combine(_root, "hostfxr.dll")));
        var outcome = ReadOutcome();
        Assert.Equal("RolledBack", outcome.RootElement.GetProperty("state").GetString());
        Assert.Equal(4242, outcome.RootElement.GetProperty("legacyProcessId").GetInt32());
        var start = Assert.Single(runner.StartCommands);
        Assert.Equal(_state, start.DataDirectory);
        Assert.False(File.Exists(Path.Combine(_state, "owner-launch.json")));
        Assert.False(File.Exists(Path.Combine(_state, "current-generation.json")));
        var quarantineRoot = Directory.CreateDirectory(Path.Combine(_state, "legacy-rollback-state")).FullName;
        var quarantine = Assert.Single(Directory.GetDirectories(quarantineRoot));
        Assert.Equal("stale-launch", File.ReadAllText(Path.Combine(quarantine, "owner-launch.json")));
        Assert.Equal("stale-generation", File.ReadAllText(Path.Combine(quarantine, "current-generation.json")));
        Assert.Equal("stale-epoch", File.ReadAllText(Path.Combine(quarantine, "runtime", "owner-epoch")));
        Assert.Equal("stale-ui", File.ReadAllText(Path.Combine(quarantine, "runtime", "ui-owner.json")));
        Assert.Equal("stale-updater", File.ReadAllText(Path.Combine(quarantine, "runtime", "updater-owner.json")));
        Assert.Equal("user-database", File.ReadAllText(Path.Combine(_state, "router-balancing.db")));
    }

    [Fact]
    public async Task RestoreWatcher_ParentStartTimeMismatch_RestoresWithoutWaiting()
    {
        WriteBackupManifest();
        var start = new ProcessStartInfo { FileName = "pwsh", UseShellExecute = false };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("Start-Sleep -Seconds 30");
        using var parent = Process.Start(start) ?? throw new InvalidOperationException("Cannot start parent fixture.");
        try
        {
            var mismatchedTicks = parent.StartTime.ToUniversalTime().Ticks + 1;
            var runner = new FakeProcessRunner();
            var watcher = new LegacyRestoreWatcher(_root, _state, runner, new MigrationOutcomeStore(_state));
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var exit = await watcher.RunAsync(parent.Id, mismatchedTicks, "1.13.5-legacy", cancellation.Token);

            Assert.Equal(0, exit);
            Assert.Equal("RolledBack", ReadOutcome().RootElement.GetProperty("state").GetString());
        }
        finally
        {
            if (!parent.HasExited) parent.Kill(entireProcessTree: true);
            await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task RestoreWatcher_ParentExitTimeout_WritesRecoveryRequiredWithoutRestore()
    {
        WriteBackupManifest();
        var start = new ProcessStartInfo { FileName = "pwsh", UseShellExecute = false };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("Start-Sleep -Seconds 30");
        using var parent = Process.Start(start) ?? throw new InvalidOperationException("Cannot start parent fixture.");
        try
        {
            var runner = new FakeProcessRunner();
            var watcher = new LegacyRestoreWatcher(_root, _state, runner, new MigrationOutcomeStore(_state),
                TimeSpan.FromMilliseconds(50));
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var exit = await watcher.RunAsync(parent.Id, parent.StartTime.ToUniversalTime().Ticks,
                "1.13.5-legacy", cancellation.Token);

            Assert.Equal(1, exit);
            var outcome = ReadOutcome().RootElement;
            Assert.Equal("RecoveryRequired", outcome.GetProperty("state").GetString());
            Assert.Contains(parent.Id.ToString(), outcome.GetProperty("error").GetString());
            Assert.Empty(runner.StartCommands);
        }
        finally
        {
            if (!parent.HasExited) parent.Kill(entireProcessTree: true);
            await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task RestoreWatcher_LegacyReadinessFailure_ReturnsRecoveryRequiredWithoutRolledBack()
    {
        WriteBackupManifest();
        var runner = new FakeProcessRunner
        {
            LegacyReadinessException = new TimeoutException("Legacy App did not expose a healthy listener."),
        };
        var watcher = new LegacyRestoreWatcher(_root, _state, runner, new MigrationOutcomeStore(_state));

        var exit = await watcher.RunAsync(99999999, "1.13.5-legacy", CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Equal("RecoveryRequired", ReadOutcome().RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task RestoreWatcher_BackupHashMismatch_DoesNotModifyRootOrLaunch()
    {
        WriteBackupManifest();
        var manifestPath = Path.Combine(_root, "LegacyBackup", "v1.12.4", "manifest.json");
        var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var files = manifest.RootElement.GetProperty("files").EnumerateArray().Select(file =>
            new { path = file.GetProperty("path").GetString(), sha256 = new string('0', 64),
                length = file.GetProperty("length").GetInt64() }).ToArray();
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            sourceVersion = "1.12.4.0",
            files,
            allowedRootCollisions = new[] { "router-balancing.exe" },
        }));
        var before = File.ReadAllText(Path.Combine(_root, "router-balancing.exe"));
        var runner = new FakeProcessRunner();
        var watcher = new LegacyRestoreWatcher(_root, _state, runner, new MigrationOutcomeStore(_state));

        var exit = await watcher.RunAsync(99999999, "1.13.5-legacy", CancellationToken.None);

        Assert.NotEqual(0, exit);
        Assert.Equal(before, File.ReadAllText(Path.Combine(_root, "router-balancing.exe")));
        Assert.Empty(runner.StartCommands);
        Assert.Equal("RecoveryRequired", ReadOutcome().RootElement.GetProperty("state").GetString());
    }

    private void WriteBackupManifest()
    {
        var backup = Path.Combine(_root, "LegacyBackup", "v1.12.4");
        Directory.CreateDirectory(backup);
        var files = new List<object>();
        foreach (var pair in new Dictionary<string, string>
        {
            ["router-balancing.exe"] = "legacy-app",
            ["router-balancing.deps.json"] = "legacy-deps",
            ["router-balancing.runtimeconfig.json"] = "legacy-config",
            ["hostfxr.dll"] = "legacy-host",
        })
        {
            File.WriteAllText(Path.Combine(backup, pair.Key), pair.Value);
            File.WriteAllText(Path.Combine(_root, pair.Key), "bootstrapper");
            files.Add(new
            {
                path = pair.Key,
                sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(backup, pair.Key))))
                    .ToLowerInvariant(),
                length = pair.Value.Length,
            });
        }
        File.WriteAllText(Path.Combine(backup, "manifest.json"), JsonSerializer.Serialize(new
        {
            sourceVersion = "1.12.4.0",
            files,
            allowedRootCollisions = new[] { "router-balancing.exe", "router-balancing.runtimeconfig.json", "hostfxr.dll" },
        }));
    }

    [Fact]
    public async Task Migrate_MissingMetadata_LaunchesRestoreWithoutReleaseIdentity()
    {
        var runner = new FakeProcessRunner();
        var orchestrator = new LegacyMigrationOrchestrator(_root, _state, runner,
            new MigrationOutcomeStore(_state));

        var exit = await orchestrator.RunAsync(CancellationToken.None);

        Assert.NotEqual(0, exit);
        var watcher = Assert.Single(runner.StartCommands);
        Assert.Contains("--restore", watcher.Arguments);
        Assert.DoesNotContain("--release-id", watcher.Arguments);
        Assert.True(File.Exists(watcher.FileName));
    }

    private void WriteMetadata()
    {
        Directory.CreateDirectory(Path.Combine(_root, "LegacyMigration"));
        Directory.CreateDirectory(Path.Combine(_root, "App"));
        Directory.CreateDirectory(Path.Combine(_root, "Owner"));
        Directory.CreateDirectory(Path.Combine(_root, "Keeper"));
        File.WriteAllText(Path.Combine(_root, "App", "RouterBalancing.Updater.exe"), "updater");
        File.WriteAllText(Path.Combine(_root, "App", "router-balancing.exe"), "root-app");
        File.WriteAllText(Path.Combine(_root, "App", "hostfxr.dll"), "app-host");
        File.WriteAllText(Path.Combine(_root, "App", "router-balancing.runtimeconfig.json"), "app-config");
        File.WriteAllText(Path.Combine(_root, "Owner", "RouterBalancing.SocketOwner.exe"), "root-owner");
        File.WriteAllText(Path.Combine(_root, "Keeper", "RouterBalancing.Keeper.exe"), "root-keeper");
        File.WriteAllText(Path.Combine(_root, "Keeper", "hostfxr.dll"), "keeper-host");
        File.WriteAllText(Path.Combine(_root, "Keeper", "RouterBalancing.Keeper.runtimeconfig.json"), "keeper-config");
        File.WriteAllText(Path.Combine(_root, "router-balancing.exe"), "root-entry");
        File.WriteAllText(Path.Combine(_root, "router-balancing.runtimeconfig.json"), "root-config");
        File.WriteAllText(Path.Combine(_root, "hostfxr.dll"), "root-host");
        File.WriteAllText(Path.Combine(_root, "LegacyMigration", "metadata.json"), """
            {
              "releaseId": "1.13.5-legacy",
              "packagePath": "LegacyMigration/package.zip",
              "signaturePath": "LegacyMigration/package.zip.sig",
              "legacyBackupPath": "LegacyBackup/v1.12.4"
            }
            """);
        File.WriteAllText(Path.Combine(_root, "LegacyMigration", "package.zip"), "nested");
        File.WriteAllText(Path.Combine(_root, "LegacyMigration", "package.zip.sig"), "signature");
        WriteOuterBundle();
    }

    private void WriteOuterBundle()
    {
        var files = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Where(path => !path.Equals(Path.Combine(_root, "bundle.json"), StringComparison.OrdinalIgnoreCase))
            .Select(path => new
            {
                path = Path.GetRelativePath(_root, path).Replace('\\', '/'),
                sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(),
            }).ToArray();
        File.WriteAllText(Path.Combine(_root, "bundle.json"), JsonSerializer.Serialize(new
        {
            releaseId = "1.13.5",
            runtimeIdentifier = "win-x64",
            protocolMajor = 1,
            protocolMinorMinimum = 0,
            protocolMinorMaximum = 0,
            appEntryPoint = "App/router-balancing.exe",
            keeperEntryPoint = "Keeper/RouterBalancing.Keeper.exe",
            files,
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    private JsonDocument ReadOutcome() => JsonDocument.Parse(
        File.ReadAllText(Path.Combine(_state, "legacy-bootstrap-result.json")));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        if (Directory.Exists(_state)) Directory.Delete(_state, recursive: true);
    }
}

internal sealed class FakeProcessRunner : IMigrationProcessRunner
{
    public List<FakeCommand> RunCommands { get; } = [];
    public List<FakeCommand> StartCommands { get; } = [];
    public Queue<int> RunExitCodes { get; set; } = new([0, 0]);
    public Exception? StartException { get; set; }
    public Exception? AppStartException { get; set; }
    public int? AppStartExceptionOnCall { get; set; }
    public Exception? LegacyReadinessException { get; set; }
    public Action<ProcessStartInfo, int>? RunCompleted { get; set; }
    public Action<ProcessStartInfo, int>? AppStarted { get; set; }
    private int _appStartCalls;

    public Task<int> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        RunCommands.Add(Capture(startInfo));
        var result = RunExitCodes.Count > 0 ? RunExitCodes.Dequeue() : 0;
        RunCompleted?.Invoke(startInfo, RunCommands.Count);
        return Task.FromResult(result);
    }

    public Task<int> StartAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        StartCommands.Add(Capture(startInfo));
        if (StartException is not null) throw StartException;
        return Task.FromResult(4242);
    }

    public Task<int> StartAppAndWaitAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        StartCommands.Add(Capture(startInfo));
        _appStartCalls++;
        if (AppStartExceptionOnCall == _appStartCalls)
            throw new InvalidOperationException("Root App readiness failed.");
        if (AppStartException is not null) throw AppStartException;
        if (LegacyReadinessException is not null) throw LegacyReadinessException;
        AppStarted?.Invoke(startInfo, _appStartCalls);
        return Task.FromResult(4242);
    }

    public Task<int> StartLegacyAndWaitAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        StartCommands.Add(Capture(startInfo));
        if (StartException is not null) throw StartException;
        if (LegacyReadinessException is not null) throw LegacyReadinessException;
        return Task.FromResult(4242);
    }

    private static FakeCommand Capture(ProcessStartInfo start) => new(start.FileName,
        start.ArgumentList.Select(argument => argument.ToString()).ToArray(),
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"],
        start.Environment.TryGetValue("WEBVIEW2_USER_DATA_FOLDER", out var webviewDirectory)
            ? webviewDirectory : null);
}

internal sealed record FakeCommand(string FileName, string[] Arguments, string? DataDirectory,
    string? WebViewDirectory);

/// <summary>Mô phỏng App launch recreate thư mục WebView2 cache trước khi readiness fail.</summary>
internal sealed class WebViewDestinationRecreator : IMigrationProcessRunner
{
    private readonly FakeProcessRunner _inner;
    private readonly string _destination;

    internal WebViewDestinationRecreator(FakeProcessRunner inner, string destination)
    {
        _inner = inner;
        _destination = destination;
    }

    public Task<int> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken) =>
        _inner.RunAsync(startInfo, cancellationToken);

    public Task<int> StartAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken) =>
        _inner.StartAsync(startInfo, cancellationToken);

    public Task<int> StartAppAndWaitAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_destination);
        File.WriteAllText(Path.Combine(_destination, "recreated.txt"), "recreated");
        return _inner.StartAppAndWaitAsync(startInfo, cancellationToken);
    }

    public Task<int> StartLegacyAndWaitAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken) =>
        _inner.StartLegacyAndWaitAsync(startInfo, cancellationToken);
}
