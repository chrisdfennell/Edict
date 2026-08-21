using System.Text;

namespace Edict.Policy;

/// <summary>Registry value types, matching the REG_* constants written into registry.pol.</summary>
public enum RegistryValueType
{
    None = 0,
    String = 1,
    ExpandString = 2,
    Binary = 3,
    Dword = 4,
    DwordBigEndian = 5,
    Link = 6,
    MultiString = 7,
    ResourceList = 8,
    QWord = 11,
}

/// <summary>
/// One value in a registry.pol file.
/// </summary>
/// <remarks>
/// Administrative Templates express deletion through conventions in the *value
/// name* rather than through a separate record type — <c>**del.Something</c>
/// removes a value, <c>**delvals.</c> removes every value in the key. The codec
/// carries those names verbatim rather than interpreting them, so a file survives
/// a round trip byte for byte whether or not we understand what it means.
/// </remarks>
public sealed record RegistryPolEntry(
    string Key,
    string ValueName,
    RegistryValueType Type,
    byte[] Data)
{
    /// <summary>Prefix that marks a value-deletion instruction.</summary>
    public const string DeletePrefix = "**del.";

    /// <summary>Value name that deletes every value under the key.</summary>
    public const string DeleteAllValues = "**delvals.";

    /// <summary>Prefix for a value written only when it is not already present.</summary>
    public const string SoftPrefix = "**soft.";

    public bool IsDeleteInstruction =>
        ValueName.StartsWith(DeletePrefix, StringComparison.OrdinalIgnoreCase)
        || ValueName.Equals(DeleteAllValues, StringComparison.OrdinalIgnoreCase)
        || ValueName.StartsWith("**deletevalues", StringComparison.OrdinalIgnoreCase)
        || ValueName.StartsWith("**deletekeys", StringComparison.OrdinalIgnoreCase);

    public static RegistryPolEntry Dword(string key, string valueName, uint value) =>
        new(key, valueName, RegistryValueType.Dword, BitConverter.GetBytes(value));

    public static RegistryPolEntry QWord(string key, string valueName, ulong value) =>
        new(key, valueName, RegistryValueType.QWord, BitConverter.GetBytes(value));

    public static RegistryPolEntry String(string key, string valueName, string value) =>
        new(key, valueName, RegistryValueType.String, NullTerminated(value));

    public static RegistryPolEntry ExpandString(string key, string valueName, string value) =>
        new(key, valueName, RegistryValueType.ExpandString, NullTerminated(value));

    public static RegistryPolEntry Binary(string key, string valueName, byte[] value) =>
        new(key, valueName, RegistryValueType.Binary, value);

    /// <summary>
    /// REG_MULTI_SZ: each string null-terminated, the sequence terminated by a
    /// further null. An empty list is a single terminating null.
    /// </summary>
    public static RegistryPolEntry MultiString(string key, string valueName, IEnumerable<string> values)
    {
        var buffer = new List<byte>();

        foreach (var value in values)
        {
            buffer.AddRange(NullTerminated(value));
        }

        buffer.AddRange([0, 0]);

        return new RegistryPolEntry(key, valueName, RegistryValueType.MultiString, [.. buffer]);
    }

    /// <summary>
    /// The instruction that removes a value.
    /// </summary>
    /// <remarks>
    /// Verified against a file produced by Set-GPRegistryValue -Disable: the entry
    /// is REG_SZ with exactly two bytes of data, a bare null terminator — an empty
    /// string, not a space. An earlier version of this wrote a space because that
    /// is what the documentation implies, which would have produced files subtly
    /// unlike the ones Windows writes.
    /// </remarks>
    public static RegistryPolEntry Delete(string key, string valueName) =>
        new(key, DeletePrefix + valueName, RegistryValueType.String, [0x00, 0x00]);

    public uint? AsDword() =>
        Type == RegistryValueType.Dword && Data.Length >= 4
            ? BitConverter.ToUInt32(Data, 0)
            : null;

    public ulong? AsQWord() =>
        Type == RegistryValueType.QWord && Data.Length >= 8
            ? BitConverter.ToUInt64(Data, 0)
            : null;

    public string? AsString() =>
        Type is RegistryValueType.String or RegistryValueType.ExpandString
            ? TrimTerminator(Encoding.Unicode.GetString(Data))
            : null;

    public IReadOnlyList<string>? AsMultiString()
    {
        if (Type != RegistryValueType.MultiString)
        {
            return null;
        }

        return Encoding.Unicode.GetString(Data)
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>A short, readable rendering for diffs and previews.</summary>
    public string DescribeValue() => Type switch
    {
        RegistryValueType.Dword => AsDword()?.ToString() ?? "(malformed DWORD)",
        RegistryValueType.QWord => AsQWord()?.ToString() ?? "(malformed QWORD)",
        RegistryValueType.String or RegistryValueType.ExpandString => AsString() ?? string.Empty,
        RegistryValueType.MultiString => string.Join(", ", AsMultiString() ?? []),
        RegistryValueType.None => "(none)",
        _ => $"{Data.Length} byte(s)",
    };

    public bool DataEquals(RegistryPolEntry other) => Data.AsSpan().SequenceEqual(other.Data);

    private static byte[] NullTerminated(string value)
    {
        var encoded = Encoding.Unicode.GetBytes(value);
        var buffer = new byte[encoded.Length + 2];
        encoded.CopyTo(buffer, 0);
        return buffer;
    }

    private static string TrimTerminator(string value) =>
        value.IndexOf('\0') is var index && index >= 0 ? value[..index] : value;
}
