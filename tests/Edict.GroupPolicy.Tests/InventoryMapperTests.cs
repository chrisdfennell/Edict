using Edict.GroupPolicy.Models;
using Edict.GroupPolicy.PowerShell;

namespace Edict.GroupPolicy.Tests;

public class InventoryMapperTests
{
    private static readonly DateTimeOffset ReadAt = new(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);

    private static readonly Guid Baseline = Guid.Parse("a1111111-1111-1111-1111-111111111111");
    private static readonly Guid Rdp = Guid.Parse("b2222222-2222-2222-2222-222222222222");
    private static readonly Guid Orphan = Guid.Parse("c3333333-3333-3333-3333-333333333333");

    private static GpoInventory Load() =>
        InventoryMapper.FromJson(Fixtures.Read("inventory-ok.json"), ReadAt);

    private static GpoInfo Gpo(GpoInventory inventory, Guid id) =>
        inventory.Gpos.Single(g => g.Id == id);

    [Fact]
    public void Reads_every_gpo()
    {
        var inventory = Load();

        Assert.Equal("contoso.com", inventory.Domain);
        Assert.Equal(4, inventory.Gpos.Count);
        Assert.Equal(ReadAt, inventory.RetrievedAt);
    }

    [Fact]
    public void Sorts_gpos_by_name()
    {
        var inventory = Load();

        Assert.Equal(
            ["Default Domain Policy", "RDP Hardening", "Unlinked Draft", "Workstation Baseline"],
            inventory.Gpos.Select(g => g.DisplayName));
    }

    [Fact]
    public void Reads_scalar_fields()
    {
        var gpo = Gpo(Load(), Rdp);

        Assert.Equal("RDP Hardening", gpo.DisplayName);
        Assert.Equal("CONTOSO\\gpoadmin", gpo.Owner);
        Assert.Equal("contoso.com", gpo.Domain);
        Assert.Equal(GpoStatus.AllSettingsEnabled, gpo.Status);
        Assert.Null(gpo.Description);
    }

    [Fact]
    public void Maps_gpo_status()
    {
        var inventory = Load();

        Assert.Equal(GpoStatus.UserSettingsDisabled, Gpo(inventory, Baseline).Status);
        Assert.Equal(
            GpoStatus.AllSettingsDisabled,
            inventory.Gpos.Single(g => g.DisplayName == "Unlinked Draft").Status);
    }

    [Fact]
    public void Detects_a_version_mismatch_between_directory_and_sysvol()
    {
        var inventory = Load();

        // RDP Hardening has computer DS 7 / SYSVOL 6 — the two halves disagree.
        var rdp = Gpo(inventory, Rdp);
        Assert.True(rdp.HasVersionMismatch);
        Assert.False(rdp.Computer.InSync);
        Assert.True(rdp.User.InSync);

        Assert.False(Gpo(inventory, Baseline).HasVersionMismatch);
    }

    [Fact]
    public void Reads_the_wmi_filter()
    {
        var inventory = Load();

        var rdp = Gpo(inventory, Rdp);
        Assert.NotNull(rdp.WmiFilter);
        Assert.Equal("Windows 11 only", rdp.WmiFilter.Name);
        Assert.Equal("Targets Windows 11 workstations", rdp.WmiFilter.Description);

        Assert.Null(Gpo(inventory, Baseline).WmiFilter);
    }

    [Fact]
    public void Attaches_links_to_the_gpo_they_point_at()
    {
        var inventory = Load();

        var baseline = Gpo(inventory, Baseline);

        Assert.Equal(
            ["contoso.com/Configuration/Sites/Default-First-Site-Name",
             "contoso.com/Servers",
             "contoso.com/Workstations"],
            baseline.Links.Select(l => l.SomPath).Order());

        Assert.True(baseline.IsLinked);
    }

    [Fact]
    public void Reports_a_gpo_with_no_links_as_unlinked()
    {
        var draft = Load().Gpos.Single(g => g.DisplayName == "Unlinked Draft");

        Assert.False(draft.IsLinked);
        Assert.Empty(draft.Links);
    }

    [Fact]
    public void Reads_link_state_from_the_som()
    {
        var inventory = Load();

        var link = Gpo(inventory, Rdp).Links.Single();

        Assert.Equal("Workstations", link.SomName);
        Assert.Equal(SomType.OrganizationalUnit, link.SomType);
        Assert.True(link.Enforced);
        Assert.True(link.Enabled);
        Assert.True(link.SomBlocksInheritance);
        Assert.Equal(2, link.Order);
    }

    [Fact]
    public void Reads_the_som_type()
    {
        var baseline = Gpo(Load(), Baseline);

        Assert.Contains(baseline.Links, l => l.SomType == SomType.Site);
        Assert.Contains(baseline.Links, l => l.SomType == SomType.OrganizationalUnit);
        Assert.Contains(Gpo(Load(), Guid.Parse("31b2f340-016d-11d2-945f-00c04fb984f9")).Links,
            l => l.SomType == SomType.Domain);
    }

    [Fact]
    public void Security_filtering_is_the_trustees_that_apply()
    {
        var baseline = Gpo(Load(), Baseline);

        // Workstations applies; Contractors is denied and must not be listed as a
        // principal the GPO applies to.
        var applied = Assert.Single(baseline.SecurityFiltering);
        Assert.Equal("Workstations", applied.Name);
        Assert.Equal("S-1-5-21-1-2-3-1105", applied.Sid);

        Assert.Equal(2, baseline.Permissions.Count);
        Assert.Contains(baseline.Permissions, p => p.Denied && p.Name == "Contractors");
    }

    [Fact]
    public void Maps_permission_kinds()
    {
        var ddp = Gpo(Load(), Guid.Parse("31b2f340-016d-11d2-945f-00c04fb984f9"));

        Assert.Contains(ddp.Permissions, p => p.Permission == GpoPermission.Apply);
        Assert.Contains(ddp.Permissions, p => p.Permission == GpoPermission.EditDeleteModifySecurity);
        Assert.Contains(ddp.Permissions, p => p.Permission == GpoPermission.Read);
    }

    [Fact]
    public void Keeps_a_gpo_whose_permissions_could_not_be_read()
    {
        var rdp = Gpo(Load(), Rdp);

        Assert.NotNull(rdp.PermissionError);
        Assert.Empty(rdp.Permissions);
        Assert.Empty(rdp.SecurityFiltering);
    }

    [Fact]
    public void Warns_about_a_link_pointing_at_an_unknown_gpo()
    {
        var inventory = Load();

        Assert.Contains(
            inventory.Warnings,
            w => w.Contains(Orphan.ToString(), StringComparison.OrdinalIgnoreCase)
                 && w.Contains("Workstations", StringComparison.Ordinal));
    }

    [Fact]
    public void Warns_about_a_gplink_entry_it_could_not_parse()
    {
        var inventory = Load();

        Assert.Contains(
            inventory.Warnings,
            w => w.Contains("Servers", StringComparison.Ordinal)
                 && w.Contains("this is not a link", StringComparison.Ordinal));
    }

    [Fact]
    public void Failure_envelope_becomes_a_typed_exception()
    {
        const string json = """
            {"ok":false,"error":{"category":"ModuleMissing","message":"not installed","detail":"d"}}
            """;

        var ex = Assert.Throws<GroupPolicyException>(() => InventoryMapper.FromJson(json, ReadAt));

        Assert.Equal(GroupPolicyErrorCategory.ModuleMissing, ex.Category);
        Assert.Equal("not installed", ex.Message);
        Assert.Equal("d", ex.Detail);
        Assert.Contains("Add-WindowsCapability", ex.Remedy);
    }

    [Fact]
    public void Unrecognised_error_category_stays_unknown()
    {
        const string json = """
            {"ok":false,"error":{"category":"SomethingNew","message":"m"}}
            """;

        var ex = Assert.Throws<GroupPolicyException>(() => InventoryMapper.FromJson(json, ReadAt));

        Assert.Equal(GroupPolicyErrorCategory.Unknown, ex.Category);
        Assert.Equal("m", ex.Message);
    }

    [Fact]
    public void Output_that_is_not_json_is_reported_as_unexpected()
    {
        var ex = Assert.Throws<GroupPolicyException>(
            () => InventoryMapper.FromJson("At line:1 char:1 + Get-GPO", ReadAt));

        Assert.Equal(GroupPolicyErrorCategory.UnexpectedOutput, ex.Category);
    }

    [Fact]
    public void Empty_output_is_reported_as_unexpected()
    {
        var ex = Assert.Throws<GroupPolicyException>(() => InventoryMapper.FromJson("null", ReadAt));

        Assert.Equal(GroupPolicyErrorCategory.UnexpectedOutput, ex.Category);
    }
}
