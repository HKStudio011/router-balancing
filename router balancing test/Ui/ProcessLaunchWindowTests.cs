namespace router_balancing_test.Ui;

/// <summary>
/// US1 của 004: khởi động từ root entry point không được cấp cửa sổ console. Bootstrap gốc
/// là WinExe, nhưng chuỗi process nền nó mở (Updater → Owner → Keeper, đều là exe console)
/// tự tạo cửa sổ console riêng khi ProcessStartInfo không đặt CreateNoWindow — cửa sổ đó
/// tồn tại suốt phiên (process nền sống cùng app) nên không thể "tự close". Contract: mọi
/// ProcessStartInfo trong các file launch runtime nền phải đặt CreateNoWindow = true
/// (với GUI app flag bị bỏ qua — cửa sổ app không bị ảnh hưởng).
/// </summary>
public sealed class ProcessLaunchWindowTests
{
    public static TheoryData<string> BackgroundLaunchFiles() => new()
    {
        "src/RouterBalancing.LegacyMigrationBootstrap/LegacyMigrationOrchestrator.cs",
        "src/RouterBalancing.LegacyMigrationBootstrap/LegacyRestoreWatcher.cs",
        "src/RouterBalancing.LegacyMigrationBootstrap/LegacyMigrationCleanup.cs",
        "router-balancing/Services/OwnerControlClientFactory.cs",
        "router-balancing/Services/GenerationalUpdateLauncher.cs",
        "RouterBalancing.Updater/Program.cs",
        "RouterBalancing.Updater/OwnerUpdateExecutor.cs",
        "RouterBalancing.Updater/SupervisedUpdateRunner.cs",
        "src/RouterBalancing.SocketOwner/Generations/GenerationProcessSupervisor.cs",
    };

    [Theory]
    [MemberData(nameof(BackgroundLaunchFiles))]
    public void BackgroundLaunchSites_NeverCreateAConsoleWindow(string relativePath)
    {
        var source = File.ReadAllText(Path.Combine(FindRepoRoot(), relativePath));

        var launches = CountOccurrences(source, "new ProcessStartInfo");
        var noWindow = CountOccurrences(source, "CreateNoWindow = true");

        Assert.True(launches > 0, $"{relativePath} phải chứa launch runtime nền để contract có ý nghĩa.");
        Assert.True(launches == noWindow,
            $"{relativePath}: {launches} ProcessStartInfo nhưng chỉ {noWindow} CreateNoWindow = true — " +
            "mọi launch nền phải đặt CreateNoWindow = true để không cấp cửa sổ console.");
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
               && !File.Exists(Path.Combine(directory.FullName, "router-balancing.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("Cannot locate router-balancing.slnx.");
    }
}
