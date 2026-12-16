using System.Text.Json.Nodes;

var root = Environment.GetEnvironmentVariable("CRASH_PAYLOAD_ROOT")
    ?? throw new InvalidOperationException("CRASH_PAYLOAD_ROOT is required.");
var releaseId = Environment.GetEnvironmentVariable("CRASH_RELEASE_ID")
    ?? throw new InvalidOperationException("CRASH_RELEASE_ID is required.");
var bundlePath = Path.Combine(root, "bundle.json");
var component = Environment.GetEnvironmentVariable("CRASH_COMPONENT");
if (component is not null)
{
    var candidate = Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))?.FullName
        ?? throw new InvalidOperationException("Included updater has no candidate root.");
    if (Environment.GetEnvironmentVariable("CRASH_MANIFEST_ONLY") != "true")
    {
        var source = Path.Combine(candidate, component);
        var destination = Path.Combine(root, component);
        if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
        CopyDirectory(source, destination);
    }
    File.Copy(Path.Combine(candidate, "component-manifest.json"),
        Path.Combine(root, "component-manifest.json"), overwrite: true);
    File.Copy(Path.Combine(candidate, "bundle.json"), bundlePath, overwrite: true);
}
else
{
    var document = JsonNode.Parse(File.ReadAllText(bundlePath))!.AsObject();
    document["releaseId"] = releaseId;
    File.WriteAllText(bundlePath, document.ToJsonString());
}
return 1;

static void CopyDirectory(string source, string destination)
{
    Directory.CreateDirectory(destination);
    foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
    foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
    {
        var target = Path.Combine(destination, Path.GetRelativePath(source, file));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(file, target, overwrite: true);
    }
}
