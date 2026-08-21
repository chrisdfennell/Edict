using Edict.Admx.Model;

namespace Edict.Policy;

/// <summary>
/// A set of policy settings staged against one GPO, and the complete contents it
/// implies for each hive.
/// </summary>
/// <remarks>
/// An import replaces a GPO's settings rather than merging into them (D2), so what
/// gets written must describe the GPO's whole desired state. This composes it:
/// take what the GPO already has, drop the values owned by the policies being
/// changed, and add whatever those policies now emit.
///
/// Settings that belong to policies not in the change set pass through untouched,
/// which is what makes editing one setting in a busy GPO safe.
/// </remarks>
public sealed class PolicyChangeSet
{
    private readonly Dictionary<string, (PolicyDefinition Policy, PolicySelection Selection)> _staged =
        new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> StagedPolicyIds => _staged.Keys;

    public int Count => _staged.Count;

    public bool IsEmpty => _staged.Count == 0;

    public IEnumerable<(PolicyDefinition Policy, PolicySelection Selection)> Staged => _staged.Values;

    public void Stage(PolicyDefinition policy, PolicySelection selection)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(selection);

        _staged[policy.Id] = (policy, selection);
    }

    public bool Unstage(string policyId) => _staged.Remove(policyId);

    public void Clear() => _staged.Clear();

    public bool Contains(string policyId) => _staged.ContainsKey(policyId);

    public (PolicyDefinition Policy, PolicySelection Selection)? Get(string policyId) =>
        _staged.TryGetValue(policyId, out var staged) ? staged : null;

    /// <summary>
    /// Composes the complete contents each hive should have once this change set is
    /// applied to a GPO that currently holds <paramref name="current"/>.
    /// </summary>
    public ChangeSetPlan Plan(IReadOnlyDictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>> current)
    {
        ArgumentNullException.ThrowIfNull(current);

        var desired = new Dictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>>();
        var problems = new List<string>();

        foreach (var hive in (PolicyHive[])[PolicyHive.Machine, PolicyHive.User])
        {
            var forHive = _staged.Values.Where(s => s.Selection.Hive == hive).ToList();

            if (forHive.Count == 0)
            {
                // Nothing staged for this half, so it is left exactly as it is.
                // Omitting it entirely would be read as "make it empty".
                continue;
            }

            var existing = current.TryGetValue(hive, out var entries) ? entries : [];

            // Everything the staged policies are responsible for goes, whatever
            // state they are moving to. What they emit below puts back what should
            // be there now.
            var ownership = PolicyOwnershipReader.For(forHive.Select(s => s.Policy));
            var kept = existing.Where(e => !ownership.Owns(e)).ToList();

            var emitted = new List<RegistryPolEntry>();

            foreach (var (policy, selection) in forHive)
            {
                var result = PolicyValueEmitter.Emit(policy, selection);

                problems.AddRange(result.Problems.Select(p => $"{policy.DisplayName}: {p}"));
                emitted.AddRange(result.Entries);
            }

            // A value emitted twice with different contents means two staged
            // settings disagree, which must be resolved by the operator.
            foreach (var clash in emitted
                .GroupBy(e => (e.Key, e.ValueName), OrdinalIgnoreCasePair.Instance)
                .Where(g => g.Select(e => (e.Type, Data: Convert.ToHexString(e.Data))).Distinct().Count() > 1))
            {
                problems.Add(
                    $"Two staged settings disagree about {clash.Key.Key}\\{clash.Key.ValueName}: " +
                    string.Join(" and ", clash.Select(e => e.DescribeValue()).Distinct()));
            }

            desired[hive] = [.. kept, .. emitted];
        }

        return new ChangeSetPlan(desired, problems);
    }

    private sealed class OrdinalIgnoreCasePair : IEqualityComparer<(string Key, string ValueName)>
    {
        public static readonly OrdinalIgnoreCasePair Instance = new();

        public bool Equals((string Key, string ValueName) x, (string Key, string ValueName) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Key, y.Key)
            && StringComparer.OrdinalIgnoreCase.Equals(x.ValueName, y.ValueName);

        public int GetHashCode((string Key, string ValueName) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ValueName));
    }
}

/// <param name="Desired">
/// The complete contents each hive should have. A hive absent from this
/// dictionary has nothing staged against it and must be left alone.
/// </param>
public sealed record ChangeSetPlan(
    IReadOnlyDictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>> Desired,
    IReadOnlyList<string> Problems)
{
    public bool IsValid => Problems.Count == 0;
}
