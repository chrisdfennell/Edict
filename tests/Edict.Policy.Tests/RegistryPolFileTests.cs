using System.Text;
using Edict.Policy;

namespace Edict.Policy.Tests;

public class RegistryPolFileTests
{
    private const string Key = @"Software\Policies\Edict\Test";

    private static IReadOnlyList<RegistryPolEntry> RoundTrip(params RegistryPolEntry[] entries) =>
        RegistryPolFile.Read(RegistryPolFile.Write(entries));

    // --- Layout ---------------------------------------------------------------

    [Fact]
    public void Writes_the_exact_documented_byte_layout()
    {
        // Pinned byte for byte. Everything else in this project rests on getting
        // these forty bytes right, so they are spelled out rather than derived.
        var bytes = RegistryPolFile.Write([RegistryPolEntry.Dword("S", "V", 1)]);

        byte[] expected =
        [
            0x50, 0x52, 0x65, 0x67,   // "PReg"
            0x01, 0x00, 0x00, 0x00,   // version 1

            0x5B, 0x00,               // '['
            0x53, 0x00,               // "S"
            0x00, 0x00,               //   null terminator
            0x3B, 0x00,               // ';'
            0x56, 0x00,               // "V"
            0x00, 0x00,               //   null terminator
            0x3B, 0x00,               // ';'
            0x04, 0x00, 0x00, 0x00,   // type = REG_DWORD
            0x3B, 0x00,               // ';'
            0x04, 0x00, 0x00, 0x00,   // size = 4 bytes
            0x3B, 0x00,               // ';'
            0x01, 0x00, 0x00, 0x00,   // data
            0x5D, 0x00,               // ']'
        ];

        Assert.Equal(expected, bytes);
    }

    [Fact]
    public void An_empty_policy_is_just_the_header()
    {
        var bytes = RegistryPolFile.Write([]);

        Assert.Equal(RegistryPolFile.HeaderLength, bytes.Length);
        Assert.Equal("PReg"u8.ToArray(), bytes[..4]);
    }

    [Fact]
    public void A_header_only_file_reads_as_no_settings()
    {
        // Valid and meaningful: the GPO configures no Administrative Templates.
        Assert.Empty(RegistryPolFile.Read(RegistryPolFile.Write([])));
    }

    // --- Value types ----------------------------------------------------------

    [Fact]
    public void Round_trips_a_dword()
    {
        var entry = Assert.Single(RoundTrip(RegistryPolEntry.Dword(Key, "Number", 0xDEADBEEF)));

        Assert.Equal(RegistryValueType.Dword, entry.Type);
        Assert.Equal(0xDEADBEEFu, entry.AsDword());
    }

    [Fact]
    public void Round_trips_a_qword()
    {
        var entry = Assert.Single(RoundTrip(RegistryPolEntry.QWord(Key, "Big", 0x0102030405060708)));

        Assert.Equal(RegistryValueType.QWord, entry.Type);
        Assert.Equal(0x0102030405060708ul, entry.AsQWord());
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("")]
    [InlineData("with spaces and punctuation!")]
    [InlineData(@"C:\Program Files\Something")]
    public void Round_trips_a_string(string value)
    {
        var entry = Assert.Single(RoundTrip(RegistryPolEntry.String(Key, "Text", value)));

        Assert.Equal(RegistryValueType.String, entry.Type);
        Assert.Equal(value, entry.AsString());
    }

    [Fact]
    public void A_string_is_written_with_its_null_terminator()
    {
        // The registry expects REG_SZ data to include the terminator; omitting it
        // produces values that read back truncated on the client.
        var entry = Assert.Single(RoundTrip(RegistryPolEntry.String(Key, "Text", "ab")));

        Assert.Equal(6, entry.Data.Length);
        Assert.Equal(0, entry.Data[^1]);
        Assert.Equal(0, entry.Data[^2]);
    }

    [Fact]
    public void Round_trips_an_expandable_string()
    {
        var entry = Assert.Single(
            RoundTrip(RegistryPolEntry.ExpandString(Key, "Path", "%SystemRoot%\\System32")));

        Assert.Equal(RegistryValueType.ExpandString, entry.Type);
        Assert.Equal("%SystemRoot%\\System32", entry.AsString());
    }

    [Fact]
    public void Round_trips_a_multi_string()
    {
        string[] values = ["first", "second", "third"];

        var entry = Assert.Single(RoundTrip(RegistryPolEntry.MultiString(Key, "List", values)));

        Assert.Equal(RegistryValueType.MultiString, entry.Type);
        Assert.Equal(values, entry.AsMultiString());
    }

    [Fact]
    public void A_multi_string_ends_with_a_double_null()
    {
        var entry = Assert.Single(RoundTrip(RegistryPolEntry.MultiString(Key, "List", ["a"])));

        // "a\0" then the list terminator "\0".
        Assert.Equal([0x61, 0x00, 0x00, 0x00, 0x00, 0x00], entry.Data);
    }

    [Fact]
    public void Round_trips_an_empty_multi_string()
    {
        var entry = Assert.Single(RoundTrip(RegistryPolEntry.MultiString(Key, "List", [])));

        Assert.Equal([0x00, 0x00], entry.Data);
        Assert.Empty(entry.AsMultiString()!);
    }

    [Fact]
    public void Round_trips_binary_data()
    {
        var data = Enumerable.Range(0, 512).Select(i => (byte)(i % 251)).ToArray();

        var entry = Assert.Single(RoundTrip(RegistryPolEntry.Binary(Key, "Blob", data)));

        Assert.Equal(RegistryValueType.Binary, entry.Type);
        Assert.Equal(data, entry.Data);
    }

    [Fact]
    public void Round_trips_a_value_with_no_data()
    {
        // Real files contain these: Windows writes REG_NONE with zero length for
        // container keys such as ...\CRLs\.
        var entry = Assert.Single(
            RoundTrip(new RegistryPolEntry(Key + @"\CRLs\", string.Empty, RegistryValueType.None, [])));

        Assert.Equal(RegistryValueType.None, entry.Type);
        Assert.Empty(entry.Data);
        Assert.Equal(string.Empty, entry.ValueName);
    }

    [Fact]
    public void Round_trips_an_unrecognised_value_type()
    {
        // Carrying a type we do not understand is better than dropping or
        // rewriting it: the file must survive a round trip regardless.
        var entry = Assert.Single(
            RoundTrip(new RegistryPolEntry(Key, "Odd", (RegistryValueType)99, [1, 2, 3])));

        Assert.Equal((RegistryValueType)99, entry.Type);
        Assert.Equal([1, 2, 3], entry.Data);
    }

    // --- Awkward names --------------------------------------------------------

    [Fact]
    public void Round_trips_names_containing_the_field_separator()
    {
        // Strings are null-terminated inside their field, so a semicolon in a name
        // is ordinary text. Treating it as a separator would corrupt the file.
        var entry = Assert.Single(
            RoundTrip(RegistryPolEntry.Dword(@"Software\a;b", "value;with;semicolons", 7)));

        Assert.Equal(@"Software\a;b", entry.Key);
        Assert.Equal("value;with;semicolons", entry.ValueName);
        Assert.Equal(7u, entry.AsDword());
    }

    [Fact]
    public void Round_trips_names_containing_brackets()
    {
        var entry = Assert.Single(RoundTrip(RegistryPolEntry.Dword(@"Software\[bracket]", "[v]", 1)));

        Assert.Equal(@"Software\[bracket]", entry.Key);
        Assert.Equal("[v]", entry.ValueName);
    }

    [Fact]
    public void Round_trips_non_ascii_text()
    {
        var entry = Assert.Single(
            RoundTrip(RegistryPolEntry.String(@"Software\Ünïcode", "Ключ", "日本語のテキスト")));

        Assert.Equal(@"Software\Ünïcode", entry.Key);
        Assert.Equal("Ключ", entry.ValueName);
        Assert.Equal("日本語のテキスト", entry.AsString());
    }

    [Fact]
    public void Round_trips_many_entries_in_order()
    {
        var entries = Enumerable.Range(0, 200)
            .Select(i => RegistryPolEntry.Dword($@"Software\Key{i % 7}", $"Value{i}", (uint)i))
            .ToArray();

        var result = RoundTrip(entries);

        Assert.Equal(entries.Length, result.Count);
        Assert.Equal(
            entries.Select(e => (e.Key, e.ValueName, e.AsDword())),
            result.Select(e => (e.Key, e.ValueName, e.AsDword())));
    }

    // --- Deletion instructions ------------------------------------------------

    [Fact]
    public void Builds_a_value_deletion_instruction()
    {
        var entry = RegistryPolEntry.Delete(Key, "Unwanted");

        Assert.Equal("**del.Unwanted", entry.ValueName);
        Assert.Equal(RegistryValueType.String, entry.Type);
        Assert.True(entry.IsDeleteInstruction);
    }

    [Theory]
    [InlineData("**del.Something", true)]
    [InlineData("**delvals.", true)]
    [InlineData("**DeleteValues", true)]
    [InlineData("**DeleteKeys", true)]
    [InlineData("**soft.Something", false)]
    [InlineData("Ordinary", false)]
    public void Recognises_deletion_instructions(string valueName, bool expected)
    {
        var entry = new RegistryPolEntry(Key, valueName, RegistryValueType.String, []);

        Assert.Equal(expected, entry.IsDeleteInstruction);
    }

    // --- Malformed input ------------------------------------------------------

    [Fact]
    public void An_empty_file_is_rejected()
    {
        // Distinct from a header-only file: this is what a truncated write leaves.
        var ex = Assert.Throws<RegistryPolFormatException>(() => RegistryPolFile.Read([]));

        Assert.Contains("empty", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_file_shorter_than_the_header_is_rejected()
    {
        var ex = Assert.Throws<RegistryPolFormatException>(
            () => RegistryPolFile.Read([0x50, 0x52, 0x65]));

        Assert.Contains("header", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_wrong_signature_is_rejected()
    {
        byte[] contents = [0x4E, 0x4F, 0x50, 0x45, 0x01, 0x00, 0x00, 0x00];

        var ex = Assert.Throws<RegistryPolFormatException>(() => RegistryPolFile.Read(contents));

        Assert.Contains("PReg", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_version_is_rejected()
    {
        byte[] contents = [0x50, 0x52, 0x65, 0x67, 0x02, 0x00, 0x00, 0x00];

        var ex = Assert.Throws<RegistryPolFormatException>(() => RegistryPolFile.Read(contents));

        Assert.Contains("version", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_truncated_entry_is_rejected_rather_than_silently_shortened()
    {
        var complete = RegistryPolFile.Write([RegistryPolEntry.Binary(Key, "Blob", [1, 2, 3, 4, 5, 6, 7, 8])]);

        var ex = Assert.Throws<RegistryPolFormatException>(
            () => RegistryPolFile.Read(complete[..^6]));

        Assert.Contains("truncated", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_missing_closing_bracket_is_rejected()
    {
        var complete = RegistryPolFile.Write([RegistryPolEntry.Dword(Key, "V", 1)]);

        // Replace the trailing ']' with something else.
        complete[^2] = 0x58;

        var ex = Assert.Throws<RegistryPolFormatException>(() => RegistryPolFile.Read(complete));

        Assert.Contains("]", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_implausible_value_size_is_rejected_without_allocating_it()
    {
        var bytes = new List<byte>();
        bytes.AddRange("PReg"u8.ToArray());
        bytes.AddRange([1, 0, 0, 0]);
        bytes.AddRange(Encoding.Unicode.GetBytes("["));
        bytes.AddRange(Encoding.Unicode.GetBytes("K\0"));
        bytes.AddRange(Encoding.Unicode.GetBytes(";"));
        bytes.AddRange(Encoding.Unicode.GetBytes("V\0"));
        bytes.AddRange(Encoding.Unicode.GetBytes(";"));
        bytes.AddRange([4, 0, 0, 0]);
        bytes.AddRange(Encoding.Unicode.GetBytes(";"));
        bytes.AddRange([0xFF, 0xFF, 0xFF, 0x7F]);   // ~2 GB
        bytes.AddRange(Encoding.Unicode.GetBytes(";"));

        var ex = Assert.Throws<RegistryPolFormatException>(() => RegistryPolFile.Read([.. bytes]));

        Assert.Contains("corrupt", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_unterminated_string_is_rejected()
    {
        var bytes = new List<byte>();
        bytes.AddRange("PReg"u8.ToArray());
        bytes.AddRange([1, 0, 0, 0]);
        bytes.AddRange(Encoding.Unicode.GetBytes("[NeverEnds"));

        var ex = Assert.Throws<RegistryPolFormatException>(() => RegistryPolFile.Read([.. bytes]));

        Assert.Contains("null-terminated", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Malformed_files_report_where_the_problem_is()
    {
        var complete = RegistryPolFile.Write(
        [
            RegistryPolEntry.Dword(Key, "First", 1),
            RegistryPolEntry.Dword(Key, "Second", 2),
        ]);

        complete[^2] = 0x58;

        var ex = Assert.Throws<RegistryPolFormatException>(() => RegistryPolFile.Read(complete));

        // An offset makes a corrupt file diagnosable instead of merely rejected.
        Assert.Matches(@"\d+", ex.Message);
    }

    // --- Value rendering ------------------------------------------------------

    [Theory]
    [InlineData(RegistryValueType.Dword, "42")]
    [InlineData(RegistryValueType.String, "hello")]
    public void Describes_values_for_display(RegistryValueType type, string expected)
    {
        var entry = type == RegistryValueType.Dword
            ? RegistryPolEntry.Dword(Key, "V", 42)
            : RegistryPolEntry.String(Key, "V", "hello");

        Assert.Equal(expected, entry.DescribeValue());
    }

    [Fact]
    public void Describes_binary_values_by_length_rather_than_dumping_them()
    {
        var entry = RegistryPolEntry.Binary(Key, "Blob", new byte[1170]);

        Assert.Equal("1170 byte(s)", entry.DescribeValue());
    }

    [Fact]
    public void Accessors_return_null_for_the_wrong_type()
    {
        var entry = RegistryPolEntry.String(Key, "V", "text");

        Assert.Null(entry.AsDword());
        Assert.Null(entry.AsQWord());
        Assert.Null(entry.AsMultiString());
    }

    [Fact]
    public void A_malformed_dword_does_not_throw()
    {
        var entry = new RegistryPolEntry(Key, "V", RegistryValueType.Dword, [1, 2]);

        Assert.Null(entry.AsDword());
        Assert.Equal("(malformed DWORD)", entry.DescribeValue());
    }
}
