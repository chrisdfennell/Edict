using Edict.Policy;

namespace Edict.Policy.Tests;

public class RegistryPolDiffTests
{
    private const string Key = @"Software\Policies\Edict";

    private static RegistryPolEntry Dword(string name, uint value) =>
        RegistryPolEntry.Dword(Key, name, value);

    [Fact]
    public void Two_identical_sets_have_no_changes()
    {
        RegistryPolEntry[] entries = [Dword("A", 1), Dword("B", 2)];

        Assert.Empty(RegistryPolDiff.Compare(entries, entries));
        Assert.True(RegistryPolDiff.AreEquivalent(entries, entries));
    }

    [Fact]
    public void Order_does_not_matter()
    {
        // The same settings written in a different order configure the same thing.
        // Reporting that as a change would make every preview noise.
        Assert.True(RegistryPolDiff.AreEquivalent(
            [Dword("A", 1), Dword("B", 2)],
            [Dword("B", 2), Dword("A", 1)]));
    }

    [Fact]
    public void Detects_an_added_setting()
    {
        var change = Assert.Single(RegistryPolDiff.Compare([], [Dword("New", 1)]));

        Assert.Equal(PolicyChangeKind.Added, change.Kind);
        Assert.Equal("New", change.ValueName);
        Assert.Null(change.Before);
        Assert.NotNull(change.After);
    }

    [Fact]
    public void Detects_a_removed_setting()
    {
        var change = Assert.Single(RegistryPolDiff.Compare([Dword("Gone", 1)], []));

        Assert.Equal(PolicyChangeKind.Removed, change.Kind);
        Assert.NotNull(change.Before);
        Assert.Null(change.After);
    }

    [Fact]
    public void Detects_a_changed_value()
    {
        var change = Assert.Single(RegistryPolDiff.Compare([Dword("V", 1)], [Dword("V", 2)]));

        Assert.Equal(PolicyChangeKind.Changed, change.Kind);
        Assert.Equal(1u, change.Before!.AsDword());
        Assert.Equal(2u, change.After!.AsDword());
    }

    [Fact]
    public void Detects_a_changed_type_even_when_the_data_matches()
    {
        // Four bytes of 1 as a DWORD and as binary are different settings, and a
        // client applies them differently.
        var before = new RegistryPolEntry(Key, "V", RegistryValueType.Dword, [1, 0, 0, 0]);
        var after = new RegistryPolEntry(Key, "V", RegistryValueType.Binary, [1, 0, 0, 0]);

        var change = Assert.Single(RegistryPolDiff.Compare([before], [after]));

        Assert.Equal(PolicyChangeKind.Changed, change.Kind);
    }

    [Fact]
    public void Treats_names_differing_only_in_case_as_the_same_setting()
    {
        // The registry is case-insensitive. Reporting a case difference as an
        // add plus a remove would show a phantom change in the preview.
        Assert.True(RegistryPolDiff.AreEquivalent(
            [RegistryPolEntry.Dword(@"Software\Policies\EDICT", "value", 1)],
            [RegistryPolEntry.Dword(@"software\policies\edict", "VALUE", 1)]));
    }

    [Fact]
    public void Distinguishes_the_same_value_name_under_different_keys()
    {
        var before = RegistryPolEntry.Dword(@"Software\A", "V", 1);
        var after = RegistryPolEntry.Dword(@"Software\B", "V", 1);

        var changes = RegistryPolDiff.Compare([before], [after]);

        Assert.Equal(2, changes.Count);
        Assert.Contains(changes, c => c.Kind == PolicyChangeKind.Added);
        Assert.Contains(changes, c => c.Kind == PolicyChangeKind.Removed);
    }

    [Fact]
    public void Reports_every_kind_of_change_together()
    {
        var changes = RegistryPolDiff.Compare(
            [Dword("Keep", 1), Dword("Change", 1), Dword("Remove", 1)],
            [Dword("Keep", 1), Dword("Change", 2), Dword("Add", 1)]);

        Assert.Equal(3, changes.Count);
        Assert.Equal(PolicyChangeKind.Added, changes.Single(c => c.ValueName == "Add").Kind);
        Assert.Equal(PolicyChangeKind.Changed, changes.Single(c => c.ValueName == "Change").Kind);
        Assert.Equal(PolicyChangeKind.Removed, changes.Single(c => c.ValueName == "Remove").Kind);
        Assert.DoesNotContain(changes, c => c.ValueName == "Keep");
    }

    [Fact]
    public void Sorts_changes_by_key_then_value_name()
    {
        var changes = RegistryPolDiff.Compare(
            [],
            [
                RegistryPolEntry.Dword(@"Software\B", "z", 1),
                RegistryPolEntry.Dword(@"Software\A", "z", 1),
                RegistryPolEntry.Dword(@"Software\A", "a", 1),
            ]);

        Assert.Equal(
            [(@"Software\A", "a"), (@"Software\A", "z"), (@"Software\B", "z")],
            changes.Select(c => (c.Key, c.ValueName)));
    }

    [Fact]
    public void A_later_duplicate_wins()
    {
        // Malformed files can repeat a value. The last one is what a client would
        // end up applying, so that is what the diff compares.
        var changes = RegistryPolDiff.Compare(
            [Dword("V", 1)],
            [Dword("V", 1), Dword("V", 5)]);

        var change = Assert.Single(changes);
        Assert.Equal(5u, change.After!.AsDword());
    }

    [Fact]
    public void Records_which_hive_a_change_belongs_to()
    {
        var change = Assert.Single(
            RegistryPolDiff.Compare([], [Dword("V", 1)], PolicyHive.User));

        Assert.Equal(PolicyHive.User, change.Hive);
    }

    [Theory]
    [InlineData(PolicyChangeKind.Added, "+ ")]
    [InlineData(PolicyChangeKind.Removed, "- ")]
    [InlineData(PolicyChangeKind.Changed, "~ ")]
    public void Describes_a_change_for_display(PolicyChangeKind kind, string marker)
    {
        var before = kind == PolicyChangeKind.Added ? Array.Empty<RegistryPolEntry>() : [Dword("V", 1)];
        var after = kind == PolicyChangeKind.Removed ? Array.Empty<RegistryPolEntry>() : [Dword("V", 2)];

        var change = Assert.Single(RegistryPolDiff.Compare(before, after));

        Assert.Equal(kind, change.Kind);
        Assert.StartsWith(marker, change.Describe(), StringComparison.Ordinal);
        Assert.Contains("V", change.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void Describes_a_change_with_both_values()
    {
        var change = Assert.Single(RegistryPolDiff.Compare([Dword("V", 1)], [Dword("V", 2)]));

        Assert.Contains("1 -> 2", change.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void Comparing_what_was_read_back_against_what_was_intended_detects_a_shortfall()
    {
        // The verification step: an import that dropped a setting must be caught,
        // not assumed to have worked.
        var intended = new[] { Dword("A", 1), Dword("B", 2) };
        var readBack = new[] { Dword("A", 1) };

        Assert.False(RegistryPolDiff.AreEquivalent(intended, readBack));

        var change = Assert.Single(RegistryPolDiff.Compare(readBack, intended));
        Assert.Equal(PolicyChangeKind.Added, change.Kind);
        Assert.Equal("B", change.ValueName);
    }
}
