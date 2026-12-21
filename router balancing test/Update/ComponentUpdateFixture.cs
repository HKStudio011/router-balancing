using System.Diagnostics;
using System.Text.Json;

namespace router_balancing_test.Update;

/// <summary>Fixture dùng chung cho component update: isolated state/processes và evidence artifacts.</summary>
internal sealed class ComponentUpdateFixture : IDisposable
{
    private readonly LegacyReleasedFixture _inner;
    private readonly string _evidenceRoot;

    public ComponentUpdateFixture(string? root = null, string? evidenceRoot = null)
    {
        _inner = new LegacyReleasedFixture(root, separatePersistentData: true);
        _evidenceRoot = evidenceRoot is not null
            ? Path.GetFullPath(evidenceRoot)
            : Environment.GetEnvironmentVariable("ROUTER_BALANCING_ACCEPTANCE_EVIDENCE")
                ?? Path.Combine(Root, "evidence");
    }

    internal LegacyReleasedFixture Released => _inner;
    public string Root => _inner.Root;
    public string InstallRoot => _inner.InstallRoot;
    public string StateDirectory => _inner.StateDirectory;
    public string AppDataDirectory => _inner.AppDataDirectory;
    public string LocalAppDataDirectory => _inner.LocalAppDataDirectory;
    public string PersistentDataDirectory => _inner.PersistentDataDirectory;

    public ProcessStartInfo CreateProcess(string fileName, bool captureOutput = false) =>
        _inner.CreateProcess(fileName, captureOutput);

    public void Track(Process process) => _inner.Track(process);

    public static Task<string> EnsureReleasedV1124Async() => LegacyReleasedFixture.EnsureReleasedV1124Async();

    /// <summary>Ghi outcome JSON không chứa secret vào scenario evidence directory.</summary>
    public string WriteSummary(string scenario, IReadOnlyDictionary<string, object?> summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var directory = GetEvidenceDirectory(scenario);
        var path = Path.Combine(directory, "summary.json");
        File.WriteAllText(path, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }

    /// <summary>Copy log/JSON/text diagnostics ở runtime/persistent roots, không copy DB/dataset/binary payloads.</summary>
    public string CopyStateEvidence(string scenario)
    {
        var directory = GetEvidenceDirectory(scenario);
        CopyAllowlisted(StateDirectory, prefix: string.Empty);
        CopyAllowlisted(PersistentDataDirectory, prefix: "persistent-");
        return directory;

        void CopyAllowlisted(string source, string prefix)
        {
            if (!Directory.Exists(source)) return;
            foreach (var path in Directory.EnumerateFiles(source, "*", SearchOption.TopDirectoryOnly)
                         .Where(path => Path.GetExtension(path) is ".log" or ".json" or ".txt"))
            {
                File.Copy(path, Path.Combine(directory, prefix + Path.GetFileName(path)), overwrite: true);
            }
        }
    }

    private string GetEvidenceDirectory(string scenario)
    {
        if (string.IsNullOrWhiteSpace(scenario) || scenario is "." or ".."
            || scenario.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')))
        {
            throw new InvalidDataException("Evidence scenario name is invalid.");
        }
        var directory = Path.Combine(_evidenceRoot, scenario);
        Directory.CreateDirectory(directory);
        return directory;
    }

    public void Dispose() => _inner.Dispose();
}
