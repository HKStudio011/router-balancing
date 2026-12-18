using System.Text.Json;
using RouterBalancing.Updater;

namespace router_balancing_test.Update;

public sealed class FlatUpdateSwapTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-flat-swap-").FullName;
    private string AppDir => Path.Combine(_root, "app");
    private string StagingDir => Path.Combine(_root, "staging");

    [Fact]
    public void Apply_ThenRollback_RestoresOriginalDirectoryTree()
    {
        WriteFile(AppDir, "router-balancing.exe", "old");
        WriteFile(AppDir, "obsolete.dll", "obsolete");
        WriteFile(StagingDir, "router-balancing.exe", "new");
        WriteFile(StagingDir, Path.Combine("wwwroot", "index.html"), "new-ui");

        var swap = FlatUpdateSwap.Apply(StagingDir, AppDir);
        Assert.Equal("new", File.ReadAllText(Path.Combine(AppDir, "router-balancing.exe")));
        Assert.False(File.Exists(Path.Combine(AppDir, "obsolete.dll")));

        swap.Rollback();

        Assert.Equal("old", File.ReadAllText(Path.Combine(AppDir, "router-balancing.exe")));
        Assert.Equal("obsolete", File.ReadAllText(Path.Combine(AppDir, "obsolete.dll")));
        Assert.False(File.Exists(Path.Combine(AppDir, "wwwroot", "index.html")));
        Assert.True(Directory.Exists(swap.BackupDirectory));
        Assert.Contains("RollingBack", File.ReadAllText(FlatUpdateSwap.GetJournalPath(AppDir)));

        swap.CompleteRollback();

        Assert.False(Directory.Exists(swap.BackupDirectory));
        Assert.False(File.Exists(FlatUpdateSwap.GetJournalPath(AppDir)));
        Assert.Empty(Directory.GetDirectories(_root, ".app.failed-*"));
    }

    [Fact]
    public void CompleteRollback_WhenFailedCleanupIsLocked_PreservesBackupAndJournalUntilRetry()
    {
        WriteFile(AppDir, "router-balancing.exe", "old");
        WriteFile(StagingDir, "router-balancing.exe", "new");
        var swap = FlatUpdateSwap.Apply(StagingDir, AppDir);
        swap.Rollback();
        var failed = Assert.Single(Directory.GetDirectories(_root, ".app.failed-*"));
        var lockedPath = Path.Combine(failed, "locked.dll");
        File.WriteAllText(lockedPath, "locked");
        using (var locked = File.Open(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => swap.CompleteRollback());
            Assert.True(Directory.Exists(swap.BackupDirectory));
            Assert.True(File.Exists(FlatUpdateSwap.GetJournalPath(AppDir)));
        }

        swap.CompleteRollback();

        Assert.False(Directory.Exists(swap.BackupDirectory));
        Assert.False(File.Exists(FlatUpdateSwap.GetJournalPath(AppDir)));
        Assert.Empty(Directory.GetDirectories(_root, ".app.failed-*"));
    }

    [Fact]
    public void Rollback_WhenOldAppReadinessFails_PreservesRecoveryRequiredBackupAndJournal()
    {
        WriteFile(AppDir, "router-balancing.exe", "old");
        WriteFile(StagingDir, "router-balancing.exe", "new");
        var swap = FlatUpdateSwap.Apply(StagingDir, AppDir);
        swap.Rollback();

        swap.MarkRecoveryRequired("Old App readiness failed.");

        Assert.True(Directory.Exists(swap.BackupDirectory));
        Assert.NotEmpty(Directory.GetDirectories(_root, ".app.failed-*"));
        var journal = FlatUpdateSwap.GetJournalPath(AppDir);
        Assert.Contains("RecoveryRequired", File.ReadAllText(journal));
        Assert.Contains("Old App readiness failed.", File.ReadAllText(journal));
        Assert.Throws<InvalidOperationException>(() => FlatUpdateSwap.RecoverIncomplete(AppDir));
        Assert.True(Directory.Exists(swap.BackupDirectory));
        Assert.True(File.Exists(journal));
    }

    [Fact]
    public void Apply_ThenCommit_KeepsCandidateAndDeletesBackupAndJournal()
    {
        WriteFile(AppDir, "router-balancing.exe", "old");
        WriteFile(StagingDir, "router-balancing.exe", "new");

        var swap = FlatUpdateSwap.Apply(StagingDir, AppDir);
        var backup = swap.BackupDirectory;
        swap.Commit();

        Assert.Equal("new", File.ReadAllText(Path.Combine(AppDir, "router-balancing.exe")));
        Assert.False(Directory.Exists(backup));
        Assert.False(File.Exists(FlatUpdateSwap.GetJournalPath(AppDir)));
    }

    [Fact]
    public void RecoverIncomplete_AfterCrashWithCandidatePresent_RestoresBackup()
    {
        WriteFile(AppDir, "router-balancing.exe", "old");
        WriteFile(StagingDir, "router-balancing.exe", "new");
        _ = FlatUpdateSwap.Apply(StagingDir, AppDir);
        Assert.Equal("new", File.ReadAllText(Path.Combine(AppDir, "router-balancing.exe")));

        FlatUpdateSwap.RecoverIncomplete(AppDir);

        Assert.Equal("old", File.ReadAllText(Path.Combine(AppDir, "router-balancing.exe")));
        Assert.False(File.Exists(FlatUpdateSwap.GetJournalPath(AppDir)));
        Assert.Empty(Directory.GetDirectories(_root, ".app.failed-*"));
    }

    [Fact]
    public void RecoverIncomplete_WhenFailedCleanupIsLocked_PreservesBackupForRetry()
    {
        WriteFile(AppDir, "router-balancing.exe", "old");
        WriteFile(StagingDir, "router-balancing.exe", "new");
        var swap = FlatUpdateSwap.Apply(StagingDir, AppDir);
        var failed = Directory.CreateDirectory(Path.Combine(_root, ".app.failed-" + new string('a', 32))).FullName;
        var lockedPath = Path.Combine(failed, "locked.dll");
        File.WriteAllText(lockedPath, "locked");
        using (var locked = File.Open(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => FlatUpdateSwap.RecoverIncomplete(AppDir));
            Assert.True(Directory.Exists(swap.BackupDirectory));
            Assert.True(File.Exists(FlatUpdateSwap.GetJournalPath(AppDir)));
        }

        FlatUpdateSwap.RecoverIncomplete(AppDir);

        Assert.False(Directory.Exists(swap.BackupDirectory));
        Assert.False(File.Exists(FlatUpdateSwap.GetJournalPath(AppDir)));
        Assert.Empty(Directory.GetDirectories(_root, ".app.failed-*"));
    }

    [Fact]
    public void Apply_WhenCandidateCopyFails_LeavesOriginalUntouched()
    {
        var oldExe = WriteFile(AppDir, "router-balancing.exe", "old");
        var newExe = WriteFile(StagingDir, "router-balancing.exe", "new");
        using var locked = File.Open(newExe, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.Throws<IOException>(() => FlatUpdateSwap.Apply(StagingDir, AppDir));

        Assert.Equal("old", File.ReadAllText(oldExe));
        Assert.False(File.Exists(FlatUpdateSwap.GetJournalPath(AppDir)));
    }

    [Fact]
    public void RecoverIncomplete_CommittedJournalWithOutsidePaths_PreservesOutsideDirectoriesAndJournal()
    {
        WriteFile(AppDir, "router-balancing.exe", "current");
        var outsideBackup = Path.Combine(_root, "outside-backup");
        var sentinel = WriteFile(outsideBackup, "sentinel.txt", "safe");
        var journal = FlatUpdateSwap.GetJournalPath(AppDir);
        File.WriteAllText(journal, JsonSerializer.Serialize(new
        {
            BackupDirectory = outsideBackup,
            CandidateDirectory = Path.Combine(_root, "outside-candidate"),
            State = "Committed",
        }));

        Assert.Throws<InvalidDataException>(() => FlatUpdateSwap.RecoverIncomplete(AppDir));

        Assert.Equal("safe", File.ReadAllText(sentinel));
        Assert.True(File.Exists(journal));
    }

    [Fact]
    public void RecoverIncomplete_UncommittedJournalWithOutsidePaths_DoesNotMoveAppOrOutsideBackup()
    {
        var appExecutable = WriteFile(AppDir, "router-balancing.exe", "current");
        var outsideBackup = Path.Combine(_root, "outside-backup");
        var sentinel = WriteFile(outsideBackup, "sentinel.txt", "safe");
        var journal = FlatUpdateSwap.GetJournalPath(AppDir);
        File.WriteAllText(journal, JsonSerializer.Serialize(new
        {
            BackupDirectory = outsideBackup,
            CandidateDirectory = Path.Combine(_root, "outside-candidate"),
            State = "Swapped",
        }));

        Assert.Throws<InvalidDataException>(() => FlatUpdateSwap.RecoverIncomplete(AppDir));

        Assert.Equal("current", File.ReadAllText(appExecutable));
        Assert.Equal("safe", File.ReadAllText(sentinel));
        Assert.True(File.Exists(journal));
    }

    private static string WriteFile(string directory, string relative, string content)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
