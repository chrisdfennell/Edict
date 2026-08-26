using System.Globalization;
using Edict.Admx.Model;

namespace Edict.Policy;

/// <summary>The three states GPMC offers for a policy.</summary>
public enum PolicyState
{
    NotConfigured,
    Enabled,
    Disabled,
}

/// <summary>One policy set to a state, with values for its inputs.</summary>
/// <param name="ElementValues">
/// Keyed by element id. Values are the raw text a UI would produce; the emitter
/// converts and validates them, so a bad value becomes a reported problem rather
/// than a malformed registry entry.
/// </param>
public sealed record PolicySelection(
    string PolicyId,
    PolicyState State,
    PolicyHive Hive,
    IReadOnlyDictionary<string, string?> ElementValues)
{
    public static PolicySelection NotConfigured(string policyId, PolicyHive hive) =>
        new(policyId, PolicyState.NotConfigured, hive, new Dictionary<string, string?>());
}

/// <param name="Problems">
/// Anything that would make the emitted policy wrong. A selection with problems
/// must not be written: a policy configured incorrectly is worse than one not
/// configured at all, because it looks done.
/// </param>
public sealed record PolicyEmitResult(
    IReadOnlyList<RegistryPolEntry> Entries,
    IReadOnlyList<string> Problems)
{
    public bool IsValid => Problems.Count == 0;
}

/// <summary>
/// Turns a policy and a chosen state into the registry values that express it.
/// </summary>
/// <remarks>
/// <para>The rules ADMX defines, and which this implements:</para>
/// <list type="bullet">
///   <item><b>Not configured</b> writes nothing at all — the policy is simply absent.</item>
///   <item><b>Enabled</b> writes the policy's enabledValue (REG_DWORD 1 when
///     unstated), its enabledList, and each element's value.</item>
///   <item><b>Disabled</b> writes the disabledValue (REG_DWORD 0 when unstated)
///     and the disabledList. Elements are <i>not</i> written: they configure the
///     enabled state only.</item>
/// </list>
/// <para>
/// Constructs this cannot express are reported rather than approximated. Emitting
/// most of a policy silently is the failure this project exists to prevent.
/// </para>
/// </remarks>
public static class PolicyValueEmitter
{
    public static PolicyEmitResult Emit(PolicyDefinition policy, PolicySelection selection)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(selection);

        var entries = new List<RegistryPolEntry>();
        var problems = new List<string>();

        switch (selection.State)
        {
            case PolicyState.NotConfigured:
                return new PolicyEmitResult([], []);

            case PolicyState.Enabled:
                if (policy.ValueName is { Length: > 0 } enabledName)
                {
                    entries.Add(new RegistryPolEntry(
                        policy.RegistryKey,
                        enabledName,
                        TypeOf(policy.EnabledValue ?? RegistryValue.Number(1)),
                        DataOf(policy.EnabledValue ?? RegistryValue.Number(1))));
                }

                entries.AddRange(policy.EnabledList.Select(w => ToEntry(policy, w)));

                foreach (var element in policy.Elements)
                {
                    EmitElement(policy, element, selection, entries, problems);
                }

                break;

            case PolicyState.Disabled:
                if (policy.ValueName is { Length: > 0 } disabledName)
                {
                    entries.Add(new RegistryPolEntry(
                        policy.RegistryKey,
                        disabledName,
                        TypeOf(policy.DisabledValue ?? RegistryValue.Number(0)),
                        DataOf(policy.DisabledValue ?? RegistryValue.Number(0))));
                }

                entries.AddRange(policy.DisabledList.Select(w => ToEntry(policy, w)));
                break;

            default:
                problems.Add($"Unknown policy state '{selection.State}'.");
                break;
        }

        entries = CollapseOwnOverwrites(entries);

        if (entries.Count == 0 && problems.Count == 0)
        {
            // A policy that writes nothing when enabled would look configured in the
            // UI and do nothing on a client.
            problems.Add(
                $"'{policy.DisplayName}' produces no registry values in the " +
                $"{selection.State} state, so setting it would have no effect.");
        }

        return new PolicyEmitResult(entries, problems);
    }

    /// <summary>Emits every selection for one hive, in a stable order.</summary>
    /// <summary>
    /// Collapses values a single policy writes more than once, keeping the last.
    /// </summary>
    /// <remarks>
    /// Some policies declare a <c>valueName</c> of their own <em>and</em> an element
    /// that writes to the same name — "Join Microsoft MAPS" and "Configure detection
    /// for potentially unwanted applications" are both like this. Enabling such a
    /// policy writes the enabled value first and then the element's chosen value on
    /// top, so what the client ends up with is the element's.
    ///
    /// Without this, every option except the one that happens to equal the policy's
    /// enabled value looked like two settings disagreeing, and the change set
    /// refused to plan. That made those policies unusable at most of their settings.
    ///
    /// This is deliberately confined to one policy's own output. Two <em>different</em>
    /// policies writing the same value really is a conflict for the operator to
    /// resolve, and <see cref="EmitAll"/> still reports it.
    ///
    /// The last value wins but keeps the first one's position, so the policy's own
    /// value stays where it was in the file. Which order GPMC writes these in has not
    /// been captured from a real backup; only the resulting value has been reasoned
    /// about, and the value is what the client reads.
    /// </remarks>
    private static List<RegistryPolEntry> CollapseOwnOverwrites(List<RegistryPolEntry> entries)
    {
        if (entries.Count < 2)
        {
            return entries;
        }

        var lastByIdentity = new Dictionary<(string Key, string ValueName), RegistryPolEntry>(
            RegistryIdentityComparer.Instance);

        foreach (var entry in entries)
        {
            lastByIdentity[(entry.Key, entry.ValueName)] = entry;
        }

        if (lastByIdentity.Count == entries.Count)
        {
            return entries;
        }

        var seen = new HashSet<(string Key, string ValueName)>(RegistryIdentityComparer.Instance);
        var collapsed = new List<RegistryPolEntry>(lastByIdentity.Count);

        foreach (var entry in entries)
        {
            var identity = (entry.Key, entry.ValueName);

            if (seen.Add(identity))
            {
                collapsed.Add(lastByIdentity[identity]);
            }
        }

        return collapsed;
    }

    public static PolicyEmitResult EmitAll(
        IReadOnlyDictionary<string, PolicyDefinition> catalog,
        IEnumerable<PolicySelection> selections)
    {
        var entries = new List<RegistryPolEntry>();
        var problems = new List<string>();

        foreach (var selection in selections.Where(s => s.State != PolicyState.NotConfigured))
        {
            if (!catalog.TryGetValue(selection.PolicyId, out var policy))
            {
                problems.Add(
                    $"'{selection.PolicyId}' is not in the settings catalog. It may come from a " +
                    "policy definition that is no longer present; refresh the catalog.");
                continue;
            }

            var result = Emit(policy, selection);

            entries.AddRange(result.Entries);
            problems.AddRange(result.Problems);
        }

        // Two policies writing the same value is a genuine conflict, not something
        // to resolve silently by letting the last one win.
        foreach (var clash in entries
            .GroupBy(e => (e.Key, e.ValueName), RegistryIdentityComparer.Instance)
            .Where(g => g.Select(e => (e.Type, Data: Convert.ToHexString(e.Data))).Distinct().Count() > 1))
        {
            problems.Add(
                $"Two settings disagree about {clash.Key.Key}\\{clash.Key.ValueName}: " +
                string.Join(" and ", clash.Select(e => e.DescribeValue()).Distinct()));
        }

        return new PolicyEmitResult(entries, problems);
    }

    private static void EmitElement(
        PolicyDefinition policy,
        PolicyElement element,
        PolicySelection selection,
        List<RegistryPolEntry> entries,
        List<string> problems)
    {
        var label = element.Label ?? element.Id;
        var key = element.RegistryKey ?? policy.RegistryKey;

        selection.ElementValues.TryGetValue(element.Id, out var raw);

        if (string.IsNullOrEmpty(raw))
        {
            if (element.Required)
            {
                problems.Add($"'{label}' is required by '{policy.DisplayName}' but has no value.");
            }

            // Optional and unset: ADMX omits the value entirely.
            return;
        }

        switch (element.Kind)
        {
            case PolicyElementKind.Boolean:
                EmitBoolean(element, key, raw, label, entries, problems);
                break;

            case PolicyElementKind.Decimal:
            case PolicyElementKind.LongDecimal:
                EmitNumber(element, key, raw, label, entries, problems);
                break;

            case PolicyElementKind.Text:
                EmitText(element, key, raw, label, entries, problems);
                break;

            case PolicyElementKind.MultiText:
                entries.Add(RegistryPolEntry.MultiString(
                    key,
                    element.ValueName ?? element.Id,
                    raw.Split('\n').Select(v => v.TrimEnd('\r')).Where(v => v.Length > 0)));
                break;

            case PolicyElementKind.Enum:
                EmitEnum(policy, element, key, raw, label, entries, problems);
                break;

            case PolicyElementKind.List:
                EmitList(element, key, raw, label, entries, problems);
                break;

            default:
                problems.Add($"'{label}' is of a kind Edict cannot write ({element.Kind}).");
                break;
        }
    }

    private static void EmitBoolean(
        PolicyElement element,
        string key,
        string raw,
        string label,
        List<RegistryPolEntry> entries,
        List<string> problems)
    {
        if (!bool.TryParse(raw, out var ticked))
        {
            problems.Add($"'{label}' expects true or false but was '{raw}'.");
            return;
        }

        // ADMX defaults an unstated trueValue to 1 and falseValue to 0.
        var value = ticked
            ? element.TrueValue ?? RegistryValue.Number(1)
            : element.FalseValue ?? RegistryValue.Number(0);

        entries.Add(new RegistryPolEntry(
            key, element.ValueName ?? element.Id, TypeOf(value), DataOf(value)));

        foreach (var write in ticked ? element.TrueList : element.FalseList)
        {
            entries.Add(new RegistryPolEntry(
                write.RegistryKey ?? key, write.ValueName, TypeOf(write.Value), DataOf(write.Value)));
        }
    }

    private static void EmitNumber(
        PolicyElement element,
        string key,
        string raw,
        string label,
        List<RegistryPolEntry> entries,
        List<string> problems)
    {
        if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            problems.Add($"'{label}' expects a whole number but was '{raw}'.");
            return;
        }

        if (element.MinValue is { } min && number < min)
        {
            problems.Add($"'{label}' must be at least {min}, but was {number}.");
            return;
        }

        if (element.MaxValue is { } max && number > max)
        {
            problems.Add($"'{label}' must be at most {max}, but was {number}.");
            return;
        }

        var valueName = element.ValueName ?? element.Id;

        if (element.StoreAsText)
        {
            // Rare but real: the value goes in as a string, not a DWORD.
            entries.Add(RegistryPolEntry.String(
                key, valueName, number.ToString(CultureInfo.InvariantCulture)));
            return;
        }

        entries.Add(element.Kind == PolicyElementKind.LongDecimal
            ? RegistryPolEntry.QWord(key, valueName, (ulong)number)
            : RegistryPolEntry.Dword(key, valueName, (uint)number));
    }

    private static void EmitText(
        PolicyElement element,
        string key,
        string raw,
        string label,
        List<RegistryPolEntry> entries,
        List<string> problems)
    {
        if (element.MaxLength is { } maxLength && raw.Length > maxLength)
        {
            problems.Add($"'{label}' must be at most {maxLength} characters, but was {raw.Length}.");
            return;
        }

        var valueName = element.ValueName ?? element.Id;

        entries.Add(element.Expandable
            ? RegistryPolEntry.ExpandString(key, valueName, raw)
            : RegistryPolEntry.String(key, valueName, raw));
    }

    private static void EmitEnum(
        PolicyDefinition policy,
        PolicyElement element,
        string key,
        string raw,
        string label,
        List<RegistryPolEntry> entries,
        List<string> problems)
    {
        // Selections carry the chosen option's index, since display names are
        // localized and values are not unique.
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)
            || index < 0
            || index >= element.Options.Count)
        {
            problems.Add(
                $"'{label}' has no option '{raw}'. '{policy.DisplayName}' offers " +
                $"{element.Options.Count}.");
            return;
        }

        var option = element.Options[index];

        entries.Add(new RegistryPolEntry(
            key, element.ValueName ?? element.Id, TypeOf(option.Value), DataOf(option.Value)));

        // Some choices write further values elsewhere. Omitting them configures
        // part of the setting and looks complete.
        foreach (var write in option.ValueList)
        {
            entries.Add(new RegistryPolEntry(
                write.RegistryKey ?? key, write.ValueName, TypeOf(write.Value), DataOf(write.Value)));
        }
    }

    private static void EmitList(
        PolicyElement element,
        string key,
        string raw,
        string label,
        List<RegistryPolEntry> entries,
        List<string> problems)
    {
        var lines = raw.Split('\n')
            .Select(v => v.TrimEnd('\r'))
            .Where(v => v.Length > 0)
            .ToList();

        if (element.ExplicitValue)
        {
            // Each line is "name=value": the operator supplies both halves.
            foreach (var line in lines)
            {
                var separator = line.IndexOf('=');

                if (separator <= 0)
                {
                    problems.Add(
                        $"'{label}' expects each line as name=value, but '{line}' has no name.");
                    continue;
                }

                entries.Add(RegistryPolEntry.String(
                    key, line[..separator].Trim(), line[(separator + 1)..].Trim()));
            }

            return;
        }

        // Otherwise the value names are generated: the prefix followed by a
        // one-based index, which is what GPMC writes.
        var prefix = element.ValuePrefix ?? string.Empty;

        for (var i = 0; i < lines.Count; i++)
        {
            entries.Add(RegistryPolEntry.String(
                key,
                $"{prefix}{(i + 1).ToString(CultureInfo.InvariantCulture)}",
                lines[i]));
        }
    }

    private static RegistryPolEntry ToEntry(PolicyDefinition policy, PolicyRegistryWrite write) =>
        new(write.RegistryKey ?? policy.RegistryKey,
            write.ValueName,
            TypeOf(write.Value),
            DataOf(write.Value));

    private static RegistryValueType TypeOf(RegistryValue value) => value switch
    {
        { IsDelete: true } => RegistryValueType.String,
        { Kind: RegistryValueKind.Number } => RegistryValueType.Dword,
        _ => RegistryValueType.String,
    };

    private static byte[] DataOf(RegistryValue value)
    {
        if (value.IsDelete)
        {
            // Matches what GPMC writes for a deletion: an empty string.
            return [0x00, 0x00];
        }

        return value.Kind == RegistryValueKind.Number
            ? BitConverter.GetBytes((uint)value.NumberValue)
            : System.Text.Encoding.Unicode.GetBytes((value.StringValue ?? string.Empty) + '\0');
    }

    private sealed class RegistryIdentityComparer : IEqualityComparer<(string Key, string ValueName)>
    {
        public static readonly RegistryIdentityComparer Instance = new();

        public bool Equals((string Key, string ValueName) x, (string Key, string ValueName) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Key, y.Key)
            && StringComparer.OrdinalIgnoreCase.Equals(x.ValueName, y.ValueName);

        public int GetHashCode((string Key, string ValueName) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ValueName));
    }
}
