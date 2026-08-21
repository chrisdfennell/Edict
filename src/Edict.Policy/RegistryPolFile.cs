using System.Buffers.Binary;
using System.Text;

namespace Edict.Policy;

/// <summary>
/// Reader and writer for the registry.pol binary format used by Administrative
/// Templates.
/// </summary>
/// <remarks>
/// <para>The layout, confirmed against a file produced by Windows itself:</para>
/// <code>
/// "PReg"            4 bytes, ASCII signature
/// version           uint32, little-endian, currently 1
/// then repeating, with [ ; and ] written as UTF-16 characters:
///   [ key\0 ; valueName\0 ; type(uint32) ; size(uint32) ; data(size bytes) ]
/// </code>
/// <para>
/// Strings are UTF-16 little-endian and null-terminated inside their field, so a
/// semicolon inside a key or value name is not a separator and does not need
/// escaping. <c>size</c> counts data bytes only.
/// </para>
/// <para>
/// A file containing only the header is valid and means the GPO configures no
/// Administrative Template settings.
/// </para>
/// </remarks>
public static class RegistryPolFile
{
    /// <summary>"PReg" — the file signature.</summary>
    public static ReadOnlySpan<byte> Signature => "PReg"u8;

    public const uint CurrentVersion = 1;

    /// <summary>Header length: signature plus version.</summary>
    public const int HeaderLength = 8;

    private const char Open = '[';
    private const char Separator = ';';
    private const char Close = ']';

    /// <summary>
    /// A single value larger than this is treated as corruption rather than
    /// allocated. Real policy values are orders of magnitude smaller; the largest
    /// seen in practice is a certificate blob of a few kilobytes.
    /// </summary>
    private const uint MaxReasonableValueSize = 16 * 1024 * 1024;

    public static IReadOnlyList<RegistryPolEntry> Read(byte[] contents)
    {
        ArgumentNullException.ThrowIfNull(contents);

        if (contents.Length == 0)
        {
            // An empty file is not the same as a header-only file. Treating it as
            // "no settings" would silently accept a truncated write.
            throw new RegistryPolFormatException("The file is empty; it has no PReg header.");
        }

        if (contents.Length < HeaderLength)
        {
            throw new RegistryPolFormatException(
                $"The file is {contents.Length} bytes, shorter than the {HeaderLength}-byte header.");
        }

        if (!contents.AsSpan(0, 4).SequenceEqual(Signature))
        {
            throw new RegistryPolFormatException(
                "The file does not start with the 'PReg' signature, so it is not a registry.pol file.");
        }

        var version = BinaryPrimitives.ReadUInt32LittleEndian(contents.AsSpan(4, 4));

        if (version != CurrentVersion)
        {
            throw new RegistryPolFormatException(
                $"Unsupported registry.pol version {version}; only version {CurrentVersion} is understood.");
        }

        var entries = new List<RegistryPolEntry>();
        var position = HeaderLength;

        while (position < contents.Length)
        {
            entries.Add(ReadEntry(contents, ref position));
        }

        return entries;
    }

    public static IReadOnlyList<RegistryPolEntry> Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);

        return Read(buffer.ToArray());
    }

    public static IReadOnlyList<RegistryPolEntry> ReadFile(string path) =>
        Read(File.ReadAllBytes(path));

    public static byte[] Write(IEnumerable<RegistryPolEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        using var buffer = new MemoryStream();

        buffer.Write(Signature);

        Span<byte> scratch = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(scratch, CurrentVersion);
        buffer.Write(scratch);

        foreach (var entry in entries)
        {
            WriteChar(buffer, Open);
            WriteString(buffer, entry.Key);
            WriteChar(buffer, Separator);
            WriteString(buffer, entry.ValueName);
            WriteChar(buffer, Separator);

            BinaryPrimitives.WriteUInt32LittleEndian(scratch, (uint)entry.Type);
            buffer.Write(scratch);
            WriteChar(buffer, Separator);

            BinaryPrimitives.WriteUInt32LittleEndian(scratch, (uint)entry.Data.Length);
            buffer.Write(scratch);
            WriteChar(buffer, Separator);

            buffer.Write(entry.Data);
            WriteChar(buffer, Close);
        }

        return buffer.ToArray();
    }

    public static void WriteFile(string path, IEnumerable<RegistryPolEntry> entries) =>
        File.WriteAllBytes(path, Write(entries));

    private static RegistryPolEntry ReadEntry(byte[] contents, ref int position)
    {
        var start = position;

        ExpectChar(contents, ref position, Open, start);
        var key = ReadNullTerminatedString(contents, ref position, start, "key");

        ExpectChar(contents, ref position, Separator, start);
        var valueName = ReadNullTerminatedString(contents, ref position, start, "value name");

        ExpectChar(contents, ref position, Separator, start);
        var type = ReadUInt32(contents, ref position, start, "type");

        ExpectChar(contents, ref position, Separator, start);
        var size = ReadUInt32(contents, ref position, start, "size");

        ExpectChar(contents, ref position, Separator, start);

        if (size > MaxReasonableValueSize)
        {
            throw new RegistryPolFormatException(
                $"The entry at offset {start} declares a {size}-byte value, which is not credible. " +
                "The file is probably corrupt.");
        }

        if (position + size > contents.Length)
        {
            throw new RegistryPolFormatException(
                $"The entry at offset {start} declares {size} bytes of data but only " +
                $"{contents.Length - position} remain. The file is truncated.");
        }

        var data = new byte[size];
        Array.Copy(contents, position, data, 0, (int)size);
        position += (int)size;

        ExpectChar(contents, ref position, Close, start);

        return new RegistryPolEntry(key, valueName, (RegistryValueType)type, data);
    }

    private static void ExpectChar(byte[] contents, ref int position, char expected, int entryStart)
    {
        if (position + 2 > contents.Length)
        {
            throw new RegistryPolFormatException(
                $"The entry at offset {entryStart} ends before its '{expected}' was found.");
        }

        var actual = (char)BinaryPrimitives.ReadUInt16LittleEndian(contents.AsSpan(position, 2));

        if (actual != expected)
        {
            throw new RegistryPolFormatException(
                $"Expected '{expected}' at offset {position} in the entry beginning at " +
                $"{entryStart}, but found '{Describe(actual)}'.");
        }

        position += 2;
    }

    private static string ReadNullTerminatedString(
        byte[] contents,
        ref int position,
        int entryStart,
        string what)
    {
        var start = position;

        while (position + 2 <= contents.Length)
        {
            var unit = BinaryPrimitives.ReadUInt16LittleEndian(contents.AsSpan(position, 2));
            position += 2;

            if (unit == 0)
            {
                return Encoding.Unicode.GetString(contents, start, position - start - 2);
            }
        }

        throw new RegistryPolFormatException(
            $"The {what} in the entry at offset {entryStart} is not null-terminated before the end of the file.");
    }

    private static uint ReadUInt32(byte[] contents, ref int position, int entryStart, string what)
    {
        if (position + 4 > contents.Length)
        {
            throw new RegistryPolFormatException(
                $"The entry at offset {entryStart} ends before its {what} could be read.");
        }

        var value = BinaryPrimitives.ReadUInt32LittleEndian(contents.AsSpan(position, 4));
        position += 4;

        return value;
    }

    private static void WriteChar(Stream stream, char value)
    {
        Span<byte> scratch = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(scratch, value);
        stream.Write(scratch);
    }

    /// <summary>Writes a UTF-16 string with its null terminator.</summary>
    private static void WriteString(Stream stream, string value)
    {
        stream.Write(Encoding.Unicode.GetBytes(value));
        stream.Write([0, 0]);
    }

    private static string Describe(char value) =>
        char.IsControl(value) ? $"U+{(int)value:X4}" : value.ToString();
}

public sealed class RegistryPolFormatException(string message) : Exception(message);
