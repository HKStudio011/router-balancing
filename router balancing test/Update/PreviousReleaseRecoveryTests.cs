using System.IO.Compression;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.Core.Update;
using RouterBalancing.LegacyMigrationBootstrap;

namespace router_balancing_test.Update;

public sealed class PreviousReleaseRecoveryTests
{
    [Fact]
    public async Task RestoreAsync_DownloadsAndVerifiesOnlyFailedComponent()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-recovery-");
        await using var server = new PreviousReleaseServer();
        try
        {
            var previous = install.FullName;
            var owner = Path.Combine(previous, "Owner", "RouterBalancing.SocketOwner.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(owner)!);
            File.WriteAllText(owner, "owner-current");
            var failedFile = Path.Combine(previous, "App", "new-only.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(failedFile)!);
            File.WriteAllText(failedFile, "new-only");
            var failedManifest = new ComponentUpdateManifest
            {
                ReleaseId = "failed",
                ProtocolMajor = 1,
                Components =
                {
                    new ComponentPayload(ComponentKind.App, true, "failed",
                        [new ComponentFile("App/new-only.dll", new string('a', 64))]),
                },
            };
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, previous, failedManifest);

            Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
            Assert.Equal("previous-app", File.ReadAllText(Path.Combine(previous, "App", "router-balancing.exe")));
            Assert.Equal("owner-current", File.ReadAllText(owner));
            Assert.False(File.Exists(failedFile));
            Assert.Equal("/v1.12.4/router-balancing-v1.12.4-win.zip", server.ZipPath);
            Assert.Equal("/v1.12.4/router-balancing-v1.12.4-win.zip.sig", server.SignaturePath);
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_RestoresPreviousManifestsWhenPresent()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-manifest-");
        await using var server = new PreviousReleaseServer(includeManifest: true);
        try
        {
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));
            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName,
                new ComponentUpdateManifest { ReleaseId = "failed", ProtocolMajor = 1 });

            Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
            Assert.Equal("1.12.4", JsonDocument.Parse(File.ReadAllText(
                Path.Combine(install.FullName, "bundle.json"))).RootElement.GetProperty("releaseId").GetString());
            Assert.Equal("1.12.4", JsonDocument.Parse(File.ReadAllText(
                Path.Combine(install.FullName, "component-manifest.json"))).RootElement.GetProperty("releaseId").GetString());
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_MissingPreviousManifest_DeletesFailedManifest()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-missing-manifest-");
        await using var server = new PreviousReleaseServer();
        try
        {
            File.WriteAllText(Path.Combine(install.FullName, "component-manifest.json"), "failed");
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName,
                new ComponentUpdateManifest { ReleaseId = "failed", ProtocolMajor = 1 });

            Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
            Assert.False(File.Exists(Path.Combine(install.FullName, "component-manifest.json")));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_MismatchedPreviousRelease_ReturnsRecoveryRequired()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-wrong-release-");
        await using var server = new PreviousReleaseServer(includeManifest: true, manifestReleaseId: "1.12.3");
        try
        {
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName,
                new ComponentUpdateManifest { ReleaseId = "failed", ProtocolMajor = 1 });

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_ManifestPathOutsideComponent_DoesNotDeleteOtherComponents()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-prefix-guard-");
        await using var server = new PreviousReleaseServer();
        try
        {
            var owner = Path.Combine(install.FullName, "Owner", "owner.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(owner)!);
            File.WriteAllText(owner, "owner-current");
            var failedManifest = new ComponentUpdateManifest
            {
                ReleaseId = "failed",
                ProtocolMajor = 1,
                Components =
                {
                    new ComponentPayload(ComponentKind.App, true, "failed",
                        [new ComponentFile("Owner/owner.dll", new string('a', 64))]),
                },
            };
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName, failedManifest);

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.Equal("owner-current", File.ReadAllText(owner));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_MalformedLaterPath_DoesNotDeleteEarlierValidFiles()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-atomic-paths-");
        await using var server = new PreviousReleaseServer();
        try
        {
            var valid = Path.Combine(install.FullName, "App", "valid.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(valid)!);
            File.WriteAllText(valid, "keep");
            var failedManifest = new ComponentUpdateManifest
            {
                ReleaseId = "failed",
                ProtocolMajor = 1,
                Components =
                {
                    new ComponentPayload(ComponentKind.App, true, "failed",
                    [
                        new ComponentFile("App/valid.dll", new string('a', 64)),
                        new ComponentFile("App/../escape.dll", new string('b', 64)),
                    ]),
                },
            };
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName, failedManifest);

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.Equal("keep", File.ReadAllText(valid));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_PackageContainsDirectoryEntries_RollsBack()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-directories-");
        await using var server = new PreviousReleaseServer(includeDirectoryEntries: true);
        try
        {
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName,
                new ComponentUpdateManifest { ReleaseId = "failed", ProtocolMajor = 1 });

            Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
            Assert.Equal("previous-app", File.ReadAllText(
                Path.Combine(install.FullName, "App", "router-balancing.exe")));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_MissingPreviousRelease_ReturnsRecoveryRequiredWithoutDeleting()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-missing-");
        await using var server = new PreviousReleaseServer(returnsNotFound: true);
        try
        {
            var current = Path.Combine(install.FullName, "App", "current.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(current)!);
            File.WriteAllText(current, "current");
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v0.0.0", ComponentKind.App, install.FullName,
                new ComponentUpdateManifest { ReleaseId = "current", ProtocolMajor = 1 });

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.Equal("current", File.ReadAllText(current));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_InvalidSignature_ReturnsRecoveryRequiredWithoutDeleting()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-signature-");
        await using var server = new PreviousReleaseServer(invalidSignature: true);
        try
        {
            var current = Path.Combine(install.FullName, "App", "current.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(current)!);
            File.WriteAllText(current, "current");
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName,
                new ComponentUpdateManifest { ReleaseId = "current", ProtocolMajor = 1 });

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.Equal("current", File.ReadAllText(current));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task QuarantinePreviousFlatFiles_MovesOnlyPreviousPayloadAndRestoresOnFailure()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-flat-quarantine-");
        var quarantine = install.FullName + "-quarantine";
        await using var server = new PreviousReleaseServer(flatLegacy: true);
        try
        {
            File.WriteAllText(Path.Combine(install.FullName, "AboutAssets.txt"), "previous-about-assets");
            Directory.CreateDirectory(Path.Combine(install.FullName, "App"));
            File.WriteAllText(Path.Combine(install.FullName, "App", "new.dll"), "new");
            File.WriteAllText(Path.Combine(install.FullName, "bundle.json"),
                "{\"releaseId\":\"candidate\",\"files\":[{\"path\":\"App/new.dll\",\"sha256\":\"00\"}]}");
            File.WriteAllText(Path.Combine(install.FullName, "operator-backup.json"), "keep");
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            Assert.True(PreviousReleaseRecovery.HasUnlistedFiles(install.FullName));
            await recovery.QuarantinePreviousFlatFilesAsync("v1.12.4", install.FullName, quarantine);

            Assert.False(File.Exists(Path.Combine(install.FullName, "AboutAssets.txt")));
            Assert.True(File.Exists(Path.Combine(quarantine, "AboutAssets.txt")));
            Assert.True(File.Exists(Path.Combine(install.FullName, "App", "new.dll")));
            Assert.True(File.Exists(Path.Combine(install.FullName, "operator-backup.json")));

            PreviousReleaseRecovery.RestorePreviousFlatFiles(install.FullName, quarantine);
            Assert.True(File.Exists(Path.Combine(install.FullName, "AboutAssets.txt")));
            Assert.False(Directory.Exists(quarantine));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task QuarantinePreviousFlatFiles_RemovesDirectoriesLeftEmptyByMovedFiles()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-flat-empty-directories-");
        var quarantine = install.FullName + "-quarantine";
        await using var server = new PreviousReleaseServer(flatLegacy: true);
        try
        {
            var moved = Path.Combine(install.FullName, "content", "inside.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
            File.WriteAllText(moved, "previous-content");
            Directory.CreateDirectory(Path.Combine(install.FullName, "App"));
            File.WriteAllText(Path.Combine(install.FullName, "App", "new.dll"), "new");
            File.WriteAllText(Path.Combine(install.FullName, "bundle.json"),
                "{\"releaseId\":\"candidate\",\"files\":[{\"path\":\"App/new.dll\",\"sha256\":\"00\"}]}");
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            await recovery.QuarantinePreviousFlatFilesAsync("v1.12.4", install.FullName, quarantine);

            Assert.False(Directory.Exists(Path.Combine(install.FullName, "content")));
            Assert.True(File.Exists(Path.Combine(quarantine, "content", "inside.txt")));
            Assert.True(File.Exists(Path.Combine(install.FullName, "App", "new.dll")));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task QuarantinePreviousFlatFiles_RecordsSourceRootForRestore()
    {
        var parent = Directory.CreateTempSubdirectory("rb-previous-flat-root-");
        var generation = Path.Combine(parent.FullName, "Generations", "release-a");
        var wrongRoot = Path.Combine(parent.FullName, "wrong-root");
        var quarantine = Path.Combine(parent.FullName, "quarantine");
        Directory.CreateDirectory(generation);
        Directory.CreateDirectory(wrongRoot);
        await using var server = new PreviousReleaseServer(flatLegacy: true);
        try
        {
            File.WriteAllText(Path.Combine(generation, "AboutAssets.txt"), "previous-about-assets");
            File.WriteAllText(Path.Combine(generation, "bundle.json"),
                "{\"releaseId\":\"candidate\",\"files\":[]}");

            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));
            await recovery.QuarantinePreviousFlatFilesAsync("v1.12.4", generation, quarantine);

            PreviousReleaseRecovery.RestorePreviousFlatFiles(parent.FullName, quarantine);

            Assert.True(File.Exists(Path.Combine(generation, "AboutAssets.txt")));
            Assert.False(File.Exists(Path.Combine(wrongRoot, "AboutAssets.txt")));
            Assert.False(Directory.Exists(quarantine));
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }

    [Fact]
    public void RestorePreviousFlatFiles_MarkerOutsideInstallRoot_IsRejected()
    {
        var parent = Directory.CreateTempSubdirectory("rb-previous-flat-untrusted-root-");
        var install = Path.Combine(parent.FullName, "install");
        var outside = Path.Combine(parent.FullName, "outside");
        var quarantine = Path.Combine(parent.FullName, "quarantine");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(quarantine);
        try
        {
            File.WriteAllText(Path.Combine(quarantine, "__quarantine-root.txt"), outside);
            File.WriteAllText(Path.Combine(quarantine, "payload.txt"), "payload");

            Assert.Throws<InvalidDataException>(() =>
                PreviousReleaseRecovery.RestorePreviousFlatFiles(install, quarantine));

            Assert.True(File.Exists(Path.Combine(quarantine, "payload.txt")));
            Assert.False(File.Exists(Path.Combine(outside, "payload.txt")));
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestorePreviousFlatFiles_MarkerThroughAncestorJunction_IsRejected()
    {
        var parent = Directory.CreateTempSubdirectory("rb-previous-flat-junction-parent-");
        var install = Path.Combine(parent.FullName, "install");
        var outside = Path.Combine(parent.FullName, "outside");
        var generations = Path.Combine(install, "Generations");
        var quarantine = Path.Combine(parent.FullName, "quarantine");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(quarantine);
        var junction = Path.Combine(install, "Generations-junction");
        try
        {
            var start = new ProcessStartInfo { FileName = "cmd.exe", UseShellExecute = false };
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add("mklink");
            start.ArgumentList.Add("/J");
            start.ArgumentList.Add(junction);
            start.ArgumentList.Add(outside);
            using var link = Process.Start(start) ?? throw new InvalidOperationException("Cannot create junction.");
            await link.WaitForExitAsync();
            Assert.Equal(0, link.ExitCode);
            Directory.Move(junction, generations);

            File.WriteAllText(Path.Combine(quarantine, "__quarantine-root.txt"),
                Path.Combine(generations, "release-a"));
            File.WriteAllText(Path.Combine(quarantine, "payload.txt"), "payload");

            Assert.Throws<InvalidDataException>(() =>
                PreviousReleaseRecovery.RestorePreviousFlatFiles(install, quarantine));

            Assert.True(File.Exists(Path.Combine(quarantine, "payload.txt")));
            Assert.False(Directory.Exists(Path.Combine(outside, "release-a")));
        }
        finally
        {
            if (Directory.Exists(generations)) new DirectoryInfo(generations).Delete();
            parent.Delete(recursive: true);
        }
    }

    [Fact]
    public void RestorePreviousFlatFiles_EmptyMarkerWithoutPayload_RemovesQuarantine()
    {
        var parent = Directory.CreateTempSubdirectory("rb-previous-flat-empty-marker-");
        var install = Path.Combine(parent.FullName, "install");
        var quarantine = Path.Combine(parent.FullName, "quarantine");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(quarantine);
        try
        {
            File.WriteAllText(Path.Combine(quarantine, "__quarantine-root.txt"), " ");

            PreviousReleaseRecovery.RestorePreviousFlatFiles(install, quarantine);

            Assert.False(Directory.Exists(quarantine));
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }

    [Fact]
    public void ResolveQuarantineDirectory_KeepsQuarantineOnPayloadVolume()
    {
        var install = Directory.CreateTempSubdirectory("rb-quarantine-root-");
        var state = Directory.CreateTempSubdirectory("rb-quarantine-state-");
        try
        {
            var resolved = PreviousReleaseRecovery.ResolveQuarantineDirectory(
                install.FullName, "legacy-flat-payload-quarantine-webview2");

            Assert.Equal(
                Path.Combine(Path.GetDirectoryName(install.FullName)!,
                    $".{install.Name}.legacy-flat-payload-quarantine-webview2"),
                resolved);
            Assert.StartsWith(Path.GetDirectoryName(install.FullName)!, resolved, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(state.FullName, resolved, StringComparison.OrdinalIgnoreCase);
            Assert.ThrowsAny<ArgumentException>(() =>
                PreviousReleaseRecovery.ResolveQuarantineDirectory(install.FullName, "../escape"));
        }
        finally
        {
            install.Delete(recursive: true);
            state.Delete(recursive: true);
        }
    }

    [Fact]
    public void QuarantineWebViewRuntime_ExistingArtifact_RestoresOnFailure()
    {
        var install = Directory.CreateTempSubdirectory("rb-webview-quarantine-");
        var quarantine = install.FullName + "-quarantine";
        try
        {
            var artifact = Path.Combine(install.FullName, "App", "router-balancing.exe.WebView2",
                "EBWebView", "BrowserMetrics", "BrowserMetrics-test.pma");
            Directory.CreateDirectory(Path.GetDirectoryName(artifact)!);
            File.WriteAllText(artifact, "cache");
            var legacyArtifact = Path.Combine(install.FullName, "router-balancing.exe.WebView2",
                "EBWebView", "BrowserMetrics", "BrowserMetrics-legacy.pma");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyArtifact)!);
            File.WriteAllText(legacyArtifact, "legacy-cache");

            Assert.True(PreviousReleaseRecovery.QuarantineWebViewRuntime(install.FullName, quarantine));
            Assert.False(Directory.Exists(Path.GetDirectoryName(artifact)));
            Assert.False(Directory.Exists(Path.GetDirectoryName(legacyArtifact)));
            Assert.True(File.Exists(Path.Combine(quarantine, "App", "router-balancing.exe.WebView2",
                "EBWebView", "BrowserMetrics", "BrowserMetrics-test.pma")));
            Assert.True(File.Exists(Path.Combine(quarantine, "router-balancing.exe.WebView2",
                "EBWebView", "BrowserMetrics", "BrowserMetrics-legacy.pma")));

            PreviousReleaseRecovery.RestoreWebViewRuntime(install.FullName, quarantine);
            Assert.True(File.Exists(artifact));
            Assert.True(File.Exists(legacyArtifact));
            Assert.False(Directory.Exists(quarantine));
        }
        finally
        {
            install.Delete(recursive: true);
            if (Directory.Exists(quarantine)) Directory.Delete(quarantine, recursive: true);
        }
    }

    [Fact]
    public void QuarantineWebViewRuntime_EmptyQuarantineAfterMetadataFailure_Retries()
    {
        var install = Directory.CreateTempSubdirectory("rb-webview-metadata-retry-");
        var quarantine = install.FullName + "-quarantine";
        try
        {
            var artifact = Path.Combine(install.FullName, "router-balancing.exe.WebView2",
                "EBWebView", "BrowserMetrics", "BrowserMetrics-retry.pma");
            Directory.CreateDirectory(Path.GetDirectoryName(artifact)!);
            File.WriteAllText(artifact, "cache");
            Directory.CreateDirectory(quarantine);

            Assert.True(PreviousReleaseRecovery.QuarantineWebViewRuntime(install.FullName, quarantine));
            Assert.False(File.Exists(artifact));

            PreviousReleaseRecovery.RestoreWebViewRuntime(install.FullName, quarantine);
            Assert.True(File.Exists(artifact));
        }
        finally
        {
            install.Delete(recursive: true);
            if (Directory.Exists(quarantine)) Directory.Delete(quarantine, recursive: true);
        }
    }

    [Fact]
    public void QuarantineWebViewRuntime_NestedGenerationResume_RestoresToRecordedRoot()
    {
        var install = Directory.CreateTempSubdirectory("rb-webview-nested-resume-");
        var generation = Path.Combine(install.FullName, "Generations", "release-a");
        var quarantine = install.FullName + "-quarantine";
        try
        {
            var artifact = Path.Combine(generation, "App", "router-balancing.exe.WebView2",
                "EBWebView", "BrowserMetrics", "nested.pma");
            Directory.CreateDirectory(Path.GetDirectoryName(artifact)!);
            File.WriteAllText(artifact, "nested-cache");
            var unrelated = Path.Combine(install.FullName, "App", "router-balancing.exe.WebView2",
                "EBWebView", "BrowserMetrics", "root.pma");
            Directory.CreateDirectory(Path.GetDirectoryName(unrelated)!);
            File.WriteAllText(unrelated, "root-cache");

            Assert.True(PreviousReleaseRecovery.QuarantineWebViewRuntime(generation, quarantine));
            PreviousReleaseRecovery.RestoreWebViewRuntime(install.FullName, quarantine);

            Assert.True(File.Exists(artifact));
            Assert.True(File.Exists(unrelated));
            Assert.False(Directory.Exists(quarantine));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public void HasUnlistedFiles_WebViewRuntime_DoesNotRequirePreviousDownload()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-webview-data-");
        try
        {
            var artifact = Path.Combine(install.FullName, "App", "router-balancing.exe.WebView2",
                "EBWebView", "BrowserMetrics", "BrowserMetrics-test.pma");
            Directory.CreateDirectory(Path.GetDirectoryName(artifact)!);
            File.WriteAllText(artifact, "cache");
            var legacyArtifact = Path.Combine(install.FullName, "router-balancing.exe.WebView2",
                "EBWebView", "BrowserMetrics", "BrowserMetrics-legacy.pma");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyArtifact)!);
            File.WriteAllText(legacyArtifact, "legacy-cache");
            File.WriteAllText(Path.Combine(install.FullName, "bundle.json"),
                "{\"releaseId\":\"candidate\",\"files\":[]}");

            Assert.False(PreviousReleaseRecovery.HasUnlistedFiles(install.FullName));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public void HasUnlistedFiles_OperatorBackupConfig_DoesNotRequirePreviousDownload()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-persistent-data-");
        try
        {
            Directory.CreateDirectory(Path.Combine(install.FullName, "operator-backup"));
            File.WriteAllText(Path.Combine(install.FullName, "operator-backup", "config.json"), "keep");
            File.WriteAllText(Path.Combine(install.FullName, "bundle.json"),
                "{\"releaseId\":\"candidate\",\"files\":[]}");

            Assert.False(PreviousReleaseRecovery.HasUnlistedFiles(install.FullName));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreLegacyAsync_RestoresVerifiedFlatPackageAndPreservesUserData()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-flat-");
        var state = Directory.CreateTempSubdirectory("rb-previous-flat-state-");
        await using var server = new PreviousReleaseServer(flatLegacy: true);
        try
        {
            File.WriteAllText(Path.Combine(install.FullName, "bundle.json"), "failed-bundle");
            File.WriteAllText(Path.Combine(install.FullName, "component-manifest.json"), "failed-manifest");
            var newOnly = Path.Combine(install.FullName, "App", "new-only.dll");
            var generation = Path.Combine(install.FullName, "Generations", "staging", "candidate.dll");
            var nestedManifest = Path.Combine(install.FullName, "Generations", "staging", "component-manifest.json");
            Directory.CreateDirectory(Path.GetDirectoryName(newOnly)!);
            Directory.CreateDirectory(Path.GetDirectoryName(generation)!);
            File.WriteAllText(newOnly, "new-only");
            File.WriteAllText(generation, "candidate");
            File.WriteAllText(nestedManifest, "failed-nested-manifest");
            var operatorBackup = Path.Combine(install.FullName, "operator-backup", "config.json");
            Directory.CreateDirectory(Path.GetDirectoryName(operatorBackup)!);
            File.WriteAllText(operatorBackup, "operator-owned");
            var settings = Path.Combine(state.FullName, "settings.json");
            var dataset = Path.Combine(state.FullName, "dataset.jsonl");
            File.WriteAllText(settings, "settings-before");
            File.WriteAllText(dataset, "dataset-before");
            var readiness = false;
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => { readiness = true; return Task.FromResult(true); });

            var outcome = await recovery.RestoreLegacyAsync("v1.12.4", install.FullName);

            Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
            Assert.True(readiness);
            Assert.Equal("previous-legacy", File.ReadAllText(Path.Combine(install.FullName, "router-balancing.exe")));
            Assert.Equal("previous-core", File.ReadAllText(Path.Combine(install.FullName, "RouterBalancing.Core.dll")));
            Assert.False(File.Exists(Path.Combine(install.FullName, "bundle.json")));
            Assert.False(File.Exists(Path.Combine(install.FullName, "component-manifest.json")));
            Assert.False(File.Exists(newOnly));
            Assert.False(File.Exists(generation));
            Assert.False(File.Exists(nestedManifest));
            Assert.Equal("operator-owned", File.ReadAllText(operatorBackup));
            Assert.Equal("settings-before", File.ReadAllText(settings));
            Assert.Equal("dataset-before", File.ReadAllText(dataset));
            Assert.Equal("/v1.12.4/router-balancing-v1.12.4-win.zip", server.ZipPath);
            Assert.Equal("/v1.12.4/router-balancing-v1.12.4-win.zip.sig", server.SignaturePath);
        }
        finally
        {
            install.Delete(recursive: true);
            state.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreLegacyAsync_InvalidSignature_PreservesFailedManifestAndSkipsReadiness()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-flat-signature-");
        await using var server = new PreviousReleaseServer(invalidSignature: true, flatLegacy: true);
        try
        {
            var manifest = Path.Combine(install.FullName, "component-manifest.json");
            File.WriteAllText(manifest, "failed-manifest");
            var readiness = false;
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => { readiness = true; return Task.FromResult(true); });

            var outcome = await recovery.RestoreLegacyAsync("v1.12.4", install.FullName);

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.False(readiness);
            Assert.Equal("failed-manifest", File.ReadAllText(manifest));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreLegacyAsync_MissingPrevious_PreservesFailedManifestAndSkipsReadiness()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-flat-missing-");
        await using var server = new PreviousReleaseServer(returnsNotFound: true, flatLegacy: true);
        try
        {
            var manifest = Path.Combine(install.FullName, "component-manifest.json");
            File.WriteAllText(manifest, "failed-manifest");
            var readiness = false;
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => { readiness = true; return Task.FromResult(true); });

            var outcome = await recovery.RestoreLegacyAsync("v1.12.4", install.FullName);

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.False(readiness);
            Assert.Equal("failed-manifest", File.ReadAllText(manifest));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreLegacyAsync_Offline_PreservesFailedManifestAndSkipsReadiness()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-flat-offline-");
        try
        {
            var manifest = Path.Combine(install.FullName, "component-manifest.json");
            File.WriteAllText(manifest, "failed-manifest");
            var readiness = false;
            using var key = new TestSigningKey();
            var recovery = new PreviousReleaseRecovery(
                new HttpClient { BaseAddress = new Uri("http://127.0.0.1:1/") },
                key.PublicKeyBase64, () => { readiness = true; return Task.FromResult(true); });

            var outcome = await recovery.RestoreLegacyAsync("v1.12.4", install.FullName);

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.False(readiness);
            Assert.Equal("failed-manifest", File.ReadAllText(manifest));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreLegacyAsync_ReadinessFailure_PreservesFailedPayloadEvidence()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-flat-readiness-failure-");
        await using var server = new PreviousReleaseServer(flatLegacy: true);
        try
        {
            var newOnly = Path.Combine(install.FullName, "App", "new-only.dll");
            var generation = Path.Combine(install.FullName, "Generations", "candidate.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(newOnly)!);
            Directory.CreateDirectory(Path.GetDirectoryName(generation)!);
            File.WriteAllText(newOnly, "new-only");
            File.WriteAllText(generation, "candidate");
            var manifest = Path.Combine(install.FullName, "component-manifest.json");
            File.WriteAllText(manifest, "failed-manifest");
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(false));

            var outcome = await recovery.RestoreLegacyAsync("v1.12.4", install.FullName);

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.Equal("new-only", File.ReadAllText(newOnly));
            Assert.Equal("candidate", File.ReadAllText(generation));
            Assert.Equal("failed-manifest", File.ReadAllText(manifest));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreLegacyAsync_CleanupReparseFailure_PreservesFailedManifestAndPayload()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-cleanup-reparse-");
        var outside = Directory.CreateTempSubdirectory("rb-previous-cleanup-outside-");
        await using var server = new PreviousReleaseServer(flatLegacy: true);
        var junction = Path.Combine(install.FullName, "Generations");
        try
        {
            var newOnly = Path.Combine(install.FullName, "App", "new-only.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(newOnly)!);
            File.WriteAllText(newOnly, "new-only");
            var manifest = Path.Combine(install.FullName, "component-manifest.json");
            File.WriteAllText(manifest, "failed-manifest");
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () =>
                {
                    var start = new ProcessStartInfo { FileName = "cmd.exe", UseShellExecute = false };
                    start.ArgumentList.Add("/c");
                    start.ArgumentList.Add("mklink");
                    start.ArgumentList.Add("/J");
                    start.ArgumentList.Add(junction);
                    start.ArgumentList.Add(outside.FullName);
                    using var link = Process.Start(start)!;
                    link.WaitForExit();
                    if (link.ExitCode != 0) throw new InvalidOperationException("Cannot create cleanup junction.");
                    return Task.FromResult(true);
                });

            var outcome = await recovery.RestoreLegacyAsync("v1.12.4", install.FullName);

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.Equal("failed-manifest", File.ReadAllText(manifest));
            Assert.Equal("new-only", File.ReadAllText(newOnly));
        }
        finally
        {
            if (Directory.Exists(junction)) new DirectoryInfo(junction).Delete();
            install.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreLegacyAsync_LockedFailedPayload_PreservesFailedManifest()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-locked-payload-");
        await using var server = new PreviousReleaseServer(flatLegacy: true);
        FileStream? locked = null;
        try
        {
            var newOnly = Path.Combine(install.FullName, "App", "new-only.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(newOnly)!);
            File.WriteAllText(newOnly, "new-only");
            var manifest = Path.Combine(install.FullName, "component-manifest.json");
            File.WriteAllText(manifest, "failed-manifest");
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () =>
                {
                    locked = File.Open(newOnly, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    return Task.FromResult(true);
                });

            var outcome = await recovery.RestoreLegacyAsync("v1.12.4", install.FullName);

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.Equal("failed-manifest", File.ReadAllText(manifest));
            Assert.True(File.Exists(newOnly));
        }
        finally
        {
            if (locked is not null) await locked.DisposeAsync();
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_ManifestJunction_DoesNotDeleteOrCopyBeforeRejection()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-manifest-junction-");
        var outside = Directory.CreateTempSubdirectory("rb-previous-manifest-outside-");
        await using var server = new PreviousReleaseServer(includeManifest: true);
        var manifestJunction = Path.Combine(install.FullName, "component-manifest.json");
        try
        {
            var start = new ProcessStartInfo { FileName = "cmd.exe", UseShellExecute = false };
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add("mklink");
            start.ArgumentList.Add("/J");
            start.ArgumentList.Add(manifestJunction);
            start.ArgumentList.Add(outside.FullName);
            using var link = Process.Start(start) ?? throw new InvalidOperationException("Cannot create junction.");
            await link.WaitForExitAsync();
            Assert.Equal(0, link.ExitCode);
            var stale = Path.Combine(install.FullName, "App", "new-only.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
            File.WriteAllText(stale, "current");
            var failedManifest = new ComponentUpdateManifest
            {
                ReleaseId = "failed",
                ProtocolMajor = 1,
                Components =
                {
                    new ComponentPayload(ComponentKind.App, true, "failed",
                        [new ComponentFile("App/new-only.dll", new string('a', 64))]),
                },
            };
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName, failedManifest);

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.Equal("current", File.ReadAllText(stale));
            Assert.False(File.Exists(Path.Combine(install.FullName, "App", "router-balancing.exe")));
        }
        finally
        {
            if (Directory.Exists(manifestJunction)) new DirectoryInfo(manifestJunction).Delete();
            install.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreLegacyAsync_JunctionDestination_DoesNotWriteOutsideOrDeleteManifest()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-flat-junction-");
        var outside = Directory.CreateTempSubdirectory("rb-previous-flat-outside-");
        await using var server = new PreviousReleaseServer(flatLegacy: true);
        var junction = Path.Combine(install.FullName, "content");
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add("mklink");
            start.ArgumentList.Add("/J");
            start.ArgumentList.Add(junction);
            start.ArgumentList.Add(outside.FullName);
            using var link = Process.Start(start) ?? throw new InvalidOperationException("Cannot create junction.");
            await link.WaitForExitAsync();
            Assert.True(link.ExitCode == 0, await link.StandardError.ReadToEndAsync());
            var manifest = Path.Combine(install.FullName, "component-manifest.json");
            File.WriteAllText(manifest, "failed-manifest");
            var readiness = false;
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => { readiness = true; return Task.FromResult(true); });

            var outcome = await recovery.RestoreLegacyAsync("v1.12.4", install.FullName);

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.False(readiness);
            Assert.False(File.Exists(Path.Combine(outside.FullName, "inside.txt")));
            Assert.Equal("failed-manifest", File.ReadAllText(manifest));
        }
        finally
        {
            if (Directory.Exists(junction)) new DirectoryInfo(junction).Delete();
            install.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

    [Fact(Explicit = true)]
    public async Task RestoreLegacyAsync_RealPreviousStart_HasOwnedHealthAndPreservesUserData()
    {
        var root = Directory.CreateTempSubdirectory("rb-previous-flat-health-");
        var install = Path.Combine(root.FullName, "install");
        var state = Path.Combine(root.FullName, "state");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(state);
        var app = Path.Combine(root.FullName, "app");
        int? legacyPid = null;
        var oldBaseUri = Environment.GetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_BASE_URI");
        var oldPreviousKey = Environment.GetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_PUBLIC_KEY");
        var oldCandidateKey = Environment.GetEnvironmentVariable("ROUTER_BALANCING_RELEASE_PUBLIC_KEY");
        var oldData = Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY");
        var oldRuntime = Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY");
        try
        {
            await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
                "router balancing test/Fixtures/LegacyHealthApp/LegacyHealthApp.csproj", app, "Debug");
            var zip = Path.Combine(root.FullName, "previous.zip");
            ZipFile.CreateFromDirectory(app, zip);
            await using var server = new PreviousReleaseServer(package: await File.ReadAllBytesAsync(zip));
            File.WriteAllText(Path.Combine(install, "component-manifest.json"), "failed");
            var settings = Path.Combine(state, "settings.json");
            var dataset = Path.Combine(state, "dataset.jsonl");
            File.WriteAllText(settings, "settings-before");
            File.WriteAllText(dataset, "dataset-before");
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_BASE_URI", server.BaseAddress.ToString());
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_PUBLIC_KEY", server.PublicKeyBase64);
            using var unrelatedCandidateKey = new TestSigningKey();
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RELEASE_PUBLIC_KEY",
                unrelatedCandidateKey.PublicKeyBase64);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", state);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY", state);
            var watcher = new LegacyRestoreWatcher(install, state,
                new SystemMigrationProcessRunner(), new MigrationOutcomeStore(state));

            var exit = await watcher.RunAsync(99999999, null, "1.13.5-legacy",
                downloadPreviousPackage: true, cancellationToken: CancellationToken.None);

            Assert.Equal(0, exit);
            using var outcome = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(state, "legacy-bootstrap-result.json")));
            Assert.Equal("RolledBack", outcome.RootElement.GetProperty("state").GetString());
            legacyPid = outcome.RootElement.GetProperty("legacyProcessId").GetInt32();
            Assert.False(File.Exists(Path.Combine(install, "component-manifest.json")));
            Assert.Equal("settings-before", File.ReadAllText(settings));
            Assert.Equal("dataset-before", File.ReadAllText(dataset));
            var port = File.ReadAllText(Path.Combine(state, "legacy-health.port"));
            using var health = await new HttpClient().GetAsync($"http://127.0.0.1:{port}/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_BASE_URI", oldBaseUri);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_PUBLIC_KEY", oldPreviousKey);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RELEASE_PUBLIC_KEY", oldCandidateKey);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", oldData);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY", oldRuntime);
            if (legacyPid is not null)
            {
                try
                {
                    using var process = System.Diagnostics.Process.GetProcessById(legacyPid.Value);
                    if (!process.HasExited) process.Kill();
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (ArgumentException) { }
            }
            root.Delete(recursive: true);
        }
    }

    private sealed class PreviousReleaseServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly bool _returnsNotFound;
        private readonly bool _invalidSignature;
        private readonly bool _includeDirectoryEntries;
        private readonly bool _includeManifest;
        private readonly bool _flatLegacy;
        private readonly string _manifestReleaseId;
        private readonly TestSigningKey _key = new();
        private readonly byte[] _package;

        public PreviousReleaseServer(bool returnsNotFound = false, bool invalidSignature = false,
            bool includeDirectoryEntries = false, bool includeManifest = false,
            string manifestReleaseId = "1.12.4", bool flatLegacy = false, byte[]? package = null)
        {
            _returnsNotFound = returnsNotFound;
            _invalidSignature = invalidSignature;
            _includeDirectoryEntries = includeDirectoryEntries;
            _includeManifest = includeManifest;
            _flatLegacy = flatLegacy;
            _manifestReleaseId = manifestReleaseId;
            BaseAddress = new Uri($"http://127.0.0.1:{FreePort()}/");
            PublicKeyBase64 = _key.PublicKeyBase64;
            _package = package ?? CreatePackage(_includeDirectoryEntries, _includeManifest, _manifestReleaseId, _flatLegacy);
            _listener.Prefixes.Add(BaseAddress.ToString());
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        public Uri BaseAddress { get; }
        public string PublicKeyBase64 { get; }
        public string ZipPath { get; private set; } = string.Empty;
        public string SignaturePath { get; private set; } = string.Empty;

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (HttpListenerException) { break; }
                var path = context.Request.Url?.AbsolutePath ?? string.Empty;
                if (path.EndsWith(".sig", StringComparison.Ordinal)) SignaturePath = path;
                else ZipPath = path;
                if (_returnsNotFound)
                {
                    context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                    context.Response.Close();
                    continue;
                }
                var payload = path.EndsWith(".sig", StringComparison.Ordinal)
                    ? Encoding.UTF8.GetBytes(_invalidSignature ? "invalid" : _key.SignToBase64(_package))
                    : _package;
                await context.Response.OutputStream.WriteAsync(payload);
                context.Response.Close();
            }
        }

        private static byte[] CreatePackage(bool includeDirectoryEntries, bool includeManifest, string releaseId,
            bool flatLegacy)
        {
            using var content = new MemoryStream();
            using (var archive = new ZipArchive(content, ZipArchiveMode.Create, true))
            {
                if (flatLegacy)
                {
                    using (var writer = new StreamWriter(archive.CreateEntry("AboutAssets.txt").Open()))
                        writer.Write("previous-about-assets");
                    using (var writer = new StreamWriter(archive.CreateEntry("router-balancing.exe").Open()))
                        writer.Write("previous-legacy");
                    using (var writer = new StreamWriter(archive.CreateEntry("router-balancing.deps.json").Open()))
                        writer.Write("previous-deps");
                    using (var writer = new StreamWriter(archive.CreateEntry("RouterBalancing.Core.dll").Open()))
                        writer.Write("previous-core");
                    using (var writer = new StreamWriter(archive.CreateEntry("content/inside.txt").Open()))
                        writer.Write("previous-content");
                }
                if (includeDirectoryEntries)
                {
                    archive.CreateEntry("App/");
                    archive.CreateEntry("App/nested/");
                }
                if (!flatLegacy)
                {
                    var entry = archive.CreateEntry("App/router-balancing.exe");
                    using (var writer = new StreamWriter(entry.Open())) writer.Write("previous-app");
                }
                if (includeManifest)
                {
                    using (var writer = new StreamWriter(archive.CreateEntry("bundle.json").Open()))
                        writer.Write($"{{\"releaseId\":\"{releaseId}\"}}");
                    using (var writer = new StreamWriter(archive.CreateEntry("component-manifest.json").Open()))
                        writer.Write($"{{\"releaseId\":\"{releaseId}\"}}");
                }
            }
            return content.ToArray();
        }

        public ValueTask DisposeAsync()
        {
            _listener.Stop();
            _listener.Close();
            _key.Dispose();
            return ValueTask.CompletedTask;
        }

        private static int FreePort()
        {
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }
}
