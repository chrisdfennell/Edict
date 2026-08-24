using Edict.Admx.Model;

namespace Edict.Policy;

/// <summary>
/// The registry values a policy is responsible for, across every state it can be in.
/// </summary>
/// <remarks>
/// <para>
/// Needed because an import replaces a GPO's settings wholesale (DECISIONS.md D2),
/// so applying a change set means composing the GPO's <i>complete</i> desired
/// contents: everything it already has, minus the values owned by the policies
/// being changed, plus whatever those policies now emit.
/// </para>
/// <para>
/// Getting this wrong is destructive in one direction and useless in the other.
/// Owning too much deletes settings belonging to other policies; owning too little
/// leaves stale values behind, so setting a policy to Not Configured would appear
/// to work and change nothing on the client.
/// </para>
/// </remarks>
public sealed record PolicyOwnership(
    IReadOnlyList<(string Key, string ValueName)> Exact,
    IReadOnlyList<(string Key, string Prefix)> Prefixed)
{
    public static readonly PolicyOwnership None = new([], []);

    /// <summary>True when this entry is one the policy is responsible for.</summary>
    public bool Owns(RegistryPolEntry entry)
    {
        foreach (var (key, valueName) in Exact)
        {
            if (Same(entry.Key, key) && Same(entry.ValueName, valueName))
            {
                return true;
            }
        }

        foreach (var (key, prefix) in Prefixed)
        {
            // A list element writes prefix1, prefix2, ... with no fixed upper bound,
            // so ownership there has to be by prefix rather than by enumeration.
            if (Same(entry.Key, key)
                && entry.ValueName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

public static class PolicyOwnershipReader
{
    /// <summary>
    /// Every value the policy could write, in any state. Deliberately the union
    /// across states: a policy switching from Enabled to Disabled must clear the
    /// values only the enabled state wrote.
    /// </summary>
    public static PolicyOwnership For(PolicyDefinition policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        var exact = new List<(string, string)>();
        var prefixed = new List<(string, string)>();

        if (policy.ValueName is { Length: > 0 } valueName)
        {
            exact.Add((policy.RegistryKey, valueName));
        }

        foreach (var write in (policy.EnabledList ?? []).Concat(policy.DisabledList ?? []))
        {
            exact.Add((write.RegistryKey ?? policy.RegistryKey, write.ValueName));
        }

        foreach (var element in policy.Elements ?? [])
        {
            var key = element.RegistryKey ?? policy.RegistryKey;

            if (element.Kind == PolicyElementKind.List)
            {
                if (element.ExplicitValue)
                {
                    // The operator supplies the value names, so nothing can be
                    // predicted. Claim the key by empty prefix: every value under it
                    // belongs to this list.
                    prefixed.Add((key, string.Empty));
                }
                else
                {
                    prefixed.Add((key, element.ValuePrefix ?? string.Empty));
                }

                continue;
            }

            if (element.ValueName is { Length: > 0 } elementValue)
            {
                exact.Add((key, elementValue));
            }
            else
            {
                exact.Add((key, element.Id));
            }

            // Null-tolerant throughout: these can arrive null from a cached
            // catalogue written by an older version, and a crash here would take
            // down reading a GPO rather than degrading gracefully.
            foreach (var write in (element.TrueList ?? []).Concat(element.FalseList ?? []))
            {
                exact.Add((write.RegistryKey ?? key, write.ValueName));
            }

            foreach (var write in (element.Options ?? []).SelectMany(o => o.ValueList ?? []))
            {
                exact.Add((write.RegistryKey ?? key, write.ValueName));
            }
        }

        return new PolicyOwnership(
            exact.Distinct().ToList(),
            prefixed.Distinct().ToList());
    }

    /// <summary>Ownership of several policies taken together.</summary>
    public static PolicyOwnership For(IEnumerable<PolicyDefinition> policies)
    {
        var exact = new List<(string, string)>();
        var prefixed = new List<(string, string)>();

        foreach (var ownership in policies.Select(For))
        {
            exact.AddRange(ownership.Exact);
            prefixed.AddRange(ownership.Prefixed);
        }

        return new PolicyOwnership(exact.Distinct().ToList(), prefixed.Distinct().ToList());
    }
}
