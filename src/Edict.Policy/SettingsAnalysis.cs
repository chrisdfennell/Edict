namespace Edict.Policy;

/// <summary>What one GPO was found to contain.</summary>
/// <param name="Unrecognised">
/// Values no policy definition claims. They still take effect, so a disagreement
/// between one of these and a named setting is a real one.
/// </param>
public sealed record GpoSettingsSnapshot(
    Guid GpoId,
    string DisplayName,
    IReadOnlyList<ResolvedSetting> Settings,
    IReadOnlyList<RegistryPolEntry> Unrecognised);

/// <summary>One GPO that configures a particular setting.</summary>
public sealed record SettingUse(Guid GpoId, string GpoDisplayName, ResolvedSetting Setting);

/// <summary>What one GPO says a registry value should be.</summary>
public sealed record ConflictingValue(
    Guid GpoId,
    string GpoDisplayName,
    string Value,
    string? PolicyDisplayName);

/// <summary>A registry value that more than one GPO sets, to different things.</summary>
public sealed record ValueConflict(
    PolicyHive Hive,
    string Key,
    string ValueName,
    IReadOnlyList<ConflictingValue> Values)
{
    /// <summary>The policies involved, for a heading a person can read.</summary>
    public string Describe()
    {
        var named = Values
            .Select(v => v.PolicyDisplayName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return named.Count == 0 ? $"{Key}\\{ValueName}" : string.Join(" / ", named);
    }
}

/// <summary>A setting configured by more than one GPO.</summary>
public sealed record DuplicatedSetting(
    string PolicyId,
    string PolicyDisplayName,
    IReadOnlyList<SettingUse> Uses);

/// <summary>
/// Questions that can only be answered by looking at every GPO at once: which one
/// sets a thing, and what two of them disagree about.
/// </summary>
/// <remarks>
/// Pure computation over what has already been read, so it can be tested without a
/// domain. Gathering the snapshots is the expensive part and belongs elsewhere.
///
/// Nothing here says which GPO <em>wins</em>. That depends on link order, still
/// unverified (DECISIONS.md D8), and on where each GPO is linked. A precedence
/// claim that might be backwards would be worse than none.
/// </remarks>
public static class SettingsAnalysis
{
    public static IReadOnlyList<SettingUse> AllUses(IEnumerable<GpoSettingsSnapshot> snapshots)
    {
        ArgumentNullException.ThrowIfNull(snapshots);

        return [.. snapshots.SelectMany(Uses)];
    }

    public static IReadOnlyList<SettingUse> WhereConfigured(
        IEnumerable<GpoSettingsSnapshot> snapshots,
        string policyId)
    {
        ArgumentNullException.ThrowIfNull(snapshots);

        return
        [
            .. snapshots
                .SelectMany(Uses)
                .Where(u => string.Equals(u.Setting.Policy.Id, policyId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(u => u.GpoDisplayName, StringComparer.CurrentCultureIgnoreCase)
        ];
    }

    /// <summary>
    /// Settings configured in more than one GPO, whether or not they agree.
    /// </summary>
    /// <remarks>
    /// Not wrong in itself, but each is a place someone has to remember to change.
    /// </remarks>
    public static IReadOnlyList<DuplicatedSetting> Duplicated(IEnumerable<GpoSettingsSnapshot> snapshots)
    {
        ArgumentNullException.ThrowIfNull(snapshots);

        return
        [
            .. snapshots
                .SelectMany(Uses)
                .GroupBy(u => u.Setting.Policy.Id, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Select(u => u.GpoId).Distinct().Count() > 1)
                .Select(g => new DuplicatedSetting(
                    g.Key,
                    g.First().Setting.Policy.DisplayName,
                    [.. g.OrderBy(u => u.GpoDisplayName, StringComparer.CurrentCultureIgnoreCase)]))
                .OrderBy(d => d.PolicyDisplayName, StringComparer.CurrentCultureIgnoreCase)
        ];
    }

    /// <summary>
    /// Registry values that more than one GPO sets to different things.
    /// </summary>
    /// <remarks>
    /// Compared at the registry value rather than the policy, because two different
    /// policies can write the same value — which is the case worth catching and the
    /// one comparing policies would miss.
    /// </remarks>
    public static IReadOnlyList<ValueConflict> Conflicts(IEnumerable<GpoSettingsSnapshot> snapshots)
    {
        ArgumentNullException.ThrowIfNull(snapshots);

        var written =
            from snapshot in snapshots
            from write in Writes(snapshot)
            select write;

        var conflicts = new List<ValueConflict>();

        foreach (var group in written.GroupBy(
            w => (w.Hive, w.Entry.Key, w.Entry.ValueName), IdentityComparer.Instance))
        {
            if (group.Select(w => w.GpoId).Distinct().Count() < 2)
            {
                continue;
            }

            // Two GPOs agreeing is redundant, not dangerous.
            if (group.Select(w => w.Entry.DescribeValue()).Distinct(StringComparer.Ordinal).Count() < 2)
            {
                continue;
            }

            conflicts.Add(new ValueConflict(
                group.Key.Hive,
                group.Key.Key,
                group.Key.ValueName,
                [.. group
                    .Select(w => new ConflictingValue(
                        w.GpoId, w.DisplayName, w.Entry.DescribeValue(), w.PolicyDisplayName))
                    .OrderBy(v => v.GpoDisplayName, StringComparer.CurrentCultureIgnoreCase)]));
        }

        return
        [
            .. conflicts
                .OrderBy(c => c.Describe(), StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(c => c.ValueName, StringComparer.OrdinalIgnoreCase)
        ];
    }

    private static IEnumerable<SettingUse> Uses(GpoSettingsSnapshot snapshot) =>
        snapshot.Settings.Select(s => new SettingUse(snapshot.GpoId, snapshot.DisplayName, s));

    private static IEnumerable<(Guid GpoId, string DisplayName, PolicyHive Hive, RegistryPolEntry Entry, string? PolicyDisplayName)>
        Writes(GpoSettingsSnapshot snapshot)
    {
        foreach (var setting in snapshot.Settings)
        {
            foreach (var entry in setting.Entries)
            {
                yield return (snapshot.GpoId, snapshot.DisplayName, setting.Hive, entry, setting.Policy.DisplayName);
            }
        }

        foreach (var entry in snapshot.Unrecognised)
        {
            // The hive an unrecognised value came from is not recorded with it, so
            // it is compared as a machine value. A user-side value that clashed with
            // a machine one would be reported when it should not be; naming the
            // policy as unknown makes that visible rather than confident.
            yield return (snapshot.GpoId, snapshot.DisplayName, PolicyHive.Machine, entry, null);
        }
    }

    private sealed class IdentityComparer
        : IEqualityComparer<(PolicyHive Hive, string Key, string ValueName)>
    {
        public static readonly IdentityComparer Instance = new();

        public bool Equals(
            (PolicyHive Hive, string Key, string ValueName) x,
            (PolicyHive Hive, string Key, string ValueName) y) =>
            x.Hive == y.Hive
            && string.Equals(x.Key, y.Key, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.ValueName, y.ValueName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((PolicyHive Hive, string Key, string ValueName) obj) =>
            HashCode.Combine(
                obj.Hive,
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ValueName));
    }
}
