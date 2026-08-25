using Edict.GroupPolicy;
using Edict.Policy;
using Microsoft.Extensions.Options;

namespace Edict.Web.Verification;

/// <summary>
/// Exercises the real write path against a live domain, end to end, using
/// throwaway GPOs.
/// </summary>
/// <remarks>
/// <para>
/// Unit tests prove the orchestration against a faithful fake. This proves the
/// half that cannot be faked: that the PowerShell actually runs, that Backup-GPO
/// produces a folder we can read, that our emitted folder is one Import-GPO
/// accepts, and that what comes back is what we asked for.
/// </para>
/// <para>
/// Guarded three ways, per DECISIONS.md D9, because the domain in use is both lab
/// and production:
/// </para>
/// <list type="bullet">
///   <item>EDICT_INTEGRATION_ENABLE must be set to 1.</item>
///   <item>Every GPO name must begin with EDICT-TEST-, asserted before each call.</item>
///   <item>Nothing is ever linked, so nothing applies to any machine or user.</item>
/// </list>
/// </remarks>
public sealed class WritePathVerifier
{
    public const string EnableVariable = "EDICT_INTEGRATION_ENABLE";
    public const string RequiredPrefix = "EDICT-TEST-";

    private const string TestKey = @"Software\Policies\Edict\Verify";

    private readonly IGroupPolicyGateway _gateway;
    private readonly GpoWriteService _writes;
    private readonly GpoWriteOptions _options;

    private readonly List<(string Name, bool Passed, string Detail)> _results = [];
    private readonly List<Guid> _created = [];

    public WritePathVerifier(
        IGroupPolicyGateway gateway,
        GpoWriteService writes,
        IOptions<GpoWriteOptions> options)
    {
        _gateway = gateway;
        _writes = writes;
        _options = options.Value;
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        if (Environment.GetEnvironmentVariable(EnableVariable) != "1")
        {
            Console.Error.WriteLine(
                $"""
                 Refusing to run.

                 This creates and deletes real Group Policy Objects. To allow it, set:

                     $env:{EnableVariable} = '1'

                 Every GPO it creates is named '{RequiredPrefix}...', is never linked to
                 anything, and is deleted afterwards. Nothing it creates applies to any
                 machine or user at any point.
                 """);

            return 2;
        }

        var name = $"{RequiredPrefix}Verify {DateTime.Now:yyyyMMdd-HHmmss}";
        Guard(name);

        Console.WriteLine();
        Console.WriteLine($"Verifying the write path against a throwaway GPO: {name}");
        Console.WriteLine($"Backups and working folders: {_options.WorkingDirectory}");
        Console.WriteLine();

        try
        {
            await ReadsTheInventory(cancellationToken);
            await ReadsTheContainers(cancellationToken);
            var pending = await CreatesAndPreviews(name, cancellationToken);
            await AppliesAndVerifies(pending, cancellationToken);
            await ReadsBackWhatWasWritten(pending.GpoId, cancellationToken);
            await ChangesAnExistingGpo(pending.GpoId, name, cancellationToken);
            await RecognisesANoOp(pending.GpoId, name, cancellationToken);
            await FindsPrincipals(cancellationToken);
            await ChangesSecurityFiltering(pending.GpoId, cancellationToken);
            await AssignsAWmiFilter(pending.GpoId, cancellationToken);
        }
        catch (GroupPolicyException ex)
        {
            // A domain that cannot be reached, or rights that are missing, is a
            // perfectly ordinary outcome here and deserves a message that says so
            // rather than being reported as something unexpected.
            var detail = ex.Remedy is { } remedy
                ? $"{ex.Message}{Environment.NewLine}        {remedy.Replace(Environment.NewLine, Environment.NewLine + "        ")}"
                : ex.Message;

            Record($"the domain could not be used ({ex.Category})", false, detail);
        }
        catch (PolicyVerificationException ex)
        {
            Record(
                "the GPO did not match what was intended after import",
                false,
                $"{ex.Message}{Environment.NewLine}        " +
                string.Join(Environment.NewLine + "        ", ex.Differences.Select(d => d.Describe())));
        }
        catch (Exception ex)
        {
            Record("unexpected failure", false, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            await CleanUp(cancellationToken);
        }

        return Report();
    }

    private static void Guard(string gpoName)
    {
        if (!gpoName.StartsWith(RequiredPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Refusing to touch '{gpoName}': verification may only act on GPOs named '{RequiredPrefix}...'.");
        }
    }

    private static IReadOnlyDictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>> Machine(
        params RegistryPolEntry[] entries) =>
        new Dictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>> { [PolicyHive.Machine] = entries };

    /// <summary>
    /// The list the link picker offers. Read-only on purpose: D9 forbids linking
    /// anything from here, because a link is the one thing that would make a
    /// throwaway GPO apply to real machines. Linking itself is verified by hand.
    /// </summary>
    private async Task ReadsTheContainers(CancellationToken cancellationToken)
    {
        var scopes = await _gateway.GetScopesOfManagementAsync(cancellationToken);

        var domain = scopes.Count(s => s.Type == GroupPolicy.Models.SomType.Domain);

        Record(
            "reads the containers a GPO can be linked to",
            scopes.Count > 0 && domain > 0,
            $"{scopes.Count} container(s): {domain} domain, "
            + $"{scopes.Count(s => s.Type == GroupPolicy.Models.SomType.OrganizationalUnit)} OU(s), "
            + $"{scopes.Count(s => s.Type == GroupPolicy.Models.SomType.Site)} site(s)");
    }

    private async Task ReadsTheInventory(CancellationToken cancellationToken)
    {
        var inventory = await _gateway.GetInventoryAsync(cancellationToken);

        Record(
            "reads the GPO inventory",
            inventory.Gpos.Count > 0,
            $"{inventory.Gpos.Count} GPO(s) in {inventory.Domain}");
    }

    private async Task<PendingPolicyWrite> CreatesAndPreviews(string name, CancellationToken cancellationToken)
    {
        Guard(name);

        var desired = Machine(
            RegistryPolEntry.Dword(TestKey, "DwordValue", 4242),
            RegistryPolEntry.String(TestKey, "StringValue", "a string value"),
            RegistryPolEntry.MultiString(TestKey, "MultiValue", ["one", "two", "three"]),
            RegistryPolEntry.Delete(TestKey, "DisabledValue"));

        var pending = await _writes.PrepareNewAsync(
            name, desired, "Created by Edict write-path verification. Safe to delete.", cancellationToken);

        _created.Add(pending.GpoId);

        Record("creates an unlinked GPO", true, $"{pending.GpoId:B}");

        Record(
            "takes a pre-write backup",
            Directory.Exists(pending.SeedPath) && pending.Backup.BackupId != Guid.Empty,
            $"backup {pending.Backup.BackupId:B}");

        // The specific failure a copy that skipped hidden files would produce.
        var manifest = Path.Combine(pending.SeedPath, GpoBackupFolder.ManifestFileName);

        Record(
            "the backup includes its hidden manifest",
            File.Exists(manifest),
            manifest);

        Record(
            "previews the changes without applying them",
            pending.Changes.Count == 4,
            $"{pending.Changes.Count} change(s): {string.Join("; ", pending.Changes.Select(c => c.Describe()))}");

        return pending;
    }

    private async Task AppliesAndVerifies(PendingPolicyWrite pending, CancellationToken cancellationToken)
    {
        var result = await _writes.ApplyAsync(pending, cancellationToken);

        // ApplyAsync throws PolicyVerificationException if the read-back disagrees,
        // so reaching here at all means verification passed.
        Record(
            "imports and verifies the result",
            result.Applied.Count == pending.Changes.Count,
            $"{result.Applied.Count} change(s) applied and confirmed");
    }

    private async Task ReadsBackWhatWasWritten(Guid gpoId, CancellationToken cancellationToken)
    {
        // An independent read, not the one ApplyAsync already did.
        var path = Path.Combine(_options.WorkingDirectory, $"verify-readback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);

        var backup = await _gateway.BackupGpoAsync(gpoId, path, "Edict verification read-back", cancellationToken);
        var folder = GpoBackupFolder.Open(path, backup.BackupId);
        var entries = folder.ReadRegistry(PolicyHive.Machine);

        var dword = entries.FirstOrDefault(e => e.ValueName == "DwordValue");
        var multi = entries.FirstOrDefault(e => e.ValueName == "MultiValue");
        var deletion = entries.FirstOrDefault(e => e.IsDeleteInstruction);

        Record("the DWORD survived the round trip", dword?.AsDword() == 4242, $"{dword?.AsDword()}");

        Record(
            "the multi-string survived the round trip",
            multi?.AsMultiString() is { Count: 3 } values && values[2] == "three",
            string.Join(", ", multi?.AsMultiString() ?? []));

        Record(
            "the deletion marker survived the round trip",
            deletion is not null && deletion.Data.Length == 2,
            deletion?.ValueName ?? "(absent)");
    }

    private async Task ChangesAnExistingGpo(Guid gpoId, string name, CancellationToken cancellationToken)
    {
        Guard(name);

        // Drop one setting, change another, add a third — the ordinary edit.
        var desired = Machine(
            RegistryPolEntry.Dword(TestKey, "DwordValue", 9999),
            RegistryPolEntry.Dword(TestKey, "AddedValue", 7));

        var pending = await _writes.PrepareAsync(gpoId, name, desired, cancellationToken);

        var kinds = pending.Changes.GroupBy(c => c.Kind).ToDictionary(g => g.Key, g => g.Count());

        Record(
            "previews an edit to an existing GPO",
            kinds.GetValueOrDefault(PolicyChangeKind.Changed) == 1
            && kinds.GetValueOrDefault(PolicyChangeKind.Added) == 1
            && kinds.GetValueOrDefault(PolicyChangeKind.Removed) == 3,
            string.Join("; ", pending.Changes.Select(c => c.Describe())));

        await _writes.ApplyAsync(pending, cancellationToken);

        Record("applies an edit to an existing GPO", true, "verified after import");
    }

    private async Task RecognisesANoOp(Guid gpoId, string name, CancellationToken cancellationToken)
    {
        Guard(name);

        var desired = Machine(
            RegistryPolEntry.Dword(TestKey, "DwordValue", 9999),
            RegistryPolEntry.Dword(TestKey, "AddedValue", 7));

        var pending = await _writes.PrepareAsync(gpoId, name, desired, cancellationToken);

        Record(
            "recognises a write that changes nothing",
            pending.IsNoOp,
            pending.IsNoOp ? "no changes" : string.Join("; ", pending.Changes.Select(c => c.Describe())));
    }

    private async Task CleanUp(CancellationToken cancellationToken)
    {
        foreach (var id in _created)
        {
            try
            {
                await _gateway.DeleteGpoAsync(id, cancellationToken);
                Record("removes the throwaway GPO", true, $"{id:B}");
            }
            catch (Exception ex)
            {
                Record(
                    "removes the throwaway GPO",
                    false,
                    $"{id:B} could not be deleted: {ex.Message}. It is unlinked and applies to " +
                    "nothing, but remove it by hand.");
            }
        }
    }

    private async Task FindsPrincipals(CancellationToken cancellationToken)
    {
        // "Domain" matches Domain Admins, Domain Computers and Domain Users, which
        // exist in every domain, so this is a fair test anywhere.
        var result = await _gateway.FindPrincipalsAsync("Domain", cancellationToken);

        Record(
            "finds principals in the directory",
            result.Principals.Count > 0,
            $"{result.Principals.Count} match(es) for 'Domain'"
            + (result.Truncated ? ", truncated" : string.Empty));

        var wellKnown = await _gateway.FindPrincipalsAsync("Authenticated", cancellationToken);

        // Authenticated Users is not a directory object, so no search finds it. If
        // this fails the picker cannot offer the most common trustee there is.
        Record(
            "offers well-known principals the directory does not hold",
            wellKnown.Principals.Any(p => p.IsWellKnown && p.Sid == "S-1-5-11"),
            string.Join(", ", wellKnown.Principals.Select(p => p.Name)));
    }

    /// <summary>
    /// Proves the security filtering write path on a GPO that is linked to nothing.
    /// </summary>
    /// <remarks>
    /// The case worth proving is <em>lowering</em> a permission. Set-GPPermission
    /// only ever raises a trustee's level unless -Replace is passed, and silently
    /// does nothing otherwise — so taking Apply away from Authenticated Users
    /// would appear to succeed and change nothing. Everything here happens on a
    /// throwaway, unlinked GPO, so no machine or user is affected at any point.
    /// </remarks>
    private async Task ChangesSecurityFiltering(Guid gpoId, CancellationToken cancellationToken)
    {
        const string trustee = "Authenticated Users";

        static bool Applies(GpoPermissionResult result) =>
            result.Permissions.Any(p =>
                p.Name.EndsWith(trustee, StringComparison.OrdinalIgnoreCase)
                && p.Permission == GroupPolicy.Models.GpoPermission.Apply
                && !p.Denied);

        static bool Reads(GpoPermissionResult result) =>
            result.Permissions.Any(p =>
                p.Name.EndsWith(trustee, StringComparison.OrdinalIgnoreCase)
                && p.Permission == GroupPolicy.Models.GpoPermission.Read
                && !p.Denied);

        static bool Absent(GpoPermissionResult result) =>
            !result.Permissions.Any(p => p.Name.EndsWith(trustee, StringComparison.OrdinalIgnoreCase));

        static string Describe(GpoPermissionResult result) =>
            result.Permissions.Count == 0
                ? "(no permissions)"
                : string.Join(", ", result.Permissions.Select(p => $"{p.Name}={p.Permission}"));

        // Down to Read. This is the -Replace case.
        var lowered = await _gateway.SetGpoPermissionAsync(
            gpoId, trustee, GroupPolicy.Models.TrusteeType.Group,
            GpoPermissionLevel.Read, cancellationToken);

        Record(
            "takes Apply away from a trustee but leaves Read",
            Reads(lowered) && !Applies(lowered),
            Describe(lowered));

        // Back up to Apply.
        var raised = await _gateway.SetGpoPermissionAsync(
            gpoId, trustee, GroupPolicy.Models.TrusteeType.Group,
            GpoPermissionLevel.Apply, cancellationToken);

        Record(
            "puts a trustee into security filtering",
            Applies(raised),
            Describe(raised));

        // Gone entirely.
        var removed = await _gateway.SetGpoPermissionAsync(
            gpoId, trustee, GroupPolicy.Models.TrusteeType.Group,
            GpoPermissionLevel.None, cancellationToken);

        Record(
            "removes a trustee from a GPO entirely",
            Absent(removed),
            Describe(removed));

        // Left as we found it, so the GPO is deleted in the state it started in
        // rather than in whatever state the last assertion happened to leave.
        await _gateway.SetGpoPermissionAsync(
            gpoId, trustee, GroupPolicy.Models.TrusteeType.Group,
            GpoPermissionLevel.Apply, cancellationToken);
    }

    /// <summary>
    /// Assigns and clears a WMI filter on the throwaway GPO.
    /// </summary>
    /// <remarks>
    /// The GroupPolicy module has no cmdlet for this. It has to go through
    /// GPDomain.GetWmiFilter, which is addressed by a path string rather than a
    /// GUID, and the exact spelling of that path is the part that cannot be
    /// verified without a domain. If this check fails, the path is wrong — the
    /// failure detail carries the one that was attempted.
    ///
    /// Skipped when the domain defines no filters. There is nothing to assign, and
    /// Edict does not create them.
    /// </remarks>
    private async Task AssignsAWmiFilter(Guid gpoId, CancellationToken cancellationToken)
    {
        var filters = await _gateway.GetWmiFiltersAsync(cancellationToken);

        Record(
            "reads the WMI filters defined in the domain",
            true,
            filters.Count == 0
                ? "none defined"
                : string.Join(", ", filters.Select(f => $"{f.Name} ({f.Queries.Count} quer(ies))")));

        if (filters.Count == 0)
        {
            Record(
                "assigns a WMI filter",
                true,
                "skipped: this domain defines no WMI filters, and Edict does not create them");

            return;
        }

        var filter = filters[0];

        var assigned = await _gateway.SetWmiFilterAsync(gpoId, filter.Id, cancellationToken);

        Record(
            "assigns a WMI filter to a GPO",
            string.Equals(assigned, filter.Name, StringComparison.Ordinal),
            $"asked for '{filter.Name}', the domain reports '{assigned ?? "(none)"}'");

        var cleared = await _gateway.SetWmiFilterAsync(gpoId, null, cancellationToken);

        Record(
            "clears a WMI filter from a GPO",
            cleared is null,
            cleared is null ? "none, as asked" : $"still reports '{cleared}'");
    }

    private void Record(string name, bool passed, string detail) =>
        _results.Add((name, passed, detail));

    private int Report()
    {
        Console.WriteLine();

        foreach (var (name, passed, detail) in _results)
        {
            var mark = passed ? "PASS" : "FAIL";

            Console.ForegroundColor = passed ? ConsoleColor.Green : ConsoleColor.Red;
            Console.Write($"  {mark}  ");
            Console.ResetColor();
            Console.WriteLine(name);

            if (!string.IsNullOrWhiteSpace(detail))
            {
                Console.WriteLine($"        {detail}");
            }
        }

        var failed = _results.Count(r => !r.Passed);

        Console.WriteLine();
        Console.WriteLine(failed == 0
            ? $"All {_results.Count} checks passed. The write path works against this domain."
            : $"{failed} of {_results.Count} checks FAILED.");
        Console.WriteLine();

        return failed == 0 ? 0 : 1;
    }
}
