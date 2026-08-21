using Edict.Admx;
using Edict.Admx.Model;

namespace Edict.Admx.Tests;

/// <summary>
/// The awkward store: every element kind, explicit values and lists, a category
/// cycle, an undeclared prefix, an unloaded namespace, a missing string, a file
/// with no .adml, and a file that is not valid XML at all.
///
/// The governing rule is that none of these may cost the operator the catalogue —
/// they become problems on the result, not exceptions.
/// </summary>
public class CatalogEdgeCaseTests
{
    private static readonly PolicyCatalog Catalog = Load();

    private static PolicyCatalog Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Edge");
        return new PolicyDefinitionsLoader().Load(path, isCentralStore: false);
    }

    private static PolicyDefinition Policy(string name) =>
        Catalog.Policies.Single(p => p.Name == name);

    private static PolicyElement Element(string policy, string id) =>
        Policy(policy).Elements.Single(e => e.Id == id);

    [Fact]
    public void A_file_that_is_not_valid_xml_does_not_stop_the_load()
    {
        Assert.Contains(Catalog.Policies, p => p.Name == "AllElements");

        Assert.Contains(
            Catalog.Problems,
            p => p.Severity == CatalogProblemSeverity.Error && p.File == "Broken.admx");
    }

    [Fact]
    public void A_file_with_no_adml_is_reported_and_falls_back_to_internal_names()
    {
        var policy = Policy("OrphanPolicy");

        Assert.Equal("OrphanPolicy", policy.DisplayName);

        Assert.Contains(
            Catalog.Problems,
            p => p.File == "Orphan.admx" && p.Message.Contains("Orphan.adml", StringComparison.Ordinal));
    }

    [Fact]
    public void A_string_that_does_not_exist_is_reported()
    {
        Assert.Contains(
            Catalog.Problems,
            p => p.Message.Contains("NoSuchString", StringComparison.Ordinal));
    }

    [Fact]
    public void An_undeclared_prefix_is_reported()
    {
        Assert.Contains(
            Catalog.Problems,
            p => p.Message.Contains("nosuchprefix", StringComparison.Ordinal));
    }

    [Fact]
    public void A_reference_to_an_unloaded_namespace_is_reported()
    {
        Assert.Contains(
            Catalog.Problems,
            p => p.Message.Contains("Edict.Test.NotLoaded", StringComparison.Ordinal));

        Assert.Null(Policy("AbsentNamespace").SupportedOn);
    }

    [Fact]
    public void A_missing_category_is_reported_and_the_policy_survives()
    {
        var policy = Policy("MissingCategory");

        Assert.Equal("(uncategorised)", policy.CategoryPath);
        Assert.Contains(
            Catalog.Problems,
            p => p.Message.Contains("DoesNotExist", StringComparison.Ordinal));
    }

    [Fact]
    public void A_category_cycle_is_reported_rather_than_looping_forever()
    {
        // If this test hangs rather than fails, the cycle guard has regressed.
        var policy = Policy("InCycle");

        Assert.NotEmpty(policy.CategoryPath);
        Assert.Contains(
            Catalog.Problems,
            p => p.Message.Contains("cycle", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("BoolElement", PolicyElementKind.Boolean)]
    [InlineData("DecimalElement", PolicyElementKind.Decimal)]
    [InlineData("LongElement", PolicyElementKind.LongDecimal)]
    [InlineData("TextElement", PolicyElementKind.Text)]
    [InlineData("MultiElement", PolicyElementKind.MultiText)]
    [InlineData("EnumElement", PolicyElementKind.Enum)]
    [InlineData("ListElement", PolicyElementKind.List)]
    public void Reads_every_element_kind(string id, PolicyElementKind expected)
    {
        Assert.Equal(expected, Element("AllElements", id).Kind);
    }

    [Fact]
    public void Reads_decimal_constraints()
    {
        var element = Element("AllElements", "DecimalElement");

        Assert.Equal(1, element.MinValue);
        Assert.Equal(99, element.MaxValue);
        Assert.True(element.Required);
    }

    [Fact]
    public void Reads_text_constraints()
    {
        var element = Element("AllElements", "TextElement");

        Assert.Equal(255, element.MaxLength);
        Assert.True(element.Expandable);
    }

    [Fact]
    public void Reads_list_element_attributes()
    {
        var element = Element("AllElements", "ListElement");

        Assert.Equal(@"Software\Policies\Edict\List", element.RegistryKey);
        Assert.Equal("Item", element.ValuePrefix);
        Assert.True(element.ExplicitValue);
    }

    [Fact]
    public void Reads_labels_from_every_presentation_element_shape()
    {
        // checkBox and dropdownList carry their label as text; textBox nests it in
        // a <label> child alongside a <defaultValue>. Both must work, and the
        // default must not leak into the label.
        Assert.Equal("Enable the thing", Element("AllElements", "BoolElement").Label);
        Assert.Equal("How many things", Element("AllElements", "DecimalElement").Label);
        Assert.Equal("Some text", Element("AllElements", "TextElement").Label);
        Assert.Equal("Pick one", Element("AllElements", "EnumElement").Label);
        Assert.Equal("A list of things", Element("AllElements", "ListElement").Label);
    }

    [Fact]
    public void Reads_defaults_from_presentation_attributes_and_children()
    {
        Assert.Equal("true", Element("AllElements", "BoolElement").DefaultValue);
        Assert.Equal("10", Element("AllElements", "DecimalElement").DefaultValue);
        Assert.Equal("a default", Element("AllElements", "TextElement").DefaultValue);
    }

    [Fact]
    public void Reads_enum_values_of_every_kind()
    {
        var options = Element("AllElements", "EnumElement").Options;

        Assert.Equal(3, options.Count);

        Assert.Equal("First option", options[0].DisplayName);
        Assert.Equal(RegistryValueKind.Number, options[0].Value.Kind);
        Assert.Equal(1, options[0].Value.NumberValue);

        Assert.Equal(RegistryValueKind.String, options[1].Value.Kind);
        Assert.Equal("two", options[1].Value.StringValue);

        Assert.True(options[2].Value.IsDelete);
    }

    [Fact]
    public void Reads_explicit_enabled_and_disabled_values()
    {
        var policy = Policy("WithValues");

        Assert.NotNull(policy.EnabledValue);
        Assert.Equal(1, policy.EnabledValue.NumberValue);

        Assert.NotNull(policy.DisabledValue);
        Assert.True(policy.DisabledValue.IsDelete);
    }

    [Fact]
    public void Reads_enabled_and_disabled_lists_including_the_default_key()
    {
        var policy = Policy("WithValues");

        Assert.Equal(2, policy.EnabledList.Count);

        // Items inherit defaultKey unless they name their own.
        Assert.Equal(@"Software\Policies\Edict\Extra", policy.EnabledList[0].RegistryKey);
        Assert.Equal("ExtraOn", policy.EnabledList[0].ValueName);

        Assert.Equal(@"Software\Policies\Edict\Other", policy.EnabledList[1].RegistryKey);
        Assert.Equal("yes", policy.EnabledList[1].Value.StringValue);

        var disabled = Assert.Single(policy.DisabledList);
        Assert.True(disabled.Value.IsDelete);
    }

    [Fact]
    public void Preserves_line_breaks_in_explain_text_but_trims_the_edges()
    {
        var explain = Policy("AllElements").ExplainText;

        Assert.NotNull(explain);
        Assert.StartsWith("This setting exists", explain, StringComparison.Ordinal);
        Assert.EndsWith("is visible.", explain, StringComparison.Ordinal);
        Assert.Contains('\n', explain);
    }
}
