using Edict.Admx;
using Edict.Admx.Model;
using Edict.Policy;

namespace Edict.Policy.Tests;

/// <summary>
/// The check that makes the emitter trustworthy: set three real policies in GPMC,
/// then assert Edict produces the same registry values from the same policy
/// definitions.
/// </summary>
/// <remarks>
/// <para>
/// There is no cmdlet that sets an Administrative Template policy — Set-GPRegistryValue
/// writes raw values, which is a different thing — so the fixture was produced by
/// hand in GPMC on a throwaway unlinked GPO and dumped with
/// <c>tools\Dump-GpoSettings.ps1</c>. It contains only Microsoft's own policy keys
/// and nothing from the domain it was captured on.
/// </para>
/// <para>
/// The three were chosen for what each could get wrong:
/// </para>
/// <list type="bullet">
///   <item><b>Turn off multicast name resolution</b> has an explicit
///     <c>enabledValue</c> of 0 — enabling it writes zero. An emitter defaulting to
///     1 would turn the setting on while claiming to turn it off.</item>
///   <item><b>Turn off AutoPlay</b> has no value of its own and works entirely
///     through an enum element, so the chosen option's value must be exact.</item>
///   <item><b>Set Group Policy refresh interval</b> has two required numeric
///     elements whose defaults come from the ADML presentation.</item>
/// </list>
/// <para>
/// Comparison is by <i>set</i>, not by bytes. GPMC's entry order matches neither
/// the order the policies were set nor any sort of the keys, and order carries no
/// meaning in registry.pol — a client applies every entry regardless. Insisting on
/// byte equality here would fail for a difference that changes nothing.
/// </para>
/// </remarks>
public sealed class GpmcEmitterComparisonTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static string StorePath => PolicyDefinitionsLoader.LocalStorePath();

    private static bool Available =>
        Directory.Exists(StorePath) && Directory.EnumerateFiles(StorePath, "*.admx").Any();

    private static IReadOnlyList<RegistryPolEntry> GpmcEntries() =>
        RegistryPolFile.ReadFile(Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "gpmc-emitter-check.pol"));

    private static PolicyCatalog Catalog() =>
        new PolicyDefinitionsLoader().Load(StorePath, isCentralStore: false);

    private static PolicyDefinition Find(PolicyCatalog catalog, string name, string sourceFile) =>
        catalog.Policies.Single(p => p.Name == name && p.SourceFile == sourceFile);

    /// <summary>The three settings exactly as they were configured in GPMC.</summary>
    private static (PolicyDefinition Policy, PolicySelection Selection)[] AsConfiguredInGpmc(
        PolicyCatalog catalog) =>
    [
        (Find(catalog, "Turn_Off_Multicast", "DnsClient.admx"),
            new PolicySelection("m", PolicyState.Enabled, PolicyHive.Machine,
                new Dictionary<string, string?>())),

        (Find(catalog, "Autorun", "AutoPlay.admx"),
            new PolicySelection("a", PolicyState.Enabled, PolicyHive.Machine,
                // Index 1 of the enum: "All drives".
                new Dictionary<string, string?> { ["Autorun_Box"] = "1" })),

        (Find(catalog, "GroupPolicyRefreshRate", "GroupPolicy.admx"),
            new PolicySelection("g", PolicyState.Enabled, PolicyHive.Machine,
                new Dictionary<string, string?>
                {
                    ["GPRefreshRate1"] = "90",
                    ["GPRefreshRateOffset1"] = "30",
                })),
    ];

    private static IReadOnlyList<RegistryPolEntry> EmitAll(PolicyCatalog catalog)
    {
        var entries = new List<RegistryPolEntry>();

        foreach (var (policy, selection) in AsConfiguredInGpmc(catalog))
        {
            var result = PolicyValueEmitter.Emit(policy, selection);

            Assert.True(result.IsValid, $"{policy.Name}: {string.Join("; ", result.Problems)}");
            entries.AddRange(result.Entries);
        }

        return entries;
    }

    [SkippableFact]
    public void Edict_emits_the_same_settings_gpmc_wrote()
    {
        Skip.IfNot(Available, "No local policy store on this machine.");

        var expected = GpmcEntries();
        var actual = EmitAll(Catalog());

        var differences = RegistryPolDiff.Compare(expected, actual);

        foreach (var entry in actual)
        {
            output.WriteLine($"  {entry.Key}\\{entry.ValueName} = {entry.DescribeValue()} ({entry.Type})");
        }

        Assert.True(
            differences.Count == 0,
            "Edict's output differs from GPMC's:\n" +
            string.Join("\n", differences.Select(d => "  " + d.Describe())));
    }

    [SkippableFact]
    public void Enabling_turn_off_multicast_writes_zero_not_one()
    {
        Skip.IfNot(Available, "No local policy store on this machine.");

        // The trap: the policy is named "turn off", and its enabledValue is 0. An
        // emitter that defaulted to 1 would enable multicast name resolution while
        // the UI said it had been turned off.
        var policy = Find(Catalog(), "Turn_Off_Multicast", "DnsClient.admx");

        var result = PolicyValueEmitter.Emit(
            policy,
            new PolicySelection("m", PolicyState.Enabled, PolicyHive.Machine,
                new Dictionary<string, string?>()));

        var entry = Assert.Single(result.Entries);

        Assert.Equal("EnableMulticast", entry.ValueName);
        Assert.Equal(0u, entry.AsDword());

        // And disabling it writes one, from the declared disabledValue.
        var disabled = PolicyValueEmitter.Emit(
            policy,
            new PolicySelection("m", PolicyState.Disabled, PolicyHive.Machine,
                new Dictionary<string, string?>()));

        Assert.Equal(1u, Assert.Single(disabled.Entries).AsDword());
    }

    [SkippableFact]
    public void A_policy_with_no_value_of_its_own_writes_only_its_element()
    {
        Skip.IfNot(Available, "No local policy store on this machine.");

        // Turn off AutoPlay declares no valueName; everything it does happens
        // through NoDriveTypeAutoRun.
        var policy = Find(Catalog(), "Autorun", "AutoPlay.admx");

        Assert.Null(policy.ValueName);

        var result = PolicyValueEmitter.Emit(
            policy,
            new PolicySelection("a", PolicyState.Enabled, PolicyHive.Machine,
                new Dictionary<string, string?> { ["Autorun_Box"] = "1" }));

        var entry = Assert.Single(result.Entries);

        Assert.Equal("NoDriveTypeAutoRun", entry.ValueName);
        Assert.Equal(255u, entry.AsDword());
    }

    [SkippableFact]
    public void Numeric_elements_are_written_as_dwords_under_the_policys_key()
    {
        Skip.IfNot(Available, "No local policy store on this machine.");

        var policy = Find(Catalog(), "GroupPolicyRefreshRate", "GroupPolicy.admx");

        var result = PolicyValueEmitter.Emit(
            policy,
            new PolicySelection("g", PolicyState.Enabled, PolicyHive.Machine,
                new Dictionary<string, string?>
                {
                    ["GPRefreshRate1"] = "90",
                    ["GPRefreshRateOffset1"] = "30",
                }));

        Assert.Equal(2, result.Entries.Count);
        Assert.All(result.Entries, e =>
        {
            Assert.Equal(RegistryValueType.Dword, e.Type);
            Assert.Equal(@"Software\Policies\Microsoft\Windows\System", e.Key);
        });

        Assert.Equal(90u, result.Entries.Single(e => e.ValueName == "GroupPolicyRefreshTime").AsDword());
        Assert.Equal(30u, result.Entries.Single(e => e.ValueName == "GroupPolicyRefreshTimeOffset").AsDword());
    }

    [SkippableFact]
    public void Both_required_numeric_elements_must_be_supplied()
    {
        Skip.IfNot(Available, "No local policy store on this machine.");

        // Both are marked required. Leaving one out must be refused rather than
        // writing half the setting.
        var policy = Find(Catalog(), "GroupPolicyRefreshRate", "GroupPolicy.admx");

        var result = PolicyValueEmitter.Emit(
            policy,
            new PolicySelection("g", PolicyState.Enabled, PolicyHive.Machine,
                new Dictionary<string, string?> { ["GPRefreshRate1"] = "90" }));

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("required", StringComparison.OrdinalIgnoreCase));
    }

    [SkippableFact]
    public void The_refresh_interval_respects_its_declared_maximum()
    {
        Skip.IfNot(Available, "No local policy store on this machine.");

        // maxValue="44640" in the definition. GPMC enforces it; so must Edict.
        var policy = Find(Catalog(), "GroupPolicyRefreshRate", "GroupPolicy.admx");

        var result = PolicyValueEmitter.Emit(
            policy,
            new PolicySelection("g", PolicyState.Enabled, PolicyHive.Machine,
                new Dictionary<string, string?>
                {
                    ["GPRefreshRate1"] = "99999",
                    ["GPRefreshRateOffset1"] = "30",
                }));

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("44640", StringComparison.Ordinal));
    }
}
