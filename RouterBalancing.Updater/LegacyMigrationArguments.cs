namespace RouterBalancing.Updater;

/// <summary>Parsed key/value arguments và boolean flags của legacy migration CLI.</summary>
internal sealed record LegacyMigrationArguments(IReadOnlyDictionary<string, string> Values, bool DeferLegacyRestore)
{
    internal static LegacyMigrationArguments Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var defer = false;
        for (var index = 1; index < args.Length; index++)
        {
            if (args[index] == "--defer-legacy-restore")
            {
                defer = true;
                continue;
            }
            if (index + 1 >= args.Length) throw new ArgumentException("Migration arguments are incomplete.");
            values.Add(args[index], args[index + 1]);
            index++;
        }
        return new LegacyMigrationArguments(values, defer);
    }
}
