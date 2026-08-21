using System.Text;

namespace Edict.Data;

/// <summary>
/// Turns operator input into an FTS5 query, and policy metadata into the extra
/// keywords that make identifiers findable.
///
/// Kept separate from the store so both can be tested without a database. Search
/// is the feature this slice exists for, so its behaviour is worth pinning down.
/// </summary>
public static class SearchText
{
    /// <summary>More terms than this and the query is doing something other than searching.</summary>
    private const int MaxTerms = 16;

    /// <summary>
    /// Builds an FTS5 MATCH expression from free text. Every term is quoted, so
    /// operator input can never be interpreted as FTS syntax — a query containing
    /// AND, NOT, a quote or an asterisk searches for those characters rather than
    /// erroring or doing something surprising.
    ///
    /// The final term gets a prefix wildcard so results narrow as the user types.
    /// Returns null when there is nothing searchable.
    /// </summary>
    public static string? BuildMatchExpression(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var terms = Tokenize(input).Take(MaxTerms).ToList();

        if (terms.Count == 0)
        {
            return null;
        }

        var builder = new StringBuilder();

        for (var i = 0; i < terms.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(' ');
            }

            builder.Append('"').Append(terms[i]).Append('"');

            // Prefix-match only the last term: "netwo" should match "network", but
            // an earlier complete word should not silently widen the search.
            if (i == terms.Count - 1)
            {
                builder.Append('*');
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Extra text indexed alongside the display name so that identifier-style names
    /// are findable by their parts. "NoEncryptOnMove" is a single token to the FTS
    /// tokenizer, so searching "encrypt" would otherwise miss it entirely.
    /// </summary>
    /// <param name="extraIdentifiers">
    /// Value names and keys contributed by the policy's elements. These matter more
    /// than they look: many settings write nothing under their own value name and do
    /// all their work through elements, so working backwards from a registry value
    /// seen on a real machine finds nothing without them.
    /// </param>
    public static string BuildKeywords(
        string name,
        string? valueName,
        string registryKey,
        IEnumerable<string?>? extraIdentifiers = null)
    {
        var parts = new List<string>();

        AddSplit(parts, name);
        AddSplit(parts, valueName);
        AddKeyLeaf(parts, registryKey);

        foreach (var identifier in extraIdentifiers ?? [])
        {
            if (identifier is null)
            {
                continue;
            }

            if (identifier.Contains('\\', StringComparison.Ordinal))
            {
                AddKeyLeaf(parts, identifier);
            }
            else
            {
                AddSplit(parts, identifier);
            }
        }

        return string.Join(' ', parts.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The last segment of a registry key is usually the meaningful one.</summary>
    private static void AddKeyLeaf(List<string> parts, string registryKey)
    {
        var segments = registryKey.Split('\\', StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length > 0)
        {
            AddSplit(parts, segments[^1]);
        }
    }

    private static void AddSplit(List<string> parts, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        parts.Add(value);
        parts.AddRange(SplitIdentifier(value));
    }

    /// <summary>
    /// Splits an identifier into words: "NoEncryptOnMove" becomes no, encrypt, on,
    /// move; "TS_AUTOSUBSCRIPTION_NAME" becomes ts, autosubscription, name;
    /// "HTTPSOnly" becomes https, only.
    /// </summary>
    public static IEnumerable<string> SplitIdentifier(string value)
    {
        var current = new StringBuilder();

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];

            if (!char.IsLetterOrDigit(c))
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }

                continue;
            }

            // Start a new word at a lower-to-upper transition (noEncrypt), and at the
            // last capital of a run followed by a lowercase (HTTPSOnly -> HTTPS, Only).
            var startsWord = current.Length > 0
                && char.IsUpper(c)
                && (!char.IsUpper(value[i - 1])
                    || (i + 1 < value.Length && char.IsLower(value[i + 1])));

            if (startsWord)
            {
                yield return current.ToString();
                current.Clear();
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    /// <summary>
    /// Splits free text into search terms. Anything that is not a letter or digit is a
    /// separator, which also strips the characters FTS5 treats as syntax.
    /// </summary>
    private static IEnumerable<string> Tokenize(string input)
    {
        var current = new StringBuilder();

        foreach (var c in input)
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(c);
            }
            else if (current.Length > 0)
            {
                yield return current.ToString();
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }
}
