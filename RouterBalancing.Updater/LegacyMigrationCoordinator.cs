using System.Text.Json;

namespace RouterBalancing.Updater;

/// <summary>Trạng thái bridge migration từ flat legacy layout.</summary>
internal enum LegacyMigrationState
{
    Legacy,
    StartingOwner,
    OwnerStarted,
    Completed,
    RolledBack,
}

/// <summary>Bridge N→N+1: cho phép disconnect cuối, giữ offline rollback và stable launcher.</summary>
internal sealed record OwnerLaunchRecord(string GenerationDirectory, string PackagePath,
    string SignaturePath, string PublicKeyBase64, int Port);

/// <summary>Bridge N→N+1: cho phép disconnect cuối, giữ offline rollback và stable launcher.</summary>
internal sealed class LegacyMigrationCoordinator
{
    private readonly OwnerLaunchRecord? _ownerLaunch;
    private readonly string _stateDirectory;
    private readonly string _legacyDirectory;
    private readonly string _legacyExecutable;
    private readonly string _stableLauncher;
    private readonly string _journalPath;

    internal LegacyMigrationCoordinator(string legacyDirectory, string legacyExecutable,
        OwnerLaunchRecord? ownerLaunch = null, string? runtimeStateDirectory = null)
    {
        _ownerLaunch = ownerLaunch;
        _stateDirectory = runtimeStateDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "router-balancing");
        _legacyDirectory = Path.GetFullPath(legacyDirectory);
        _legacyExecutable = Path.GetFullPath(legacyExecutable);
        var installRoot = new DirectoryInfo(_legacyDirectory);
        _stableLauncher = Path.Combine(installRoot.FullName, "router-balancing.exe");
        _journalPath = Path.Combine(installRoot.FullName, "legacy-migration.json");
    }

    internal LegacyMigrationState State { get; private set; } = LegacyMigrationState.Legacy;

    internal async Task MigrateAsync(Func<Task> startOwnerAndFirstKeeper,
        Func<string, Task> repointStableLauncher, Func<string, Task> restoreLegacyLauncher)
    {
        ArgumentNullException.ThrowIfNull(startOwnerAndFirstKeeper);
        ArgumentNullException.ThrowIfNull(repointStableLauncher);
        ArgumentNullException.ThrowIfNull(restoreLegacyLauncher);
        var legacyPrefix = _legacyDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!File.Exists(_legacyExecutable) || !Path.GetFullPath(_legacyExecutable).StartsWith(
            legacyPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Actual legacy executable is required for bridge migration.");
        try
        {
            State = LegacyMigrationState.StartingOwner;
            WriteJournal();
            await startOwnerAndFirstKeeper();
            State = LegacyMigrationState.OwnerStarted;
            WriteJournal();
            await repointStableLauncher(_stableLauncher);
            if (_ownerLaunch is not null) WriteOwnerLaunchRecord();
            State = LegacyMigrationState.Completed;
            try
            {
                WriteJournal();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Launch record là commit boundary. Journal chỉ là diagnostics; lỗi sau commit
                // không được đi vào restore path vì sẽ rollback generation đang thật sự active.
            }
        }
        catch
        {
            await restoreLegacyLauncher(_legacyExecutable);
            State = LegacyMigrationState.RolledBack;
            WriteJournal();
            throw;
        }
    }

    private void WriteOwnerLaunchRecord()
    {
        var installRoot = Path.GetDirectoryName(_journalPath)!;
        Directory.CreateDirectory(_stateDirectory);
        var record = new
        {
            ownerExecutablePath = Path.Combine(_ownerLaunch!.GenerationDirectory,
                "Owner", "RouterBalancing.SocketOwner.exe"),
            generationDirectory = _ownerLaunch!.GenerationDirectory,
            packagePath = _ownerLaunch.PackagePath,
            signaturePath = _ownerLaunch.SignaturePath,
            publicKeyBase64 = _ownerLaunch.PublicKeyBase64,
            port = _ownerLaunch.Port,
            roleDirectory = Path.Combine(_stateDirectory, "runtime"),
        };
        File.WriteAllText(Path.Combine(_stateDirectory, "owner-launch.json"), JsonSerializer.Serialize(record));
        File.WriteAllText(Path.Combine(_stateDirectory, "current-generation.json"), JsonSerializer.Serialize(new
        {
            releaseId = Path.GetFileName(_ownerLaunch.GenerationDirectory),
            generationDirectory = _ownerLaunch.GenerationDirectory,
        }));
        File.WriteAllText(Path.Combine(installRoot, "router-balancing-launcher.cmd"),
            "@echo off\r\npwsh -NoProfile -File \"%~dp0start-current-generation.ps1\"\r\n");
        File.WriteAllText(Path.Combine(installRoot, "start-current-generation.ps1"),
            "$stateDirectory = if ($env:ROUTER_BALANCING_DATA_DIRECTORY) { $env:ROUTER_BALANCING_DATA_DIRECTORY } else { Join-Path $env:APPDATA 'router-balancing' }\n" +
            "$runtimeDirectory = if ($env:ROUTER_BALANCING_RUNTIME_DIRECTORY) { $env:ROUTER_BALANCING_RUNTIME_DIRECTORY } else { $stateDirectory }\n" +
            "$record = Get-Content -LiteralPath (Join-Path $runtimeDirectory 'owner-launch.json') -Raw | ConvertFrom-Json\n" +
            "$appDirectory = Join-Path $record.generationDirectory 'App'\n" +
            "Start-Process -FilePath (Join-Path $appDirectory 'router-balancing.exe') -WorkingDirectory $appDirectory\n");
    }

    private void WriteJournal() =>
        File.WriteAllText(_journalPath, JsonSerializer.Serialize(new { State = State.ToString() }));
}
