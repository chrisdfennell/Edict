using System.Text;
using Edict.Policy;

namespace Edict.Policy.Tests;

/// <summary>
/// Against a fixture whose structure was copied from a real domain-authored
/// GptTmpl.inf — the inconsistent spacing included, because that is Microsoft's
/// and reproducing it is the point.
/// </summary>
public class SecurityTemplateFileTests
{
    private static byte[] Fixture() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gptmpl-domain.inf"));

    private static SecurityTemplate Load() => SecurityTemplateFile.Parse(Fixture());

    [Fact]
    public void Round_trips_byte_for_byte()
    {
        // The same standard registry.pol is held to. A file that differs from what
        // Windows wrote is a file whose differences have to be explained.
        Assert.Equal(Fixture(), SecurityTemplateFile.Write(Load()));
    }

    [Fact]
    public void Reads_every_section_in_order()
    {
        Assert.Equal(
            ["Unicode", "System Access", "Kerberos Policy", "Event Audit",
             "Privilege Rights", "Registry Values", "Version"],
            Load().Sections.Select(s => s.Name));
    }

    [Fact]
    public void Reads_password_and_lockout_policy()
    {
        var template = Load();

        Assert.Equal("14", template.Value(SecurityTemplate.SystemAccess, "MinimumPasswordLength"));
        Assert.Equal("90", template.Value(SecurityTemplate.SystemAccess, "MaximumPasswordAge"));
        Assert.Equal("10", template.Value(SecurityTemplate.SystemAccess, "LockoutBadCount"));
    }

    [Fact]
    public void Reads_kerberos_policy()
    {
        Assert.Equal("600", Load().Value(SecurityTemplate.KerberosPolicy, "MaxServiceAge"));
    }

    [Fact]
    public void Reads_a_registry_value_whose_name_contains_backslashes()
    {
        // The key is a path and the value is "type,data", so splitting anywhere but
        // the first '=' loses it.
        var value = Load().Value(
            SecurityTemplate.RegistryValues,
            @"MACHINE\System\CurrentControlSet\Control\Lsa\LmCompatibilityLevel");

        Assert.Equal("4,5", value);
    }

    [Fact]
    public void Reads_a_registry_value_containing_a_quoted_string()
    {
        var value = Load().Value(
            SecurityTemplate.RegistryValues,
            @"MACHINE\Software\Microsoft\Windows\CurrentVersion\Policies\System\LegalNoticeCaption");

        Assert.Equal("1,\"Notice\"", value);
    }

    [Fact]
    public void Reads_privilege_rights_as_written()
    {
        // A right lists the SIDs it is granted to, comma separated and *-prefixed.
        // Kept verbatim: interpreting them is a separate job from reading the file.
        var value = Load().Value(SecurityTemplate.PrivilegeRights, "SeRemoteInteractiveLogonRight");

        Assert.Equal("*S-1-5-32-544,*S-1-5-32-555", value);
    }

    [Fact]
    public void Keeps_the_signature_line_intact()
    {
        Assert.Equal("\"$CHICAGO$\"", Load().Value("Version", "signature"));
    }

    [Fact]
    public void Writes_utf16_little_endian_with_a_byte_order_mark()
    {
        // Which is what "[Unicode] Unicode=yes" at the top of the file is declaring.
        var written = SecurityTemplateFile.Write(Load());

        Assert.Equal(0xFF, written[0]);
        Assert.Equal(0xFE, written[1]);
    }

    [Fact]
    public void Writes_crlf_line_endings_and_a_trailing_newline()
    {
        var text = Encoding.Unicode.GetString(SecurityTemplateFile.Write(Load())[2..]);

        Assert.Contains("\r\n", text);
        Assert.DoesNotContain("\n\n", text);
        Assert.EndsWith("\r\n", text);
    }

    [Fact]
    public void An_entry_edict_creates_is_written_in_the_usual_shape()
    {
        var template = new SecurityTemplate(
        [
            new SecuritySection("System Access", [new SecurityEntry("MinimumPasswordLength", "14")]),
        ]);

        var text = Encoding.Unicode.GetString(SecurityTemplateFile.Write(template)[2..]);

        Assert.Equal("[System Access]\r\nMinimumPasswordLength = 14\r\n", text);
    }

    [Fact]
    public void An_unmodified_entry_keeps_the_spacing_it_was_read_with()
    {
        // Registry Values has no spaces around '='; every other section does.
        // Canonicalising would rewrite lines Edict was not asked to touch.
        var entry = Load()
            .Section(SecurityTemplate.RegistryValues)!
            .Entries[0];

        Assert.DoesNotContain(" = ", entry.Render());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("; just a comment")]
    public void An_empty_or_commentary_file_reads_as_empty(string text)
    {
        var template = SecurityTemplateFile.Parse(text);

        Assert.Empty(template.Sections);
        Assert.True(template.IsEmpty);
    }

    [Fact]
    public void A_template_with_only_a_header_counts_as_empty()
    {
        // Unicode and Version say nothing about what the GPO does, so a file
        // carrying only those configures nothing.
        var template = SecurityTemplateFile.Parse("[Unicode]\r\nUnicode=yes\r\n[Version]\r\nRevision=1\r\n");

        Assert.True(template.IsEmpty);
    }

    [Fact]
    public void A_template_with_a_real_section_is_not_empty()
    {
        var template = SecurityTemplateFile.Parse(
            "[Unicode]\r\nUnicode=yes\r\n[System Access]\r\nMinimumPasswordLength = 8\r\n");

        Assert.False(template.IsEmpty);
    }

    [Fact]
    public void Reads_utf8_as_well_as_utf16()
    {
        // Every file Windows writes is UTF-16, but one edited with the wrong tool
        // should read as text rather than as gibberish.
        var utf8 = Encoding.UTF8.GetBytes("[System Access]\r\nMinimumPasswordLength = 8\r\n");

        Assert.Equal("8", SecurityTemplateFile.Parse(utf8).Value(SecurityTemplate.SystemAccess, "MinimumPasswordLength"));
    }
}
