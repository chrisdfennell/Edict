namespace Edict.Policy;

public enum PolicyChangeKind
{
    Added,
    Removed,
    Changed,
}

/// <summary>One difference between two sets of Administrative Template settings.</summary>
public sealed record PolicyChange(
    PolicyChangeKind Kind,
    PolicyHive Hive,
    string Key,
    string ValueName,
    RegistryPolEntry? Before,
    RegistryPolEntry? After)
{
    /// <summary>A one-line rendering for a preview or a commit message.</summary>
    public string Describe() => Kind switch
    {
        PolicyChangeKind.Added => $"+ {Key}\\{ValueName} = {After!.DescribeValue()}",
        PolicyChangeKind.Removed => $"- {Key}\\{ValueName} (was {Before!.DescribeValue()})",
        _ => $"~ {Key}\\{ValueName}: {Before!.DescribeValue()} -> {After!.DescribeValue()}",
    };
}

/// <summary>
/// Compares two sets of registry.pol entries.
///
/// This is what the mandatory preview renders, and what verification compares
/// after an import. Both matter enough that it is a pure function over parsed
/// entries, testable without a domain.
/// </summary>
public static class RegistryPolDiff
{
    /// <summary>
    /// Registry keys and value names are case-insensitive, so entries differing
    /// only in case are the same setting. Treating them as distinct would show
    /// phantom changes in a preview.
    /// </summary>
    private static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;

    public static IReadOnlyList<PolicyChange> Compare(
        IEnumerable<RegistryPolEntry> before,
        IEnumerable<RegistryPolEntry> after,
        PolicyHive hive = PolicyHive.Machine)
    {
        var beforeMap = Index(before);
        var afterMap = Index(after);

        var changes = new List<PolicyChange>();

        foreach (var (identity, afterEntry) in afterMap)
        {
            if (!beforeMap.TryGetValue(identity, out var beforeEntry))
            {
                changes.Add(new PolicyChange(
                    PolicyChangeKind.Added, hive, afterEntry.Key, afterEntry.ValueName, null, afterEntry));
            }
            else if (!SameValue(beforeEntry, afterEntry))
            {
                changes.Add(new PolicyChange(
                    PolicyChangeKind.Changed, hive, afterEntry.Key, afterEntry.ValueName, beforeEntry, afterEntry));
            }
        }

        foreach (var (identity, beforeEntry) in beforeMap)
        {
            if (!afterMap.ContainsKey(identity))
            {
                changes.Add(new PolicyChange(
                    PolicyChangeKind.Removed, hive, beforeEntry.Key, beforeEntry.ValueName, beforeEntry, null));
            }
        }

        changes.Sort(static (a, b) =>
        {
            var byKey = string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase);
            return byKey != 0
                ? byKey
                : string.Compare(a.ValueName, b.ValueName, StringComparison.OrdinalIgnoreCase);
        });

        return changes;
    }

    /// <summary>
    /// True when two sets configure exactly the same thing. Used to verify that an
    /// import produced what was intended — the check that turns a silent
    /// half-applied write into a loud failure.
    /// </summary>
    public static bool AreEquivalent(
        IEnumerable<RegistryPolEntry> left,
        IEnumerable<RegistryPolEntry> right) =>
        Compare(left, right).Count == 0;

    private static Dictionary<(string Key, string ValueName), RegistryPolEntry> Index(
        IEnumerable<RegistryPolEntry> entries)
    {
        var map = new Dictionary<(string, string), RegistryPolEntry>(
            new IdentityComparer());

        foreach (var entry in entries)
        {
            // A later entry for the same value wins, matching how the values would
            // be applied in order.
            map[(entry.Key, entry.ValueName)] = entry;
        }

        return map;
    }

    private static bool SameValue(RegistryPolEntry left, RegistryPolEntry right) =>
        left.Type == right.Type && left.DataEquals(right);

    private sealed class IdentityComparer : IEqualityComparer<(string Key, string ValueName)>
    {
        public bool Equals((string Key, string ValueName) x, (string Key, string ValueName) y) =>
            NameComparer.Equals(x.Key, y.Key) && NameComparer.Equals(x.ValueName, y.ValueName);

        public int GetHashCode((string Key, string ValueName) obj) =>
            HashCode.Combine(
                NameComparer.GetHashCode(obj.Key),
                NameComparer.GetHashCode(obj.ValueName));
    }
}
