using Edict.Admx.Model;

namespace Edict.Policy;

/// <summary>One setting a GPO configures, recognised from its registry values.</summary>
/// <param name="Confidence">
/// How certain the match is. Reported rather than hidden: showing a guess as fact
/// is how an operator ends up believing a GPO does something it does not.
/// </param>
public sealed record ResolvedSetting(
    PolicyDefinition Policy,
    PolicyState State,
    PolicyHive Hive,
    IReadOnlyList<RegistryPolEntry> Entries,
    IReadOnlyList<ResolvedElementValue> ElementValues,
    ResolutionConfidence Confidence);

public enum ResolutionConfidence
{
    /// <summary>The values match exactly what this policy writes for that state.</summary>
    Exact,

    /// <summary>Recognised, but the value is not one the definition declares.</summary>
    Unexpected,

    /// <summary>More than one policy claims these values.</summary>
    Ambiguous,
}

public sealed record ResolvedElementValue(string Label, string Value);

/// <param name="Unrecognised">
/// Values no loaded policy definition claims. Usually a setting from an ADMX file
/// this machine does not have, or one written by hand. Shown rather than dropped:
/// they are part of what the GPO does.
/// </param>
public sealed record ResolvedPolicies(
    IReadOnlyList<ResolvedSetting> Settings,
    IReadOnlyList<RegistryPolEntry> Unrecognised);

/// <summary>
/// Works out which policies a GPO's registry values represent.
/// </summary>
/// <remarks>
/// The inverse of <see cref="PolicyValueEmitter"/>, and what makes "see what this
/// GPO actually does" possible: GPMC shows a tree of settings, but reading a
/// GPO's raw values tells you nothing without the definitions to interpret them.
///
/// Where a value cannot be attributed with certainty, that is said plainly rather
/// than smoothed over.
/// </remarks>
public static class PolicyResolver
{
    public static ResolvedPolicies Resolve(
        IReadOnlyCollection<PolicyDefinition> catalog,
        IReadOnlyList<RegistryPolEntry> entries,
        PolicyHive hive)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(entries);

        if (entries.Count == 0)
        {
            return new ResolvedPolicies([], []);
        }

        // Only policies configurable on this side can account for these values.
        var candidates = catalog
            .Where(p => p.Class == PolicyClass.Both
                || (hive == PolicyHive.Machine ? p.Class == PolicyClass.Machine : p.Class == PolicyClass.User))
            .Select(p => (Policy: p, Ownership: PolicyOwnershipReader.For(p)))
            .ToList();

        var claims = new Dictionary<RegistryPolEntry, List<PolicyDefinition>>();

        foreach (var entry in entries)
        {
            var owners = candidates
                .Where(c => c.Ownership.Owns(entry))
                .Select(c => c.Policy)
                .ToList();

            claims[entry] = owners;
        }

        var settings = new List<ResolvedSetting>();
        var accountedFor = new HashSet<RegistryPolEntry>();

        // Work through policies that own at least one value present here, preferring
        // the ones that explain the most: a policy accounting for four values is a
        // better explanation than one accounting for a single shared value.
        var byPolicy = claims
            .SelectMany(c => c.Value.Select(p => (Policy: p, Entry: c.Key)))
            .GroupBy(x => x.Policy.Id)
            .Select(g => (Policy: g.First().Policy, Entries: g.Select(x => x.Entry).ToList()))
            .OrderByDescending(g => g.Entries.Count)
            .ThenBy(g => g.Policy.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var (policy, owned) in byPolicy)
        {
            // Skip a policy whose values another has already fully explained.
            var unclaimed = owned.Where(e => !accountedFor.Contains(e)).ToList();

            if (unclaimed.Count == 0)
            {
                continue;
            }

            var state = DetermineState(policy, unclaimed, out var confidence);

            if (confidence != ResolutionConfidence.Exact
                && unclaimed.Any(e => claims[e].Count > 1))
            {
                confidence = ResolutionConfidence.Ambiguous;
            }

            settings.Add(new ResolvedSetting(
                policy,
                state,
                hive,
                unclaimed,
                DescribeElements(policy, unclaimed),
                confidence));

            foreach (var entry in unclaimed)
            {
                accountedFor.Add(entry);
            }
        }

        settings.Sort(static (a, b) =>
            string.Compare(a.Policy.DisplayName, b.Policy.DisplayName, StringComparison.OrdinalIgnoreCase));

        var unrecognised = entries.Where(e => !accountedFor.Contains(e)).ToList();

        return new ResolvedPolicies(settings, unrecognised);
    }

    /// <summary>
    /// Enabled or Disabled, decided by comparing the policy's own value against what
    /// its definition says each state writes.
    /// </summary>
    private static PolicyState DetermineState(
        PolicyDefinition policy,
        IReadOnlyList<RegistryPolEntry> entries,
        out ResolutionConfidence confidence)
    {
        confidence = ResolutionConfidence.Exact;

        if (policy.ValueName is not { Length: > 0 } valueName)
        {
            // Elements only, as "Turn off AutoPlay" is: values being present at all
            // means the policy is enabled.
            return PolicyState.Enabled;
        }

        var own = entries.FirstOrDefault(e =>
            string.Equals(e.ValueName, valueName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.Key, policy.RegistryKey, StringComparison.OrdinalIgnoreCase));

        if (own is null)
        {
            // Only its elements are present, which still means enabled.
            return PolicyState.Enabled;
        }

        if (Matches(own, policy.EnabledValue ?? RegistryValue.Number(1)))
        {
            return PolicyState.Enabled;
        }

        if (Matches(own, policy.DisabledValue ?? RegistryValue.Number(0)))
        {
            return PolicyState.Disabled;
        }

        // Present, but holding a value the definition does not describe. Something
        // wrote it that was not this policy, or the definition has changed.
        confidence = ResolutionConfidence.Unexpected;
        return PolicyState.Enabled;
    }

    private static bool Matches(RegistryPolEntry entry, RegistryValue value)
    {
        if (value.IsDelete)
        {
            return entry.Data.Length <= 2;
        }

        return value.Kind == RegistryValueKind.Number
            ? entry.AsDword() == (uint)value.NumberValue
            : string.Equals(entry.AsString(), value.StringValue, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Renders each element's configured value for display.</summary>
    private static List<ResolvedElementValue> DescribeElements(
        PolicyDefinition policy,
        IReadOnlyList<RegistryPolEntry> entries)
    {
        var described = new List<ResolvedElementValue>();

        foreach (var element in policy.Elements)
        {
            var key = element.RegistryKey ?? policy.RegistryKey;
            var label = element.Label ?? element.Id;

            if (element.Kind == PolicyElementKind.List)
            {
                var prefix = element.ValuePrefix ?? string.Empty;

                var items = entries
                    .Where(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase)
                        && e.ValueName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(e => e.DescribeValue())
                    .ToList();

                if (items.Count > 0)
                {
                    described.Add(new ResolvedElementValue(label, string.Join(", ", items)));
                }

                continue;
            }

            var valueName = element.ValueName ?? element.Id;

            var entry = entries.FirstOrDefault(e =>
                string.Equals(e.ValueName, valueName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));

            if (entry is null)
            {
                continue;
            }

            described.Add(new ResolvedElementValue(label, DescribeElement(element, entry)));
        }

        return described;
    }

    private static string DescribeElement(PolicyElement element, RegistryPolEntry entry)
    {
        switch (element.Kind)
        {
            case PolicyElementKind.Boolean:
                var ticked = Matches(entry, element.TrueValue ?? RegistryValue.Number(1));
                return ticked ? "Yes" : "No";

            case PolicyElementKind.Enum:
                // Show the operator's own words, not the number behind them.
                var option = element.Options.FirstOrDefault(o => Matches(entry, o.Value));
                return option?.DisplayName ?? $"{entry.DescribeValue()} (not a listed choice)";

            default:
                return entry.DescribeValue();
        }
    }
}
