using Edict.Admx;
using Edict.Admx.Model;

namespace Edict.Admx.Tests;

/// <summary>
/// Exercised against a fixture store containing two genuine Microsoft ADMX files
/// (AttachmentManager and EncryptFilesonMove) plus a minimal stand-in for
/// Windows.admx that declares the namespace they parent onto.
/// </summary>
public class PolicyCatalogTests
{
    private static readonly PolicyCatalog Catalog = Load();

    private static PolicyCatalog Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Store");
        return new PolicyDefinitionsLoader().Load(path, isCentralStore: false);
    }

    private static PolicyDefinition Policy(string name) =>
        Catalog.Policies.Single(p => p.Name == name);

    [Fact]
    public void Loads_every_policy_in_the_store()
    {
        // AttachmentManager contributes eight, EncryptFilesonMove one.
        Assert.Equal(9, Catalog.Policies.Count);
    }

    [Fact]
    public void Reports_no_problems_for_a_well_formed_store()
    {
        Assert.Empty(Catalog.Problems);
    }

    [Fact]
    public void Records_which_store_and_language_were_used()
    {
        Assert.False(Catalog.IsCentralStore);
        Assert.Equal("en-US", Catalog.Language);
        Assert.EndsWith("Store", Catalog.SourcePath);
    }

    [Fact]
    public void Resolves_display_names_from_the_adml()
    {
        var policy = Policy("NoEncryptOnMove");

        Assert.DoesNotContain("$(string.", policy.DisplayName, StringComparison.Ordinal);
        Assert.Equal("Do not automatically encrypt files moved to encrypted folders", policy.DisplayName);
    }

    [Fact]
    public void Resolves_explain_text()
    {
        var policy = Policy("NoEncryptOnMove");

        Assert.NotNull(policy.ExplainText);
        Assert.DoesNotContain("$(string.", policy.ExplainText, StringComparison.Ordinal);
        Assert.Contains("Explorer", policy.ExplainText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Builds_a_category_path_across_namespaces()
    {
        // AttachmentManager.admx parents its category onto windows:WindowsComponents,
        // which is declared in a different file and namespace.
        var policy = Policy("AM_EstimateFileHandlerRisk");

        Assert.Equal(
            "Windows Components" + PolicyCatalogBuilder.PathSeparator + "Attachment Manager",
            policy.CategoryPath);
    }

    [Fact]
    public void Resolves_supported_on_across_namespaces()
    {
        var policy = Policy("AM_EstimateFileHandlerRisk");

        Assert.Equal("At least Windows XP Professional with SP2", policy.SupportedOn);
    }

    [Fact]
    public void Reads_the_registry_key_and_value()
    {
        var policy = Policy("NoEncryptOnMove");

        Assert.Equal(
            @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer",
            policy.RegistryKey);
        Assert.Equal("NoEncryptOnMove", policy.ValueName);
    }

    [Fact]
    public void Reads_the_policy_class()
    {
        Assert.Equal(PolicyClass.Machine, Policy("NoEncryptOnMove").Class);
        Assert.Equal(PolicyClass.User, Policy("AM_EstimateFileHandlerRisk").Class);
    }

    [Fact]
    public void Gives_each_policy_a_namespace_qualified_id()
    {
        Assert.Equal(
            "Microsoft.Policies.EncrypedFiles:NoEncryptOnMove",
            Policy("NoEncryptOnMove").Id);
    }

    [Fact]
    public void Records_the_source_file()
    {
        Assert.Equal("EncryptFilesonMove.admx", Policy("NoEncryptOnMove").SourceFile);
    }

    [Fact]
    public void Reads_enum_options_with_their_registry_values()
    {
        var element = Assert.Single(Policy("AM_EstimateFileHandlerRisk").Elements);

        Assert.Equal(PolicyElementKind.Enum, element.Kind);
        Assert.Equal("UseTrustedHandlers", element.ValueName);
        Assert.Equal(3, element.Options.Count);

        // Values must survive intact — an enum option that writes the wrong number
        // is a policy that silently does the wrong thing.
        Assert.All(element.Options, o => Assert.DoesNotContain("$(string.", o.DisplayName, StringComparison.Ordinal));
        Assert.Equal([2L, 3L, 1L], element.Options.Select(o => o.Value.NumberValue));
    }

    [Fact]
    public void Attaches_presentation_labels_to_elements()
    {
        var element = Assert.Single(Policy("AM_EstimateFileHandlerRisk").Elements);

        Assert.Equal("Determine risk by", element.Label);
    }

    [Fact]
    public void Sorts_policies_by_display_name()
    {
        var names = Catalog.Policies.Select(p => p.DisplayName).ToList();

        Assert.Equal(names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase), names);
    }

    [Fact]
    public void Exposes_categories_with_paths()
    {
        var attachment = Catalog.Categories.Single(c => c.Name == "AM_AM");

        Assert.Equal("Attachment Manager", attachment.DisplayName);
        Assert.Equal("Microsoft.Policies.Windows:WindowsComponents", attachment.ParentId);
        Assert.Contains("Windows Components", attachment.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void Nests_categories_declared_in_the_same_file()
    {
        var logon = Catalog.Categories.Single(c => c.Name == "Logon");

        Assert.Equal("System" + PolicyCatalogBuilder.PathSeparator + "Logon", logon.Path);
    }
}
