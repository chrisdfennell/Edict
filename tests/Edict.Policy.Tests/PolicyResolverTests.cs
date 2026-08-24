using Edict.Admx;
using Edict.Admx.Model;
using Edict.Policy;

namespace Edict.Policy.Tests;

public class PolicyResolverTests
{
    private const string Key = @"Software\Policies\Edict";

    private static PolicyDefinition Policy(
        string id,
        string? valueName,
        RegistryValue? enabled = null,
        RegistryValue? disabled = null,
        IReadOnlyList<PolicyElement>? elements = null,
        PolicyClass policyClass = PolicyClass.Machine) => new()
        {
            Id = id,
            Name = id,
            Namespace = "Test",
            DisplayName = $"Policy {id}",
            CategoryPath = "Test",
            Class = policyClass,
            RegistryKey = Key,
            ValueName = valueName,
            EnabledValue = enabled,
            DisabledValue = disabled,
            Elements = elements ?? [],
            SourceFile = "Test.admx",
        };

    private static ResolvedPolicies Resolve(
        IReadOnlyCollection<PolicyDefinition> catalog,
        params RegistryPolEntry[] entries) =>
        PolicyResolver.Resolve(catalog, entries, PolicyHive.Machine);

    // --- Recognising ----------------------------------------------------------

    [Fact]
    public void Recognises_an_enabled_policy_from_its_default_value()
    {
        var policy = Policy("A", "Mine");

        var setting = Assert.Single(
            Resolve([policy], RegistryPolEntry.Dword(Key, "Mine", 1)).Settings);

        Assert.Equal("Policy A", setting.Policy.DisplayName);
        Assert.Equal(PolicyState.Enabled, setting.State);
        Assert.Equal(ResolutionConfidence.Exact, setting.Confidence);
    }

    [Fact]
    public void Recognises_a_disabled_policy()
    {
        var policy = Policy("A", "Mine");

        var setting = Assert.Single(
            Resolve([policy], RegistryPolEntry.Dword(Key, "Mine", 0)).Settings);

        Assert.Equal(PolicyState.Disabled, setting.State);
    }

    [Fact]
    public void Uses_the_declared_values_rather_than_assuming_one_and_zero()
    {
        // "Turn off multicast name resolution" writes 0 when enabled. Assuming 1
        // would report it as disabled — the exact inverse of the truth.
        var policy = Policy("A", "Mine",
            enabled: RegistryValue.Number(0),
            disabled: RegistryValue.Number(1));

        Assert.Equal(
            PolicyState.Enabled,
            Assert.Single(Resolve([policy], RegistryPolEntry.Dword(Key, "Mine", 0)).Settings).State);

        Assert.Equal(
            PolicyState.Disabled,
            Assert.Single(Resolve([policy], RegistryPolEntry.Dword(Key, "Mine", 1)).Settings).State);
    }

    [Fact]
    public void A_policy_with_no_value_of_its_own_is_recognised_from_its_elements()
    {
        var element = new PolicyElement
        {
            Id = "E",
            Kind = PolicyElementKind.Decimal,
            ValueName = "ElementValue",
            Label = "How many",
        };

        var setting = Assert.Single(
            Resolve([Policy("A", null, elements: [element])],
                RegistryPolEntry.Dword(Key, "ElementValue", 42)).Settings);

        Assert.Equal(PolicyState.Enabled, setting.State);
        Assert.Equal("How many", Assert.Single(setting.ElementValues).Label);
        Assert.Equal("42", Assert.Single(setting.ElementValues).Value);
    }

    [Fact]
    public void An_unexpected_value_is_flagged_rather_than_guessed_at()
    {
        // Present, but holding something the definition does not describe.
        var setting = Assert.Single(
            Resolve([Policy("A", "Mine")], RegistryPolEntry.Dword(Key, "Mine", 77)).Settings);

        Assert.Equal(ResolutionConfidence.Unexpected, setting.Confidence);
    }

    [Fact]
    public void Values_no_definition_claims_are_reported_not_dropped()
    {
        // Typically from an ADMX file this machine does not have. They are still
        // part of what the GPO does.
        var result = Resolve(
            [Policy("A", "Mine")],
            RegistryPolEntry.Dword(Key, "Mine", 1),
            RegistryPolEntry.Dword(@"Software\Somewhere\Else", "Mystery", 5));

        Assert.Single(result.Settings);

        var orphan = Assert.Single(result.Unrecognised);
        Assert.Equal("Mystery", orphan.ValueName);
    }

    [Fact]
    public void Only_policies_for_this_side_are_considered()
    {
        var userOnly = Policy("A", "Mine", policyClass: PolicyClass.User);

        var result = PolicyResolver.Resolve(
            [userOnly], [RegistryPolEntry.Dword(Key, "Mine", 1)], PolicyHive.Machine);

        Assert.Empty(result.Settings);
        Assert.Single(result.Unrecognised);
    }

    [Fact]
    public void A_policy_declared_for_both_sides_is_considered_on_either()
    {
        var both = Policy("A", "Mine", policyClass: PolicyClass.Both);

        Assert.Single(PolicyResolver.Resolve(
            [both], [RegistryPolEntry.Dword(Key, "Mine", 1)], PolicyHive.User).Settings);

        Assert.Single(PolicyResolver.Resolve(
            [both], [RegistryPolEntry.Dword(Key, "Mine", 1)], PolicyHive.Machine).Settings);
    }

    // --- Element rendering ----------------------------------------------------

    [Fact]
    public void An_enum_is_shown_by_its_name_not_its_number()
    {
        var element = new PolicyElement
        {
            Id = "E",
            Kind = PolicyElementKind.Enum,
            ValueName = "Choice",
            Label = "Pick one",
            Options =
            [
                new PolicyEnumOption("CD-ROM and removable media drives", RegistryValue.Number(181), []),
                new PolicyEnumOption("All drives", RegistryValue.Number(255), []),
            ],
        };

        var setting = Assert.Single(
            Resolve([Policy("A", null, elements: [element])],
                RegistryPolEntry.Dword(Key, "Choice", 255)).Settings);

        Assert.Equal("All drives", Assert.Single(setting.ElementValues).Value);
    }

    [Fact]
    public void An_enum_holding_an_unlisted_value_says_so()
    {
        var element = new PolicyElement
        {
            Id = "E",
            Kind = PolicyElementKind.Enum,
            ValueName = "Choice",
            Label = "Pick one",
            Options = [new PolicyEnumOption("Only choice", RegistryValue.Number(1), [])],
        };

        var setting = Assert.Single(
            Resolve([Policy("A", null, elements: [element])],
                RegistryPolEntry.Dword(Key, "Choice", 99)).Settings);

        Assert.Contains("not a listed choice", Assert.Single(setting.ElementValues).Value, StringComparison.Ordinal);
    }

    [Fact]
    public void A_checkbox_is_shown_as_yes_or_no()
    {
        var element = new PolicyElement
        {
            Id = "E",
            Kind = PolicyElementKind.Boolean,
            ValueName = "Ticked",
            Label = "Enable the thing",
        };

        var policy = Policy("A", null, elements: [element]);

        Assert.Equal("Yes",
            Assert.Single(Resolve([policy], RegistryPolEntry.Dword(Key, "Ticked", 1)).Settings)
                .ElementValues.Single().Value);

        Assert.Equal("No",
            Assert.Single(Resolve([policy], RegistryPolEntry.Dword(Key, "Ticked", 0)).Settings)
                .ElementValues.Single().Value);
    }

    [Fact]
    public void A_list_is_shown_as_its_items()
    {
        var element = new PolicyElement
        {
            Id = "E",
            Kind = PolicyElementKind.List,
            ValuePrefix = "Item",
            Label = "Servers",
        };

        var setting = Assert.Single(
            Resolve([Policy("A", null, elements: [element])],
                RegistryPolEntry.String(Key, "Item1", "alpha"),
                RegistryPolEntry.String(Key, "Item2", "beta")).Settings);

        Assert.Equal("alpha, beta", Assert.Single(setting.ElementValues).Value);
    }

    // --- Ambiguity ------------------------------------------------------------

    [Fact]
    public void The_policy_explaining_the_most_values_wins()
    {
        // A policy accounting for two values is a better explanation than one
        // accounting for a single shared value.
        var narrow = Policy("Narrow", "Shared");

        var wide = Policy("Wide", "Shared", elements:
        [
            new PolicyElement { Id = "E", Kind = PolicyElementKind.Decimal, ValueName = "Extra" },
        ]);

        var result = Resolve(
            [narrow, wide],
            RegistryPolEntry.Dword(Key, "Shared", 1),
            RegistryPolEntry.Dword(Key, "Extra", 5));

        Assert.Equal("Policy Wide", result.Settings[0].Policy.DisplayName);
        Assert.Empty(result.Unrecognised);
    }

    [Fact]
    public void Settings_are_listed_alphabetically()
    {
        var result = Resolve(
            [Policy("Zebra", "Z"), Policy("Alpha", "A")],
            RegistryPolEntry.Dword(Key, "Z", 1),
            RegistryPolEntry.Dword(Key, "A", 1));

        Assert.Equal(["Policy Alpha", "Policy Zebra"], result.Settings.Select(s => s.Policy.DisplayName));
    }

    [Fact]
    public void An_empty_gpo_resolves_to_nothing()
    {
        var result = Resolve([Policy("A", "Mine")]);

        Assert.Empty(result.Settings);
        Assert.Empty(result.Unrecognised);
    }

    // --- Against the real catalogue -------------------------------------------

    [SkippableFact]
    public void Recognises_real_settings_written_by_gpmc()
    {
        var storePath = PolicyDefinitionsLoader.LocalStorePath();

        Skip.IfNot(
            Directory.Exists(storePath) && Directory.EnumerateFiles(storePath, "*.admx").Any(),
            "No local policy store on this machine.");

        // The fixture GPMC produced for three real policies.
        var entries = RegistryPolFile.ReadFile(Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "gpmc-emitter-check.pol"));

        var catalog = new PolicyDefinitionsLoader().Load(storePath, isCentralStore: false);

        var result = PolicyResolver.Resolve(catalog.Policies, entries, PolicyHive.Machine);

        // Every value GPMC wrote is attributed to a policy.
        Assert.Empty(result.Unrecognised);

        Assert.Contains(result.Settings, s => s.Policy.Name == "Turn_Off_Multicast");
        Assert.Contains(result.Settings, s => s.Policy.Name == "Autorun");
        Assert.Contains(result.Settings, s => s.Policy.Name == "GroupPolicyRefreshRate");

        // The one that would read backwards if the declared enabledValue were ignored.
        Assert.Equal(
            PolicyState.Enabled,
            result.Settings.Single(s => s.Policy.Name == "Turn_Off_Multicast").State);

        // And the enum reads as the operator's own words.
        var autorun = result.Settings.Single(s => s.Policy.Name == "Autorun");
        Assert.Contains(autorun.ElementValues, v => v.Value == "All drives");
    }
}
