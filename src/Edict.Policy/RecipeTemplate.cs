using System.Globalization;
using System.Text;

namespace Edict.Policy;

/// <summary>
/// Parameter substitution for recipes: <c>{{Name}}</c> in an element value is
/// replaced with what the operator supplied.
/// </summary>
/// <remarks>
/// An unresolved placeholder is always a problem, never a value. Writing the
/// literal text <c>{{LockTimeout}}</c> into a policy would produce a GPO that
/// looks configured and does nothing sensible, which is the failure mode this
/// project exists to prevent.
/// </remarks>
public static class RecipeTemplate
{
    private const string Open = "{{";
    private const string Close = "}}";

    /// <summary>
    /// The parameter names <paramref name="value"/> refers to.
    /// </summary>
    /// <param name="malformed">
    /// Set when an opening <c>{{</c> has no closing <c>}}</c>. Reported rather than
    /// treated as literal text, because it is always a typo.
    /// </param>
    public static IReadOnlyList<string> References(string? value, out bool malformed)
    {
        malformed = false;

        if (string.IsNullOrEmpty(value))
        {
            return [];
        }

        var names = new List<string>();
        var index = 0;

        while (index < value.Length)
        {
            var start = value.IndexOf(Open, index, StringComparison.Ordinal);

            if (start < 0)
            {
                break;
            }

            var end = value.IndexOf(Close, start + Open.Length, StringComparison.Ordinal);

            if (end < 0)
            {
                malformed = true;
                break;
            }

            var name = value[(start + Open.Length)..end].Trim();

            if (name.Length == 0)
            {
                malformed = true;
            }
            else
            {
                names.Add(name);
            }

            index = end + Close.Length;
        }

        return names;
    }

    /// <summary>
    /// Replaces every placeholder in <paramref name="value"/>. Any name missing
    /// from <paramref name="values"/> is added to <paramref name="problems"/> and
    /// the value is returned unchanged, so nothing half-substituted is ever used.
    /// </summary>
    public static string? Substitute(
        string? value,
        IReadOnlyDictionary<string, string?> values,
        string context,
        List<string> problems)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(problems);

        if (string.IsNullOrEmpty(value) || !value.Contains(Open, StringComparison.Ordinal))
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        var index = 0;
        var failed = false;

        while (index < value.Length)
        {
            var start = value.IndexOf(Open, index, StringComparison.Ordinal);

            if (start < 0)
            {
                builder.Append(value, index, value.Length - index);
                break;
            }

            builder.Append(value, index, start - index);

            var end = value.IndexOf(Close, start + Open.Length, StringComparison.Ordinal);

            if (end < 0)
            {
                problems.Add($"{context}: an opening '{{{{' has no closing '}}}}'.");
                failed = true;
                break;
            }

            var name = value[(start + Open.Length)..end].Trim();

            if (!TryGet(values, name, out var replacement))
            {
                problems.Add($"{context}: no value was given for parameter '{name}'.");
                failed = true;
            }
            else
            {
                builder.Append(replacement);
            }

            index = end + Close.Length;
        }

        return failed ? value : builder.ToString();
    }

    /// <summary>
    /// Checks a supplied value against a parameter's type and bounds. Returns null
    /// when it is acceptable, or the reason it is not.
    /// </summary>
    public static string? ValidateValue(RecipeParameter parameter, string? value)
    {
        ArgumentNullException.ThrowIfNull(parameter);

        if (string.IsNullOrWhiteSpace(value))
        {
            // Blank is only meaningful for text. Anything else would be substituted
            // as an empty string into a policy that expects a number or a choice.
            return parameter.Type == RecipeParameterType.Text
                ? null
                : "a value is required.";
        }

        switch (parameter.Type)
        {
            case RecipeParameterType.Number:
                if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                {
                    return $"'{value}' is not a whole number.";
                }

                if (parameter.Minimum is { } min && number < min)
                {
                    return $"{number} is below the minimum of {min}.";
                }

                if (parameter.Maximum is { } max && number > max)
                {
                    return $"{number} is above the maximum of {max}.";
                }

                return null;

            case RecipeParameterType.Choice:
                return parameter.Choices.Contains(value, StringComparer.OrdinalIgnoreCase)
                    ? null
                    : $"'{value}' is not one of {string.Join(", ", parameter.Choices)}.";

            case RecipeParameterType.Boolean:
                return bool.TryParse(value, out _)
                    ? null
                    : $"'{value}' is not true or false.";

            default:
                return null;
        }
    }

    private static bool TryGet(
        IReadOnlyDictionary<string, string?> values,
        string name,
        out string? value)
    {
        if (values.TryGetValue(name, out value))
        {
            return true;
        }

        // Recipe files are hand-edited, so a case mismatch between a declaration and
        // a reference is likely and harmless.
        foreach (var (key, candidate) in values)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = candidate;
                return true;
            }
        }

        value = null;
        return false;
    }
}
