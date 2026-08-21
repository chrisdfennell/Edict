using Edict.Policy;

namespace Edict.Policy.Tests;

/// <summary>
/// The test the brief asked for before the writer could be trusted: build the same
/// settings Edict would, and assert the bytes are identical to those GPMC produced
/// for the same settings.
///
/// The fixture was captured by <c>tools\Capture-BackupFixture.ps1</c>, which created
/// a throwaway unlinked GPO, set five values through <c>Set-GPRegistryValue</c> —
/// GPMC's own writer — backed it up and deleted the GPO. It contains only invented
/// values under <c>Software\Policies\Edict\Fixture</c>: nothing from any real domain.
///
/// It already earned its keep. Edict wrote the disabled-value marker as a space
/// because that is what the documentation implies; GPMC writes an empty string.
/// The comparison caught it.
/// </summary>
public class GpmcComparisonTests
{
    private const string Key = @"Software\Policies\Edict\Fixture";

    private static byte[] GpmcBytes() =>
        File.ReadAllBytes(Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "gpmc-authored-registry.pol"));

    /// <summary>The five settings the capture script configured, in the order it set them.</summary>
    private static RegistryPolEntry[] SameSettings() =>
    [
        RegistryPolEntry.Dword(Key, "DwordValue", 4242),
        RegistryPolEntry.String(Key, "StringValue", "a string value"),
        RegistryPolEntry.ExpandString(Key, "ExpandValue", @"%SystemRoot%\System32"),
        RegistryPolEntry.MultiString(Key, "MultiValue", ["one", "two", "three"]),
        RegistryPolEntry.Delete(Key, "DisabledValue"),
    ];

    [Fact]
    public void Edict_writes_the_same_bytes_gpmc_does()
    {
        var expected = GpmcBytes();
        var actual = RegistryPolFile.Write(SameSettings());

        Assert.True(
            expected.AsSpan().SequenceEqual(actual),
            Describe(expected, actual));
    }

    [Fact]
    public void Reads_the_gpmc_file_back_into_the_same_settings()
    {
        var entries = RegistryPolFile.Read(GpmcBytes());
        var expected = SameSettings();

        Assert.Equal(expected.Length, entries.Count);

        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].Key, entries[i].Key);
            Assert.Equal(expected[i].ValueName, entries[i].ValueName);
            Assert.Equal(expected[i].Type, entries[i].Type);
            Assert.Equal(expected[i].Data, entries[i].Data);
        }
    }

    [Fact]
    public void Round_trips_the_gpmc_file_byte_for_byte()
    {
        var original = GpmcBytes();

        Assert.Equal(original, RegistryPolFile.Write(RegistryPolFile.Read(original)));
    }

    [Fact]
    public void A_dword_is_written_little_endian()
    {
        var entry = RegistryPolFile.Read(GpmcBytes()).Single(e => e.ValueName == "DwordValue");

        Assert.Equal(RegistryValueType.Dword, entry.Type);
        Assert.Equal(4242u, entry.AsDword());
        Assert.Equal([0x92, 0x10, 0x00, 0x00], entry.Data);
    }

    [Fact]
    public void A_string_includes_its_null_terminator_in_the_declared_size()
    {
        var entry = RegistryPolFile.Read(GpmcBytes()).Single(e => e.ValueName == "StringValue");

        // "a string value" is 14 characters: 28 bytes of text plus a 2-byte terminator.
        Assert.Equal(30, entry.Data.Length);
        Assert.Equal("a string value", entry.AsString());
    }

    [Fact]
    public void An_expandable_string_keeps_its_unexpanded_form()
    {
        var entry = RegistryPolFile.Read(GpmcBytes()).Single(e => e.ValueName == "ExpandValue");

        Assert.Equal(RegistryValueType.ExpandString, entry.Type);
        Assert.Equal(@"%SystemRoot%\System32", entry.AsString());
    }

    [Fact]
    public void A_multi_string_is_null_separated_and_double_null_terminated()
    {
        var entry = RegistryPolFile.Read(GpmcBytes()).Single(e => e.ValueName == "MultiValue");

        Assert.Equal(RegistryValueType.MultiString, entry.Type);
        Assert.Equal(["one", "two", "three"], entry.AsMultiString());

        // one\0two\0three\0\0 — fifteen UTF-16 units.
        Assert.Equal(30, entry.Data.Length);
        Assert.Equal([0, 0], entry.Data[^2..]);
    }

    [Fact]
    public void A_disabled_value_is_an_empty_string_not_a_space()
    {
        // The bug this fixture caught. GPMC writes REG_SZ with two bytes: a bare
        // null terminator. Writing a space produces a file subtly unlike Windows',
        // which is the kind of difference that yields a policy that appears to
        // apply and does not.
        var entry = RegistryPolFile.Read(GpmcBytes()).Single(e => e.ValueName.StartsWith("**del.", StringComparison.Ordinal));

        Assert.Equal("**del.DisabledValue", entry.ValueName);
        Assert.Equal(RegistryValueType.String, entry.Type);
        Assert.Equal([0x00, 0x00], entry.Data);
        Assert.True(entry.IsDeleteInstruction);
    }

    [Fact]
    public void The_whole_fixture_is_the_expected_size()
    {
        // A canary: if this changes, the fixture was replaced and every expectation
        // above needs revisiting rather than quietly adjusting.
        Assert.Equal(670, GpmcBytes().Length);
    }

    private static string Describe(byte[] expected, byte[] actual)
    {
        if (expected.Length != actual.Length)
        {
            return $"GPMC wrote {expected.Length} bytes, Edict wrote {actual.Length}.";
        }

        for (var i = 0; i < expected.Length; i++)
        {
            if (expected[i] != actual[i])
            {
                var from = Math.Max(0, i - 8);
                var length = Math.Min(16, expected.Length - from);

                return $"First difference at offset {i}: GPMC 0x{expected[i]:X2}, Edict 0x{actual[i]:X2}.\n" +
                       $"  GPMC : {Convert.ToHexString(expected, from, length)}\n" +
                       $"  Edict: {Convert.ToHexString(actual, from, length)}";
            }
        }

        return "The files match.";
    }
}
