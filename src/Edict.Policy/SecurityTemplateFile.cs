using System.Text;

namespace Edict.Policy;

/// <summary>One <c>Name = Value</c> line inside a section.</summary>
/// <param name="Raw">
/// The line exactly as it was read, so a file Edict has not changed is written
/// back byte for byte. Null for an entry Edict created.
/// </param>
public sealed record SecurityEntry(string Name, string Value, string? Raw = null)
{
    /// <summary>How a new or edited entry is written.</summary>
    public string Render() => Raw ?? $"{Name} = {Value}";
}

/// <summary>A <c>[Section]</c> of a security template.</summary>
public sealed record SecuritySection(string Name, IReadOnlyList<SecurityEntry> Entries)
{
    public string? Value(string name) =>
        Entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;
}

/// <summary>
/// The parsed contents of a <c>GptTmpl.inf</c>.
/// </summary>
public sealed record SecurityTemplate(IReadOnlyList<SecuritySection> Sections)
{
    public const string SystemAccess = "System Access";
    public const string KerberosPolicy = "Kerberos Policy";
    public const string RegistryValues = "Registry Values";
    public const string EventAudit = "Event Audit";
    public const string PrivilegeRights = "Privilege Rights";

    public static readonly SecurityTemplate Empty = new([]);

    public bool IsEmpty => Sections.Count == 0
        || Sections.All(s => s.Entries.Count == 0
            || string.Equals(s.Name, "Unicode", StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.Name, "Version", StringComparison.OrdinalIgnoreCase));

    public SecuritySection? Section(string name) =>
        Sections.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    public string? Value(string section, string name) => Section(section)?.Value(name);
}

/// <summary>
/// Reads and writes the security template a GPO keeps at
/// <c>Machine\Microsoft\Windows NT\SecEdit\GptTmpl.inf</c>.
/// </summary>
/// <remarks>
/// <para>
/// The format was taken from a real file — the domain's own Default Domain Policy
/// as cached under <c>%SystemRoot%\System32\GroupPolicy\DataStore</c> — not from
/// documentation. Three things about it would have been guessed wrong:
/// </para>
/// <list type="bullet">
///   <item>it is <b>UTF-16 little-endian with a byte order mark</b>, which is what
///     <c>[Unicode] Unicode=yes</c> at the top is declaring;</item>
///   <item>lines end <b>CRLF</b> and the file ends with one;</item>
///   <item>spacing is not uniform — <c>Name = Value</c> in most sections but
///     <c>Path=4,1</c> under <c>[Registry Values]</c>.</item>
/// </list>
/// <para>
/// Because of that last point every line is kept exactly as read, and a template
/// Edict has not modified is written back byte for byte. The same discipline as
/// <see cref="RegistryPolFile"/>, and for the same reason: a file that differs from
/// what Windows wrote is a file whose differences have to be explained.
/// </para>
/// </remarks>
public static class SecurityTemplateFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static SecurityTemplate Parse(byte[] contents)
    {
        ArgumentNullException.ThrowIfNull(contents);

        return Parse(Decode(contents));
    }

    public static SecurityTemplate Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var sections = new List<SecuritySection>();
        var name = string.Empty;
        var entries = new List<SecurityEntry>();
        var started = false;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var trimmed = line.Trim();

            if (trimmed.Length == 0 || trimmed[0] == ';')
            {
                continue;
            }

            if (trimmed[0] == '[' && trimmed[^1] == ']')
            {
                if (started)
                {
                    sections.Add(new SecuritySection(name, entries));
                }

                name = trimmed[1..^1];
                entries = [];
                started = true;
                continue;
            }

            var separator = line.IndexOf('=');

            if (separator < 0)
            {
                // A line that is neither a section nor an assignment is kept rather
                // than dropped: it is part of what the file says, and dropping it
                // would silently change the GPO on the next write.
                entries.Add(new SecurityEntry(trimmed, string.Empty, line));
                continue;
            }

            entries.Add(new SecurityEntry(
                line[..separator].Trim(),
                line[(separator + 1)..].Trim(),
                line));
        }

        if (started)
        {
            sections.Add(new SecuritySection(name, entries));
        }

        return new SecurityTemplate(sections);
    }

    /// <summary>
    /// Writes the template as Windows does: UTF-16 little-endian with a byte order
    /// mark, CRLF line endings, and a trailing newline.
    /// </summary>
    public static byte[] Write(SecurityTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);

        var builder = new StringBuilder();

        foreach (var section in template.Sections)
        {
            builder.Append('[').Append(section.Name).Append(']').Append("\r\n");

            foreach (var entry in section.Entries)
            {
                builder.Append(entry.Render()).Append("\r\n");
            }
        }

        return new UnicodeEncoding(bigEndian: false, byteOrderMark: true)
            .GetPreamble()
            .Concat(Encoding.Unicode.GetBytes(builder.ToString()))
            .ToArray();
    }

    public static SecurityTemplate Read(string path) => Parse(File.ReadAllBytes(path));

    public static void Save(string path, SecurityTemplate template) =>
        File.WriteAllBytes(path, Write(template));

    /// <summary>
    /// Decodes by the byte order mark, falling back to UTF-8.
    /// </summary>
    /// <remarks>
    /// Every GptTmpl.inf seen so far is UTF-16 with a mark, which is what
    /// <c>Unicode=yes</c> means. The fallback is for a file someone has edited with
    /// a tool that did not preserve that, which would otherwise be read as
    /// gibberish rather than as an error.
    /// </remarks>
    private static string Decode(byte[] contents)
    {
        if (contents.Length >= 2 && contents[0] == 0xFF && contents[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(contents, 2, contents.Length - 2);
        }

        if (contents.Length >= 2 && contents[0] == 0xFE && contents[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(contents, 2, contents.Length - 2);
        }

        if (contents.Length >= 3 && contents[0] == 0xEF && contents[1] == 0xBB && contents[2] == 0xBF)
        {
            return Utf8NoBom.GetString(contents, 3, contents.Length - 3);
        }

        return Utf8NoBom.GetString(contents);
    }
}
