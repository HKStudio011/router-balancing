namespace RouterBalancing.Core.Settings;

/// <summary>Nguồn mutation nội bộ cần được relay tới các generation khác process.</summary>
public interface IConfigurationChangeNotifier
{
    /// <summary>Invalidate các area sau khi shared state đã commit.</summary>
    void Invalidate(IReadOnlyCollection<string> areas);
}
