using Edict.Admx.Model;
using Edict.Policy;

namespace Edict.Policy.Tests;

/// <summary>
/// Answering "which GPO sets this?" wrongly is worse than not answering. These
/// pin the two ways it could mislead: missing a real disagreement, and inventing
/// one that is not there.
/// </summary>
public class SettingsAnalysisTests
{
    private const string Key = @"Software\Policies\Edict";

    private static readonly Guid First = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Second = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Third = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static PolicyDefinition Policy(string id, string displayName) => new()
    {
        Id = id,
        Name = id,
        Namespace = "Test",
        DisplayName = displayName,
        CategoryPath = "Test",
        Class = PolicyClass.Machine,
        RegistryKey = Key,
        ValueName = "Value",
        EnabledList = [],
        DisabledList = [],
        Elements = [],
        SourceFile = "Test.admx",
    };

    private static ResolvedSetting Setting(
        PolicyDefinition policy,
        uint value,
        PolicyHive hive = PolicyHive.Machine,
        string? valueName = null) =>
        new(
            policy,
            PolicyState.Enabled,
            hive,
            [RegistryPolEntry.Dword(Key, valueName ?? "Value", value)],
            [],
            ResolutionConfidence.Exact);

    private static GpoSettingsSnapshot Snapshot(
        Guid id,
        string name,
        params ResolvedSetting[] settings) =>
        new(id, name, settings, []);

    // --- Disagreements --------------------------------------------------------

    [Fact]
    public void Two_gpos_setting_the_same_value_differently_is_a_conflict()
    {
        var policy = Policy("A", "A setting");

        var conflicts = SettingsAnalysis.Conflicts(
        [
            Snapshot(First, "Baseline", Setting(policy, 1)),
            Snapshot(Second, "Override", Setting(policy, 2)),
        ]);

        var conflict = Assert.Single(conflicts);

        Assert.Equal("Value", conflict.ValueName);
        Assert.Equal(PolicyHive.Machine, conflict.Hive);
        Assert.Equal(["Baseline", "Override"], conflict.Values.Select(v => v.GpoDisplayName));
    }

    [Fact]
    public void Two_gpos_agreeing_is_not_a_conflict()
    {
        // Redundant, not dangerous. Reporting it would bury the ones that matter.
        var policy = Policy("A", "A setting");

        Assert.Empty(SettingsAnalysis.Conflicts(
        [
            Snapshot(First, "Baseline", Setting(policy, 1)),
            Snapshot(Second, "Also", Setting(policy, 1)),
        ]));
    }

    [Fact]
    public void One_gpo_setting_a_value_twice_is_not_a_conflict()
    {
        // A single GPO cannot disagree with itself: only one value reaches the
        // client either way.
        var policy = Policy("A", "A setting");

        Assert.Empty(SettingsAnalysis.Conflicts(
        [
            new GpoSettingsSnapshot(
                First,
                "Only",
                [Setting(policy, 1), Setting(Policy("B", "Another"), 2)],
                []),
        ]));
    }

    [Fact]
    public void Different_policies_writing_the_same_value_still_conflict()
    {
        // The case comparing policies would miss entirely, and the nastiest one to
        // diagnose by hand.
        var conflicts = SettingsAnalysis.Conflicts(
        [
            Snapshot(First, "Baseline", Setting(Policy("A", "One way"), 1)),
            Snapshot(Second, "Other", Setting(Policy("B", "Another way"), 2)),
        ]);

        var conflict = Assert.Single(conflicts);

        Assert.Contains("One way", conflict.Describe());
        Assert.Contains("Another way", conflict.Describe());
    }

    [Fact]
    public void The_same_value_name_in_different_hives_is_not_a_conflict()
    {
        // Machine and user settings are written to different files and applied to
        // different things.
        var policy = Policy("A", "A setting");

        Assert.Empty(SettingsAnalysis.Conflicts(
        [
            Snapshot(First, "Computer", Setting(policy, 1)),
            Snapshot(Second, "User", Setting(policy, 2, PolicyHive.User)),
        ]));
    }

    [Fact]
    public void A_value_no_definition_claims_can_still_conflict()
    {
        // It takes effect whether or not Edict can name it.
        var conflicts = SettingsAnalysis.Conflicts(
        [
            Snapshot(First, "Named", Setting(Policy("A", "A setting"), 1)),
            new GpoSettingsSnapshot(Second, "Unknown", [], [RegistryPolEntry.Dword(Key, "Value", 9)]),
        ]);

        var conflict = Assert.Single(conflicts);

        Assert.Contains(conflict.Values, v => v.PolicyDisplayName is null && v.GpoDisplayName == "Unknown");
    }

    [Fact]
    public void Three_gpos_disagreeing_are_all_listed()
    {
        var policy = Policy("A", "A setting");

        var conflict = Assert.Single(SettingsAnalysis.Conflicts(
        [
            Snapshot(First, "One", Setting(policy, 1)),
            Snapshot(Second, "Two", Setting(policy, 2)),
            Snapshot(Third, "Three", Setting(policy, 3)),
        ]));

        Assert.Equal(3, conflict.Values.Count);
    }

    [Fact]
    public void Values_only_one_gpo_sets_are_left_out()
    {
        var conflicts = SettingsAnalysis.Conflicts(
        [
            Snapshot(First, "One", Setting(Policy("A", "A"), 1, valueName: "Alone")),
            Snapshot(Second, "Two", Setting(Policy("B", "B"), 2, valueName: "AlsoAlone")),
        ]);

        Assert.Empty(conflicts);
    }

    // --- Set in more than one place -------------------------------------------

    [Fact]
    public void A_setting_in_two_gpos_is_reported_even_when_they_agree()
    {
        var policy = Policy("A", "A setting");

        var duplicate = Assert.Single(SettingsAnalysis.Duplicated(
        [
            Snapshot(First, "Baseline", Setting(policy, 1)),
            Snapshot(Second, "Also", Setting(policy, 1)),
        ]));

        Assert.Equal("A setting", duplicate.PolicyDisplayName);
        Assert.Equal(2, duplicate.Uses.Count);
    }

    [Fact]
    public void A_setting_in_one_gpo_is_not_duplicated()
    {
        Assert.Empty(SettingsAnalysis.Duplicated(
        [
            Snapshot(First, "Only", Setting(Policy("A", "A setting"), 1)),
        ]));
    }

    // --- Which GPO sets this --------------------------------------------------

    [Fact]
    public void Finds_every_gpo_that_configures_a_policy()
    {
        var policy = Policy("A", "A setting");
        var other = Policy("B", "Another");

        var uses = SettingsAnalysis.WhereConfigured(
            [
                Snapshot(First, "Zulu", Setting(policy, 1)),
                Snapshot(Second, "Alpha", Setting(policy, 2)),
                Snapshot(Third, "Irrelevant", Setting(other, 3)),
            ],
            "A");

        Assert.Equal(["Alpha", "Zulu"], uses.Select(u => u.GpoDisplayName));
    }

    [Fact]
    public void Finding_by_policy_id_ignores_case()
    {
        var uses = SettingsAnalysis.WhereConfigured(
            [Snapshot(First, "One", Setting(Policy("Test.Policies:Thing", "Thing"), 1))],
            "test.policies:thing");

        Assert.Single(uses);
    }

    [Fact]
    public void Nothing_configured_returns_nothing_rather_than_failing()
    {
        Assert.Empty(SettingsAnalysis.WhereConfigured([], "A"));
        Assert.Empty(SettingsAnalysis.Conflicts([]));
        Assert.Empty(SettingsAnalysis.Duplicated([]));
        Assert.Empty(SettingsAnalysis.AllUses([]));
    }
}
