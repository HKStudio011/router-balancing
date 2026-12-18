using System.Text.Json.Serialization;
using RouterBalancing.Contracts.Generations;

namespace RouterBalancing.Contracts.Updates;

/// <summary>Component có payload/process lifetime riêng trong một update.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ComponentKind>))]
public enum ComponentKind
{
    App = 0,
    Owner = 1,
    Keeper = 2,
}

/// <summary>Manifest mô tả release và component nào được phép thay đổi.</summary>
public sealed class ComponentUpdateManifest
{
    public required string ReleaseId { get; init; }
    public int ProtocolMajor { get; init; }
    public int ProtocolMinorMinimum { get; init; }
    public int ProtocolMinorMaximum { get; init; }
    public IList<ComponentPayload> Components { get; } = [];
}

/// <summary>Payload của một component; chỉ Changed=true mới được updater xử lý.</summary>
public sealed record ComponentPayload(ComponentKind Kind, bool Changed, string Version,
    IList<ComponentFile> Files);

/// <summary>File và SHA-256 của payload component.</summary>
public sealed record ComponentFile(string Path, string Sha256);

/// <summary>Action được planner cho phép thực hiện.</summary>
public enum ComponentUpdateActionKind
{
    ApplyApp,
    KeeperHandoff,
    OwnerReconnect,
}

/// <summary>Một action trên đúng component, theo thứ tự backend → App.</summary>
public sealed record ComponentUpdateAction(ComponentUpdateActionKind Kind, ComponentKind Component);

/// <summary>Danh sách actions đã validate và sắp xếp.</summary>
public sealed record ComponentUpdatePlan(IReadOnlyList<ComponentUpdateAction> Actions);

/// <summary>Outcome chỉ được ghi sau readiness evidence tương ứng.</summary>
public enum ComponentUpdateOutcome
{
    InProgress,
    Committed,
    RolledBack,
    RecoveryRequired,
}

/// <summary>Validate manifest và tạo plan tối thiểu theo component changed flags.</summary>
public static class ComponentUpdatePlanner
{
    public static ComponentUpdatePlan Build(ComponentUpdateManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        GenerationBundleManifestLoader.ValidateReleaseId(manifest.ReleaseId);
        if (manifest.ProtocolMajor != 1 || manifest.ProtocolMinorMinimum < 0
            || manifest.ProtocolMinorMaximum < manifest.ProtocolMinorMinimum)
            throw new InvalidDataException("Component protocol is incompatible.");

        var validationRoot = Path.GetFullPath(Path.GetTempPath())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var kinds = new HashSet<ComponentKind>();
        foreach (var component in manifest.Components)
        {
            if (!kinds.Add(component.Kind))
                throw new InvalidDataException($"Duplicate component: {component.Kind}.");
            if (component.Changed && string.IsNullOrWhiteSpace(component.Version))
                throw new InvalidDataException($"Component version is missing: {component.Kind}.");
            if (component.Changed && component.Files.Count == 0)
                throw new InvalidDataException($"Changed component has no files: {component.Kind}.");
            foreach (var file in component.Files)
            {
                _ = GenerationBundleManifestLoader.SafePayloadPath(validationRoot, file.Path);
                if (file.Sha256.Length != 64 || file.Sha256.All(Uri.IsHexDigit) == false)
                    throw new InvalidDataException($"Component file hash is invalid: {file.Path}.");
            }
        }

        var actions = new List<ComponentUpdateAction>();
        AddAction(ComponentKind.Keeper, ComponentUpdateActionKind.KeeperHandoff);
        AddAction(ComponentKind.Owner, ComponentUpdateActionKind.OwnerReconnect);
        AddAction(ComponentKind.App, ComponentUpdateActionKind.ApplyApp);
        return new ComponentUpdatePlan(actions);

        void AddAction(ComponentKind kind, ComponentUpdateActionKind action)
        {
            if (manifest.Components.Any(component => component.Kind == kind && component.Changed))
                actions.Add(new ComponentUpdateAction(action, kind));
        }
    }
}
