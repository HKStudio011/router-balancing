using System.Diagnostics;

namespace router_balancing_test.Contracts;

/// <summary>
/// Protects release payloads from Windows AI / OnnxRuntime files pulled in by newer MAUI workload graphs.
/// </summary>
public sealed class AppPublishHygieneTests
{
    [Fact]
    public async Task AppPublish_WithMaui110_DoesNotIncludeWindowsAiRuntime()
    {
        var repoRoot = FindRepoRoot();
        var project = Path.Combine(repoRoot, "router-balancing", "router-balancing.csproj");
        var output = Directory.CreateTempSubdirectory("rb-app-publish-hygiene-");
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = repoRoot,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("publish");
            start.ArgumentList.Add(project);
            start.ArgumentList.Add("-f");
            start.ArgumentList.Add("net10.0-windows10.0.19041.0");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("Release");
            start.ArgumentList.Add("-r");
            start.ArgumentList.Add("win-x64");
            start.ArgumentList.Add("--self-contained");
            start.ArgumentList.Add("-p:UseMonoRuntime=false");
            start.ArgumentList.Add("-p:MauiVersion=10.0.110");
            start.ArgumentList.Add("-o");
            start.ArgumentList.Add(output.FullName);

            using var process = Process.Start(start)
                ?? throw new InvalidOperationException("Cannot start dotnet publish.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            Assert.Equal(0, process.ExitCode);
            var forbidden = Directory.EnumerateFiles(output.FullName, "*", SearchOption.AllDirectories)
                .Where(path =>
                {
                    var name = Path.GetFileName(path);
                    return name.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("Microsoft.Windows.AI.MachineLearning", StringComparison.OrdinalIgnoreCase);
                })
                .ToList();
            Assert.Empty(forbidden);
        }
        finally
        {
            output.Delete(recursive: true);
        }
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