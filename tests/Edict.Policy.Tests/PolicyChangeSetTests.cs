using Edict.Admx.Model;
using Edict.Policy;

namespace Edict.Policy.Tests;

/// <summary>
/// Composing a change set is where a mistake destroys settings. An import replaces
/// a GPO wholesale, so what these produce is the GPO's entire contents — anything
/// wrongly dropped here is gone.
/// </summary>
public class PolicyChangeSetTests
{
    private const string Key = @"Software\Policies\Edict";

    private static PolicyDefinition Policy(
        string id,
        string? valueName,
        IReadOnlyList<PolicyElement>? elements = null,
        IReadOnlyList<PolicyRegistryWrite>? enabledList = null) => new()
        {
            Id = id,
            Name = id,
            Namespace = "Test",
            DisplayName = $"Policy {id}",
            CategoryPath = "Test",
            Class = PolicyClass.Machine,
            RegistryKey = Key,
            ValueName = valueName,
            EnabledList = enabledList ?? [],
            Elements = elements ?? [],
            SourceFile = "Test.admx",
        };

    private static PolicySelection Enabled(string id, params (string, string?)[] values) =>
        new(id, PolicyState.Enabled, PolicyHive.Machine, values.ToDictionary(v => v.Item1, v => v.Item2));

    private static RegistryPolEntry Existing(string valueName, uint value = 1) =>
        RegistryPolEntry.Dword(Key, valueName, value);

    private static Dictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>> Current(
        params RegistryPolEntry[] machine) =>
        new() { [PolicyHive.Machine] = machine };

    // --- Ownership ------------------------------------------------------------

    [Fact]
    public void A_policy_owns_its_own_value()
    {
        var ownership = PolicyOwnershipReader.For(Policy("A", "Mine"));

        Assert.True(ownership.Owns(Existing("Mine")));
        Assert.False(ownership.Owns(Existing("SomeoneElses")));
    }

    [Fact]
    public void A_policy_owns_what_its_elements_write()
    {
        var element = new PolicyElement
        {
            Id = "E",
            Kind = PolicyElementKind.Decimal,
            ValueName = "ElementValue",
        };

        var ownership = PolicyOwnershipReader.For(Policy("A", "Mine", [element]));

        Assert.True(ownership.Owns(Existing("ElementValue")));
    }

    [Fact]
    public void A_policy_owns_values_only_one_of_its_states_writes()
    {
        // Switching from Enabled to Disabled has to clear what the enabled state
        // wrote, so ownership is the union across states rather than the current one.
        var policy = Policy("A", "Mine",
            enabledList: [new PolicyRegistryWrite(null, "OnlyWhenEnabled", RegistryValue.Number(1))]);

        Assert.True(PolicyOwnershipReader.For(policy).Owns(Existing("OnlyWhenEnabled")));
    }

    [Fact]
    public void A_policy_owns_the_extra_values_of_every_enum_choice()
    {
        var element = new PolicyElement
        {
            Id = "E",
            Kind = PolicyElementKind.Enum,
            ValueName = "Choice",
            Options =
            [
                new PolicyEnumOption("One", RegistryValue.Number(1), []),
                new PolicyEnumOption("Two", RegistryValue.Number(2),
                    [new PolicyRegistryWrite(null, "SideEffect", RegistryValue.Number(1))]),
            ],
        };

        var ownership = PolicyOwnershipReader.For(Policy("A", null, [element]));

        // Even though the operator may pick option one, option two's value is still
        // this policy's to clear.
        Assert.True(ownership.Owns(Existing("SideEffect")));
    }

    [Fact]
    public void A_list_element_owns_every_value_with_its_prefix()
    {
        // A list writes prefix1, prefix2, ... with no fixed bound, so ownership
        // cannot be a fixed set.
        var element = new PolicyElement
        {
            Id = "E",
            Kind = PolicyElementKind.List,
            ValuePrefix = "Item",
        };

        var ownership = PolicyOwnershipReader.For(Policy("A", null, [element]));

        Assert.True(ownership.Owns(Existing("Item1")));
        Assert.True(ownership.Owns(Existing("Item47")));
        Assert.False(ownership.Owns(Existing("Unrelated")));
    }

    [Fact]
    public void Ownership_ignores_case_as_the_registry_does()
    {
        var ownership = PolicyOwnershipReader.For(Policy("A", "Mine"));

        Assert.True(ownership.Owns(RegistryPolEntry.Dword(Key.ToUpperInvariant(), "MINE", 1)));
    }

    // --- Planning -------------------------------------------------------------

    [Fact]
    public void Settings_belonging_to_other_policies_are_left_alone()
    {
        // The whole point: editing one setting in a busy GPO must not disturb
        // anything else in it.
        var set = new PolicyChangeSet();
        set.Stage(Policy("A", "Mine"), Enabled("A"));

        var plan = set.Plan(Current(Existing("Mine", 0), Existing("SomebodyElse", 5)));

        Assert.True(plan.IsValid);

        var entries = plan.Desired[PolicyHive.Machine];
        Assert.Contains(entries, e => e.ValueName == "SomebodyElse" && e.AsDword() == 5);
        Assert.Contains(entries, e => e.ValueName == "Mine" && e.AsDword() == 1);
    }

    [Fact]
    public void Setting_a_policy_to_not_configured_removes_its_values()
    {
        var set = new PolicyChangeSet();
        set.Stage(Policy("A", "Mine"), PolicySelection.NotConfigured("A", PolicyHive.Machine));

        var plan = set.Plan(Current(Existing("Mine"), Existing("Other")));

        var entries = plan.Desired[PolicyHive.Machine];
        Assert.DoesNotContain(entries, e => e.ValueName == "Mine");
        Assert.Contains(entries, e => e.ValueName == "Other");
    }

    [Fact]
    public void Stale_values_from_a_previous_state_are_cleared()
    {
        // The GPO has a value only the enabled state writes. Moving to Disabled
        // must remove it, or the client keeps applying it.
        var policy = Policy("A", "Mine",
            enabledList: [new PolicyRegistryWrite(null, "OnlyWhenEnabled", RegistryValue.Number(1))]);

        var set = new PolicyChangeSet();
        set.Stage(policy, new PolicySelection("A", PolicyState.Disabled, PolicyHive.Machine,
            new Dictionary<string, string?>()));

        var plan = set.Plan(Current(Existing("Mine", 1), Existing("OnlyWhenEnabled", 1)));

        var entries = plan.Desired[PolicyHive.Machine];
        Assert.DoesNotContain(entries, e => e.ValueName == "OnlyWhenEnabled");
        Assert.Equal(0u, entries.Single(e => e.ValueName == "Mine").AsDword());
    }

    [Fact]
    public void A_hive_with_nothing_staged_is_omitted_rather_than_emptied()
    {
        // An omitted hive means "leave it alone". Including it empty would delete
        // every user setting in the GPO.
        var set = new PolicyChangeSet();
        set.Stage(Policy("A", "Mine"), Enabled("A"));

        var plan = set.Plan(new Dictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>>
        {
            [PolicyHive.Machine] = [Existing("Mine")],
            [PolicyHive.User] = [Existing("UserSetting")],
        });

        Assert.True(plan.Desired.ContainsKey(PolicyHive.Machine));
        Assert.False(plan.Desired.ContainsKey(PolicyHive.User));
    }

    [Fact]
    public void Staging_against_an_empty_gpo_produces_only_the_staged_values()
    {
        var set = new PolicyChangeSet();
        set.Stage(Policy("A", "Mine"), Enabled("A"));

        var plan = set.Plan(new Dictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>>());

        Assert.Equal(["Mine"], plan.Desired[PolicyHive.Machine].Select(e => e.ValueName));
    }

    [Fact]
    public void Two_staged_settings_that_disagree_are_reported()
    {
        var first = Policy("A", "Shared") with { EnabledValue = RegistryValue.Number(1) };
        var second = Policy("B", "Shared") with { EnabledValue = RegistryValue.Number(2) };

        var set = new PolicyChangeSet();
        set.Stage(first, Enabled("A"));
        set.Stage(second, Enabled("B"));

        var plan = set.Plan(Current());

        Assert.False(plan.IsValid);
        Assert.Contains(plan.Problems, p => p.Contains("disagree", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_problem_in_a_staged_setting_names_the_setting()
    {
        var element = new PolicyElement
        {
            Id = "E",
            Kind = PolicyElementKind.Decimal,
            ValueName = "Number",
            Required = true,
            Label = "How many",
        };

        var set = new PolicyChangeSet();
        set.Stage(Policy("A", "Mine", [element]), Enabled("A"));

        var plan = set.Plan(Current());

        Assert.False(plan.IsValid);
        Assert.Contains(plan.Problems, p => p.StartsWith("Policy A:", StringComparison.Ordinal));
    }

    // --- Staging ---------------------------------------------------------------

    [Fact]
    public void Staging_the_same_policy_twice_replaces_the_earlier_choice()
    {
        var policy = Policy("A", "Mine");
        var set = new PolicyChangeSet();

        set.Stage(policy, Enabled("A"));
        set.Stage(policy, PolicySelection.NotConfigured("A", PolicyHive.Machine));

        Assert.Equal(1, set.Count);
        Assert.Equal(PolicyState.NotConfigured, set.Get("A")!.Value.Selection.State);
    }

    [Fact]
    public void Unstaging_removes_a_setting_from_the_change_set()
    {
        var set = new PolicyChangeSet();
        set.Stage(Policy("A", "Mine"), Enabled("A"));

        Assert.True(set.Unstage("A"));
        Assert.True(set.IsEmpty);
        Assert.False(set.Unstage("A"));
    }

    [Fact]
    public void An_empty_change_set_plans_no_changes_at_all()
    {
        var plan = new PolicyChangeSet().Plan(Current(Existing("Untouched")));

        Assert.True(plan.IsValid);
        Assert.Empty(plan.Desired);
    }

    // --- A policy staged for both hives ---------------------------------------
    //
    // A policy whose class is Both is genuinely two settings. "Always install with
    // elevated privileges" is the example that matters: it is the computer half and
    // the user half together that create the privilege escalation, so turning off
    // only one leaves it open.

    [Fact]
    public void The_same_policy_can_be_staged_for_both_hives()
    {
        var policy = Policy("A", "AlwaysInstallElevated");

        var changeSet = new PolicyChangeSet();
        changeSet.Stage(policy, new PolicySelection("A", PolicyState.Disabled, PolicyHive.Machine, new Dictionary<string, string?>()));
        changeSet.Stage(policy, new PolicySelection("A", PolicyState.Disabled, PolicyHive.User, new Dictionary<string, string?>()));

        // Keyed by policy id alone, the second staging silently replaced the first
        // and only one half was ever written.
        Assert.Equal(2, changeSet.Count);

        var plan = changeSet.Plan(new Dictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>>
        {
            [PolicyHive.Machine] = [],
            [PolicyHive.User] = [],
        });

        Assert.Empty(plan.Problems);
        Assert.Single(plan.Desired[PolicyHive.Machine]);
        Assert.Single(plan.Desired[PolicyHive.User]);
    }

    [Fact]
    public void Staging_the_same_policy_and_hive_twice_replaces_it()
    {
        var policy = Policy("A", "Mine");

        var changeSet = new PolicyChangeSet();
        changeSet.Stage(policy, Enabled("A"));
        changeSet.Stage(policy, new PolicySelection("A", PolicyState.Disabled, PolicyHive.Machine, new Dictionary<string, string?>()));

        Assert.Equal(1, changeSet.Count);
        Assert.Equal(PolicyState.Disabled, changeSet.Get("A", PolicyHive.Machine)!.Value.Selection.State);
    }

    [Fact]
    public void Unstaging_by_hive_leaves_the_other_half()
    {
        var policy = Policy("A", "Mine");

        var changeSet = new PolicyChangeSet();
        changeSet.Stage(policy, Enabled("A"));
        changeSet.Stage(policy, new PolicySelection("A", PolicyState.Enabled, PolicyHive.User, new Dictionary<string, string?>()));

        Assert.True(changeSet.Unstage("A", PolicyHive.Machine));

        Assert.False(changeSet.Contains("A", PolicyHive.Machine));
        Assert.True(changeSet.Contains("A", PolicyHive.User));
        Assert.True(changeSet.Contains("A"));
    }

    [Fact]
    public void Unstaging_without_a_hive_removes_both()
    {
        var policy = Policy("A", "Mine");

        var changeSet = new PolicyChangeSet();
        changeSet.Stage(policy, Enabled("A"));
        changeSet.Stage(policy, new PolicySelection("A", PolicyState.Enabled, PolicyHive.User, new Dictionary<string, string?>()));

        Assert.True(changeSet.Unstage("A"));
        Assert.False(changeSet.Contains("A"));
        Assert.True(changeSet.IsEmpty);
    }

    [Fact]
    public void A_policy_staged_for_one_hive_leaves_the_other_untouched()
    {
        // The user half of the GPO is not mentioned, so it must be left exactly as
        // it is rather than emptied.
        var policy = Policy("A", "Mine");

        var changeSet = new PolicyChangeSet();
        changeSet.Stage(policy, Enabled("A"));

        var plan = changeSet.Plan(new Dictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>>
        {
            [PolicyHive.Machine] = [],
            [PolicyHive.User] = [Existing("SomethingElse")],
        });

        Assert.False(plan.Desired.ContainsKey(PolicyHive.User));
    }
}
