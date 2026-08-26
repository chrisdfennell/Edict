using Edict.Admx.Model;
using Edict.Policy;

namespace Edict.Policy.Tests;

public class PolicyValueEmitterTests
{
    private const string Key = @"Software\Policies\Edict\Test";

    private static PolicyDefinition Policy(
        string? valueName = "PolicyValue",
        RegistryValue? enabled = null,
        RegistryValue? disabled = null,
        IReadOnlyList<PolicyElement>? elements = null,
        IReadOnlyList<PolicyRegistryWrite>? enabledList = null,
        IReadOnlyList<PolicyRegistryWrite>? disabledList = null) => new()
        {
            Id = "Test.Policies:Sample",
            Name = "Sample",
            Namespace = "Test.Policies",
            DisplayName = "A sample setting",
            CategoryPath = "Test",
            Class = PolicyClass.Machine,
            RegistryKey = Key,
            ValueName = valueName,
            EnabledValue = enabled,
            DisabledValue = disabled,
            EnabledList = enabledList ?? [],
            DisabledList = disabledList ?? [],
            Elements = elements ?? [],
            SourceFile = "Test.admx",
        };

    private static PolicySelection Select(
        PolicyState state,
        params (string Id, string? Value)[] values) =>
        new("Test.Policies:Sample", state, PolicyHive.Machine,
            values.ToDictionary(v => v.Id, v => v.Value));

    private static PolicyElement Element(
        PolicyElementKind kind,
        string id = "E",
        string? valueName = "ElementValue",
        bool required = false) => new()
        {
            Id = id,
            Kind = kind,
            ValueName = valueName,
            Required = required,
            Label = "The element",
        };

    private static RegistryPolEntry Only(PolicyEmitResult result)
    {
        Assert.True(result.IsValid, string.Join("; ", result.Problems));
        return Assert.Single(result.Entries);
    }

    // --- The three states -----------------------------------------------------

    [Fact]
    public void Not_configured_writes_nothing_at_all()
    {
        // Absence is how a policy is left alone. Writing a zero would actively
        // configure it off, which is a different thing entirely.
        var result = PolicyValueEmitter.Emit(Policy(), Select(PolicyState.NotConfigured));

        Assert.Empty(result.Entries);
        Assert.True(result.IsValid);
    }

    [Fact]
    public void Enabled_defaults_to_a_dword_one()
    {
        var entry = Only(PolicyValueEmitter.Emit(Policy(), Select(PolicyState.Enabled)));

        Assert.Equal("PolicyValue", entry.ValueName);
        Assert.Equal(RegistryValueType.Dword, entry.Type);
        Assert.Equal(1u, entry.AsDword());
    }

    [Fact]
    public void Disabled_defaults_to_a_dword_zero()
    {
        var entry = Only(PolicyValueEmitter.Emit(Policy(), Select(PolicyState.Disabled)));

        Assert.Equal(0u, entry.AsDword());
    }

    [Fact]
    public void An_explicit_enabled_value_is_used_instead_of_the_default()
    {
        var policy = Policy(enabled: RegistryValue.Number(7), disabled: RegistryValue.Number(9));

        Assert.Equal(7u, Only(PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled))).AsDword());
        Assert.Equal(9u, Only(PolicyValueEmitter.Emit(policy, Select(PolicyState.Disabled))).AsDword());
    }

    [Fact]
    public void A_string_enabled_value_is_written_as_a_string()
    {
        var policy = Policy(enabled: RegistryValue.Text("on"));

        var entry = Only(PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled)));

        Assert.Equal(RegistryValueType.String, entry.Type);
        Assert.Equal("on", entry.AsString());
    }

    [Fact]
    public void A_delete_enabled_value_is_written_as_gpmc_writes_it()
    {
        var policy = Policy(enabled: RegistryValue.Delete());

        var entry = Only(PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled)));

        Assert.Equal(RegistryValueType.String, entry.Type);
        Assert.Equal([0x00, 0x00], entry.Data);
    }

    [Fact]
    public void Enabled_and_disabled_lists_are_written_with_their_state()
    {
        var policy = Policy(
            enabledList: [new PolicyRegistryWrite(null, "OnExtra", RegistryValue.Number(1))],
            disabledList: [new PolicyRegistryWrite(@"Other\Key", "OffExtra", RegistryValue.Delete())]);

        var enabled = PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled));
        Assert.Contains(enabled.Entries, e => e.ValueName == "OnExtra");
        Assert.DoesNotContain(enabled.Entries, e => e.ValueName == "OffExtra");

        var disabled = PolicyValueEmitter.Emit(policy, Select(PolicyState.Disabled));
        var extra = disabled.Entries.Single(e => e.ValueName == "OffExtra");
        Assert.Equal(@"Other\Key", extra.Key);
    }

    [Fact]
    public void Elements_are_written_only_when_the_policy_is_enabled()
    {
        // Elements configure the enabled state. Writing them alongside a disabled
        // policy would express something the operator did not ask for.
        var policy = Policy(elements: [Element(PolicyElementKind.Decimal)]);

        var disabled = PolicyValueEmitter.Emit(
            policy, Select(PolicyState.Disabled, ("E", "5")));

        Assert.DoesNotContain(disabled.Entries, e => e.ValueName == "ElementValue");
    }

    // --- Elements -------------------------------------------------------------

    [Theory]
    [InlineData("true", 1u)]
    [InlineData("false", 0u)]
    public void A_checkbox_defaults_to_one_and_zero(string value, uint expected)
    {
        var policy = Policy(valueName: null, elements: [Element(PolicyElementKind.Boolean)]);

        var entry = Only(PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled, ("E", value))));

        Assert.Equal(expected, entry.AsDword());
    }

    [Fact]
    public void A_checkbox_uses_its_declared_true_and_false_values()
    {
        var element = Element(PolicyElementKind.Boolean) with
        {
            TrueValue = RegistryValue.Number(42),
            FalseValue = RegistryValue.Delete(),
        };

        var policy = Policy(valueName: null, elements: [element]);

        Assert.Equal(
            42u,
            Only(PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled, ("E", "true")))).AsDword());

        var cleared = Only(PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled, ("E", "false"))));
        Assert.Equal([0x00, 0x00], cleared.Data);
    }

    [Fact]
    public void A_checkbox_writes_its_extra_values_too()
    {
        var element = Element(PolicyElementKind.Boolean) with
        {
            TrueList = [new PolicyRegistryWrite(null, "AlsoOn", RegistryValue.Number(1))],
        };

        var result = PolicyValueEmitter.Emit(
            Policy(valueName: null, elements: [element]),
            Select(PolicyState.Enabled, ("E", "true")));

        Assert.Contains(result.Entries, e => e.ValueName == "AlsoOn");
    }

    [Fact]
    public void A_number_is_written_as_a_dword()
    {
        var policy = Policy(valueName: null, elements: [Element(PolicyElementKind.Decimal)]);

        var entry = Only(PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled, ("E", "1234"))));

        Assert.Equal(RegistryValueType.Dword, entry.Type);
        Assert.Equal(1234u, entry.AsDword());
    }

    [Fact]
    public void A_number_marked_store_as_text_is_written_as_a_string()
    {
        var element = Element(PolicyElementKind.Decimal) with { StoreAsText = true };
        var policy = Policy(valueName: null, elements: [element]);

        var entry = Only(PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled, ("E", "1234"))));

        Assert.Equal(RegistryValueType.String, entry.Type);
        Assert.Equal("1234", entry.AsString());
    }

    [Fact]
    public void A_large_number_is_written_as_a_qword()
    {
        var policy = Policy(valueName: null, elements: [Element(PolicyElementKind.LongDecimal)]);

        var entry = Only(PolicyValueEmitter.Emit(
            policy, Select(PolicyState.Enabled, ("E", "5000000000"))));

        Assert.Equal(RegistryValueType.QWord, entry.Type);
        Assert.Equal(5_000_000_000ul, entry.AsQWord());
    }

    [Theory]
    [InlineData("0", "at least 1")]
    [InlineData("500", "at most 99")]
    [InlineData("not a number", "whole number")]
    public void A_number_outside_its_range_is_refused(string value, string expected)
    {
        var element = Element(PolicyElementKind.Decimal) with { MinValue = 1, MaxValue = 99 };
        var policy = Policy(valueName: null, elements: [element]);

        var result = PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled, ("E", value)));

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains(expected, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Text_is_written_as_a_string()
    {
        var policy = Policy(valueName: null, elements: [Element(PolicyElementKind.Text)]);

        var entry = Only(PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled, ("E", "hello"))));

        Assert.Equal(RegistryValueType.String, entry.Type);
        Assert.Equal("hello", entry.AsString());
    }

    [Fact]
    public void Expandable_text_is_written_as_an_expandable_string()
    {
        var element = Element(PolicyElementKind.Text) with { Expandable = true };
        var policy = Policy(valueName: null, elements: [element]);

        var entry = Only(PolicyValueEmitter.Emit(
            policy, Select(PolicyState.Enabled, ("E", @"%SystemRoot%\x"))));

        Assert.Equal(RegistryValueType.ExpandString, entry.Type);
    }

    [Fact]
    public void Text_longer_than_its_limit_is_refused()
    {
        var element = Element(PolicyElementKind.Text) with { MaxLength = 4 };
        var policy = Policy(valueName: null, elements: [element]);

        var result = PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled, ("E", "far too long")));

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("4 characters", StringComparison.Ordinal));
    }

    [Fact]
    public void Multiple_lines_become_a_multi_string()
    {
        var policy = Policy(valueName: null, elements: [Element(PolicyElementKind.MultiText)]);

        var entry = Only(PolicyValueEmitter.Emit(
            policy, Select(PolicyState.Enabled, ("E", "one\r\ntwo\r\nthree"))));

        Assert.Equal(RegistryValueType.MultiString, entry.Type);
        Assert.Equal(["one", "two", "three"], entry.AsMultiString());
    }

    // --- Enums ----------------------------------------------------------------

    private static PolicyElement EnumElement() => Element(PolicyElementKind.Enum) with
    {
        Options =
        [
            new PolicyEnumOption("First", RegistryValue.Number(10), []),
            new PolicyEnumOption("Second", RegistryValue.Number(20),
                [new PolicyRegistryWrite(@"Other\Key", "AlsoSet", RegistryValue.Delete())]),
        ],
    };

    [Fact]
    public void An_enum_writes_the_chosen_options_value()
    {
        var policy = Policy(valueName: null, elements: [EnumElement()]);

        var result = PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled, ("E", "0")));

        Assert.True(result.IsValid);
        Assert.Equal(10u, result.Entries.Single().AsDword());
    }

    [Fact]
    public void An_enum_choice_writes_its_extra_values()
    {
        // Windows Media Player's proxy choices do this. Omitting them configures
        // part of the setting while looking complete.
        var policy = Policy(valueName: null, elements: [EnumElement()]);

        var result = PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled, ("E", "1")));

        Assert.Equal(2, result.Entries.Count);

        var extra = result.Entries.Single(e => e.ValueName == "AlsoSet");
        Assert.Equal(@"Other\Key", extra.Key);
        Assert.Equal([0x00, 0x00], extra.Data);
    }

    [Theory]
    [InlineData("9")]
    [InlineData("-1")]
    [InlineData("First")]
    public void An_enum_choice_that_does_not_exist_is_refused(string value)
    {
        var policy = Policy(valueName: null, elements: [EnumElement()]);

        var result = PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled, ("E", value)));

        Assert.False(result.IsValid);
        Assert.Empty(result.Entries);
    }

    // --- Lists ----------------------------------------------------------------

    [Fact]
    public void A_list_writes_prefixed_numbered_values()
    {
        var element = Element(PolicyElementKind.List, valueName: null) with { ValuePrefix = "Item" };
        var policy = Policy(valueName: null, elements: [element]);

        var result = PolicyValueEmitter.Emit(
            policy, Select(PolicyState.Enabled, ("E", "alpha\nbeta")));

        Assert.True(result.IsValid);
        Assert.Equal(["Item1", "Item2"], result.Entries.Select(e => e.ValueName));
        Assert.Equal(["alpha", "beta"], result.Entries.Select(e => e.AsString()));
    }

    [Fact]
    public void An_explicit_value_list_takes_name_and_value_from_each_line()
    {
        var element = Element(PolicyElementKind.List, valueName: null) with { ExplicitValue = true };
        var policy = Policy(valueName: null, elements: [element]);

        var result = PolicyValueEmitter.Emit(
            policy, Select(PolicyState.Enabled, ("E", "Name=Value\nOther = Second")));

        Assert.True(result.IsValid);
        Assert.Equal(["Name", "Other"], result.Entries.Select(e => e.ValueName));
        Assert.Equal(["Value", "Second"], result.Entries.Select(e => e.AsString()));
    }

    [Fact]
    public void An_explicit_list_line_with_no_name_is_refused()
    {
        var element = Element(PolicyElementKind.List, valueName: null) with { ExplicitValue = true };
        var policy = Policy(valueName: null, elements: [element]);

        var result = PolicyValueEmitter.Emit(
            policy, Select(PolicyState.Enabled, ("E", "=orphan")));

        Assert.False(result.IsValid);
    }

    // --- Required and missing values ------------------------------------------

    [Fact]
    public void A_required_element_with_no_value_is_refused()
    {
        var policy = Policy(elements: [Element(PolicyElementKind.Text, required: true)]);

        var result = PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled));

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("required", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void An_optional_element_with_no_value_is_simply_omitted()
    {
        var policy = Policy(elements: [Element(PolicyElementKind.Text)]);

        var result = PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled));

        Assert.True(result.IsValid);
        Assert.Equal("PolicyValue", Assert.Single(result.Entries).ValueName);
    }

    [Fact]
    public void A_policy_that_would_write_nothing_is_refused()
    {
        // It would appear configured in the UI and do nothing on a client.
        var policy = Policy(valueName: null);

        var result = PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled));

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("no effect", StringComparison.OrdinalIgnoreCase));
    }

    // --- Emitting a whole set -------------------------------------------------

    [Fact]
    public void Emitting_a_set_combines_every_selection()
    {
        var first = Policy() with { Id = "A", ValueName = "First" };
        var second = Policy() with { Id = "B", ValueName = "Second" };

        var catalog = new Dictionary<string, PolicyDefinition> { ["A"] = first, ["B"] = second };

        var result = PolicyValueEmitter.EmitAll(catalog,
        [
            new PolicySelection("A", PolicyState.Enabled, PolicyHive.Machine, new Dictionary<string, string?>()),
            new PolicySelection("B", PolicyState.Disabled, PolicyHive.Machine, new Dictionary<string, string?>()),
        ]);

        Assert.True(result.IsValid);
        Assert.Equal(["First", "Second"], result.Entries.Select(e => e.ValueName));
    }

    [Fact]
    public void Not_configured_selections_contribute_nothing_to_a_set()
    {
        var catalog = new Dictionary<string, PolicyDefinition> { ["A"] = Policy() with { Id = "A" } };

        var result = PolicyValueEmitter.EmitAll(catalog,
            [PolicySelection.NotConfigured("A", PolicyHive.Machine)]);

        Assert.Empty(result.Entries);
    }

    [Fact]
    public void A_selection_for_a_policy_no_longer_in_the_catalog_is_reported()
    {
        var result = PolicyValueEmitter.EmitAll(
            new Dictionary<string, PolicyDefinition>(),
            [new PolicySelection("Gone", PolicyState.Enabled, PolicyHive.Machine, new Dictionary<string, string?>())]);

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("refresh the catalog", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Two_settings_that_disagree_about_one_value_are_reported()
    {
        // Silently letting the last one win would produce a GPO that does not match
        // what either setting claims.
        var first = Policy(enabled: RegistryValue.Number(1)) with { Id = "A" };
        var second = Policy(enabled: RegistryValue.Number(2)) with { Id = "B" };

        var catalog = new Dictionary<string, PolicyDefinition> { ["A"] = first, ["B"] = second };

        var result = PolicyValueEmitter.EmitAll(catalog,
        [
            new PolicySelection("A", PolicyState.Enabled, PolicyHive.Machine, new Dictionary<string, string?>()),
            new PolicySelection("B", PolicyState.Enabled, PolicyHive.Machine, new Dictionary<string, string?>()),
        ]);

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("disagree", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Two_settings_writing_the_same_value_identically_are_not_a_conflict()
    {
        var first = Policy(enabled: RegistryValue.Number(1)) with { Id = "A" };
        var second = Policy(enabled: RegistryValue.Number(1)) with { Id = "B" };

        var catalog = new Dictionary<string, PolicyDefinition> { ["A"] = first, ["B"] = second };

        var result = PolicyValueEmitter.EmitAll(catalog,
        [
            new PolicySelection("A", PolicyState.Enabled, PolicyHive.Machine, new Dictionary<string, string?>()),
            new PolicySelection("B", PolicyState.Enabled, PolicyHive.Machine, new Dictionary<string, string?>()),
        ]);

        Assert.True(result.IsValid, string.Join("; ", result.Problems));
    }

    // --- A policy that writes the same value twice ---------------------------
    //
    // Some real policies declare a valueName of their own and an element that
    // writes to the same name: "Join Microsoft MAPS" and "Configure detection for
    // potentially unwanted applications" are both like this. The element's value is
    // the one the client ends up with.

    [Fact]
    public void An_element_writing_the_policys_own_value_name_wins()
    {
        var policy = Policy(
            valueName: "Level",
            elements:
            [
                new PolicyElement
                {
                    Id = "E",
                    Kind = PolicyElementKind.Enum,
                    ValueName = "Level",
                    Options =
                    [
                        new PolicyEnumOption("Off", RegistryValue.Number(0), []),
                        new PolicyEnumOption("Basic", RegistryValue.Number(1), []),
                        new PolicyEnumOption("Advanced", RegistryValue.Number(2), []),
                    ],
                },
            ]);

        var result = PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled, ("E", "2")));

        Assert.Empty(result.Problems);

        // One entry, not two. Before this was fixed the policy's enabled value (1)
        // and the element's value (2) were both emitted, and the change set refused
        // to plan because two settings appeared to disagree.
        var entry = Assert.Single(result.Entries);

        Assert.Equal("Level", entry.ValueName);
        Assert.Equal(2u, BitConverter.ToUInt32(entry.Data));
    }

    [Fact]
    public void The_option_that_matches_the_enabled_value_still_writes_once()
    {
        var policy = Policy(
            valueName: "Level",
            elements:
            [
                new PolicyElement
                {
                    Id = "E",
                    Kind = PolicyElementKind.Enum,
                    ValueName = "Level",
                    Options =
                    [
                        new PolicyEnumOption("Off", RegistryValue.Number(0), []),
                        new PolicyEnumOption("Basic", RegistryValue.Number(1), []),
                    ],
                },
            ]);

        var result = PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled, ("E", "1")));

        Assert.Empty(result.Problems);
        Assert.Single(result.Entries);
    }

    [Fact]
    public void Values_a_policy_writes_only_once_are_left_alone()
    {
        // The collapse must not disturb the ordinary case.
        var policy = Policy(
            valueName: "Configured",
            elements: [Element(PolicyElementKind.Decimal, valueName: "Seconds")]);

        var result = PolicyValueEmitter.Emit(policy, Select(PolicyState.Enabled, ("E", "900")));

        Assert.Empty(result.Problems);
        Assert.Equal(["Configured", "Seconds"], result.Entries.Select(e => e.ValueName));
    }

    [Fact]
    public void Two_different_policies_writing_the_same_value_is_still_a_conflict()
    {
        // Collapsing is confined to one policy's own output. Two policies
        // disagreeing is a real conflict for the operator to resolve.
        var first = Policy(valueName: "Shared");

        var second = new PolicyDefinition
        {
            Id = "Test.Policies:Other",
            Name = "Other",
            Namespace = "Test.Policies",
            DisplayName = "Another setting",
            CategoryPath = "Test",
            Class = PolicyClass.Machine,
            RegistryKey = Key,
            ValueName = "Shared",
            EnabledValue = RegistryValue.Number(7),
            EnabledList = [],
            DisabledList = [],
            Elements = [],
            SourceFile = "Test.admx",
        };

        var catalog = new Dictionary<string, PolicyDefinition>
        {
            [first.Id] = first,
            [second.Id] = second,
        };

        var result = PolicyValueEmitter.EmitAll(
            catalog,
            [
                new PolicySelection(first.Id, PolicyState.Enabled, PolicyHive.Machine, new Dictionary<string, string?>()),
                new PolicySelection(second.Id, PolicyState.Enabled, PolicyHive.Machine, new Dictionary<string, string?>()),
            ]);

        Assert.Contains(result.Problems, p => p.Contains("disagree"));
    }
}
