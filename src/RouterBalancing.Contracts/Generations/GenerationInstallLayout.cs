namespace RouterBalancing.Contracts.Generations;

/// <summary>Canonical install-root resolution cho flat và versioned generation layouts.</summary>
public static class GenerationInstallLayout
{
    /// <summary>Trả install root chứa `Generations` và stable launcher.</summary>
    public static string ResolveInstallRoot(string path)
    {
        var full = Path.GetFullPath(path);
        if (string.Equals(Path.GetFileName(full), "router-balancing.exe", StringComparison.OrdinalIgnoreCase))
            full = Path.GetDirectoryName(full)!;
        var app = new DirectoryInfo(full);
        if (app.Name == "App" && app.Parent?.Parent is { Name: "Generations" } generations
            && generations.Parent is not null)
            return generations.Parent.FullName;
        return full;
    }
}
