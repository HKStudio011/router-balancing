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
        Assert.False(File.Exists(FlatUpdateSwap.GetJournalPath(AppDir)));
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
