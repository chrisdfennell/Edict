using Edict.GroupPolicy;
using Edict.Policy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Edict.GroupPolicy.Tests;

/// <summary>
/// The timeline is the thing GPMC has never had, so it is tested against a real
/// repository written by the real recorder — not a fixture.
/// </summary>
public sealed class GpoHistoryReaderTests : IAsyncLifetime
{
    private const string Key = @"Software\Policies\Edict";

    private static readonly Guid FirstGpo = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid SecondGpo = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _repositoryPath = Path.Combine(
        Path.GetTempPath(), $"edict-history-read-{Guid.NewGuid():N}");

    private GpoHistory _writer = null!;
    private GpoHistoryReader _reader = null!;

    public async Task InitializeAsync()
    {
        var options = Options.Create(new GpoHistoryOptions { RepositoryPath = _repositoryPath });

        _writer = new GpoHistory(options, NullLogger<GpoHistory>.Instance, TimeProvider.System);
        _reader = new GpoHistoryReader(options, NullLogger<GpoHistoryReader>.Instance);

        // A small but realistic history: one GPO created then edited, and a second
        // GPO touched in between.
        await Record(FirstGpo, "Workstation Baseline", "Before: Workstation Baseline", Setting("Existing"));
        await Record(FirstGpo, "Workstation Baseline", "Workstation Baseline: 1 change(s)",
            Setting("Existing"), Setting("Added", 5));
        await Record(SecondGpo, "RDP Hardening", "RDP Hardening: 1 change(s)", Setting("Rdp"));
        await Record(FirstGpo, "Workstation Baseline renamed", "Workstation Baseline: 1 change(s)",
            Setting("Existing"), Setting("Added", 9));
    }

    public Task DisposeAsync()
    {
        try
        {
            if (Directory.Exists(_repositoryPath))
            {
                foreach (var file in Directory.EnumerateFiles(_repositoryPath, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_repositoryPath, recursive: true);
            }
        }
        catch (IOException)
        {
        }

        return Task.CompletedTask;
    }

    private static RegistryPolEntry Setting(string name, uint value = 1) =>
        RegistryPolEntry.Dword(Key, name, value);

    private Task<string?> Record(Guid gpoId, string name, string summary, params RegistryPolEntry[] entries) =>
        _writer.RecordAsync(new GpoHistoryEntry(
            gpoId,
            name,
            new Dictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>> { [PolicyHive.Machine] = entries },
            summary,
            @"CONTOSO\tester"));

    [Fact]
    public void The_repository_is_available_once_something_is_recorded()
    {
        Assert.True(_reader.IsAvailable);
    }

    [Fact]
    public async Task The_timeline_is_newest_first()
    {
        var entries = await _reader.GetTimelineAsync();

        Assert.Equal(4, entries.Count);
        Assert.True(entries[0].When >= entries[^1].When);
        Assert.Contains("Workstation Baseline", entries[0].Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_entry_says_who_changed_it_and_when()
    {
        var entry = (await _reader.GetTimelineAsync()).First();

        Assert.Equal(@"CONTOSO\tester", entry.Author);
        Assert.NotEqual(default, entry.When);
        Assert.Equal(7, entry.ShortSha.Length);
    }

    [Fact]
    public async Task The_timeline_can_be_filtered_to_one_gpo()
    {
        var all = await _reader.GetTimelineAsync();
        var mine = await _reader.GetTimelineAsync(SecondGpo);

        Assert.Equal(4, all.Count);
        Assert.Single(mine);
        Assert.Contains("RDP Hardening", mine[0].Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_entry_names_the_gpos_it_touched()
    {
        var entry = (await _reader.GetTimelineAsync(SecondGpo)).Single();

        Assert.Equal([SecondGpo], entry.GpoIds);
        Assert.Equal(["RDP Hardening"], entry.GpoNames);
    }

    [Fact]
    public async Task An_entry_shows_the_name_the_gpo_had_at_the_time()
    {
        // Not the name it has now: the history should read as it happened.
        var entries = await _reader.GetTimelineAsync(FirstGpo);

        Assert.Equal(["Workstation Baseline renamed"], entries[0].GpoNames);
        Assert.Equal(["Workstation Baseline"], entries[^1].GpoNames);
    }

    [Fact]
    public async Task A_diff_shows_only_the_lines_that_changed()
    {
        var entries = await _reader.GetTimelineAsync(FirstGpo);

        // The most recent change to the first GPO: Added went from 5 to 9.
        var diff = await _reader.GetDiffAsync(entries[0].Sha);

        Assert.NotNull(diff);

        var machine = diff.Files.Single(f => f.Path.EndsWith("machine.txt", StringComparison.Ordinal));
        var changed = machine.Lines.Where(l => l.Marker != DiffMarker.Context).ToList();

        Assert.Equal(2, changed.Count);
        Assert.Contains(changed, l => l.Marker == DiffMarker.Removed && l.Text.Contains("Added = [Dword] 5", StringComparison.Ordinal));
        Assert.Contains(changed, l => l.Marker == DiffMarker.Added && l.Text.Contains("Added = [Dword] 9", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_diff_carries_no_git_plumbing()
    {
        // Hunk headers and index lines mean nothing to somebody reading a policy
        // change, so they are stripped.
        var diff = await _reader.GetDiffAsync((await _reader.GetTimelineAsync()).First().Sha);

        Assert.NotNull(diff);

        Assert.All(diff.Files.SelectMany(f => f.Lines), line =>
        {
            Assert.DoesNotContain("@@", line.Text, StringComparison.Ordinal);
            Assert.False(line.Text.StartsWith("diff --git", StringComparison.Ordinal));
            Assert.False(line.Text.StartsWith("index ", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task The_first_entry_for_a_gpo_reads_as_all_additions()
    {
        var entries = await _reader.GetTimelineAsync(SecondGpo);

        var diff = await _reader.GetDiffAsync(entries.Single().Sha);

        Assert.NotNull(diff);

        var machine = diff.Files.Single(f => f.Path.EndsWith("machine.txt", StringComparison.Ordinal));
        Assert.All(machine.Lines, l => Assert.Equal(DiffMarker.Added, l.Marker));
    }

    [Fact]
    public async Task The_readme_is_not_shown_as_a_change()
    {
        // It is written once when the repository is created, and is not policy.
        var oldest = (await _reader.GetTimelineAsync()).Last();

        var diff = await _reader.GetDiffAsync(oldest.Sha);

        Assert.NotNull(diff);
        Assert.DoesNotContain(diff.Files, f => f.Path.EndsWith("README.md", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task An_unknown_commit_returns_nothing()
    {
        Assert.Null(await _reader.GetDiffAsync("0000000000000000000000000000000000000000"));
    }

    [Fact]
    public async Task The_timeline_can_be_limited()
    {
        Assert.Equal(2, (await _reader.GetTimelineAsync(take: 2)).Count);
    }

    [Fact]
    public async Task A_missing_repository_reads_as_empty_rather_than_failing()
    {
        var absent = new GpoHistoryReader(
            Options.Create(new GpoHistoryOptions
            {
                RepositoryPath = Path.Combine(Path.GetTempPath(), $"edict-absent-{Guid.NewGuid():N}"),
            }),
            NullLogger<GpoHistoryReader>.Instance);

        Assert.False(absent.IsAvailable);
        Assert.Empty(await absent.GetTimelineAsync());
        Assert.Null(await absent.GetDiffAsync("whatever"));
    }
}
