using Edict.GroupPolicy;
using Edict.Policy;
using LibGit2Sharp;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Edict.GroupPolicy.Tests;

/// <summary>
/// Against a real git repository, because the point of the history is that
/// <c>git diff</c> shows what changed — and only a real repository proves that.
/// </summary>
public sealed class GpoHistoryTests : IDisposable
{
    private const string Key = @"Software\Policies\Edict";

    private static readonly Guid GpoId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private readonly string _repositoryPath = Path.Combine(
        Path.GetTempPath(), $"edict-history-test-{Guid.NewGuid():N}");

    private readonly GpoHistory _history;

    public GpoHistoryTests() =>
        _history = new GpoHistory(
            Options.Create(new GpoHistoryOptions { RepositoryPath = _repositoryPath }),
            NullLogger<GpoHistory>.Instance,
            TimeProvider.System);

    public void Dispose()
    {
        try
        {
            if (!Directory.Exists(_repositoryPath))
            {
                return;
            }

            // Git marks objects read-only, which blocks a plain recursive delete.
            foreach (var file in Directory.EnumerateFiles(_repositoryPath, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_repositoryPath, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static Dictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>> Machine(
        params RegistryPolEntry[] entries) =>
        new() { [PolicyHive.Machine] = entries };

    private static RegistryPolEntry Setting(string name, uint value = 1) =>
        RegistryPolEntry.Dword(Key, name, value);

    private Task<string?> Record(
        IReadOnlyDictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>> contents,
        string summary = "a change",
        string name = "Test GPO") =>
        _history.RecordAsync(new GpoHistoryEntry(GpoId, name, contents, summary, @"FAKE\tester"));

    private string GpoFolder => Path.Combine(_repositoryPath, GpoId.ToString("D"));

    [Fact]
    public async Task Recording_creates_the_repository_on_first_use()
    {
        Assert.NotNull(await Record(Machine(Setting("A"))));

        Assert.True(Repository.IsValid(_repositoryPath));
        Assert.True(File.Exists(Path.Combine(_repositoryPath, "README.md")));
    }

    [Fact]
    public async Task The_readme_warns_that_the_repository_holds_domain_policy()
    {
        await Record(Machine(Setting("A")));

        var readme = await File.ReadAllTextAsync(Path.Combine(_repositoryPath, "README.md"));

        // DECISIONS.md D10: this must not be pushed anywhere.
        Assert.Contains("no remote", readme, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_repository_has_no_remote()
    {
        await Record(Machine(Setting("A")));

        using var repository = new Repository(_repositoryPath);

        Assert.Empty(repository.Network.Remotes);
    }

    [Fact]
    public async Task Settings_are_written_one_per_line_and_sorted()
    {
        // Sorted so a diff is a list of what changed rather than a reshuffle.
        await Record(Machine(Setting("Zebra"), Setting("Alpha"), Setting("Middle")));

        var lines = await File.ReadAllLinesAsync(Path.Combine(GpoFolder, "machine.txt"));

        Assert.Equal(3, lines.Length);
        Assert.Contains("Alpha", lines[0], StringComparison.Ordinal);
        Assert.Contains("Middle", lines[1], StringComparison.Ordinal);
        Assert.Contains("Zebra", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Values_are_rendered_readably()
    {
        await Record(Machine(RegistryPolEntry.String(Key, "Text", "hello")));

        var contents = await File.ReadAllTextAsync(Path.Combine(GpoFolder, "machine.txt"));

        Assert.Contains(@"Software\Policies\Edict\Text = [String] hello", contents, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_identical_snapshot_records_nothing()
    {
        // Otherwise every preview would add an empty commit.
        Assert.NotNull(await Record(Machine(Setting("A"))));
        Assert.Null(await Record(Machine(Setting("A"))));

        using var repository = new Repository(_repositoryPath);
        Assert.Single(repository.Commits);
    }

    [Fact]
    public async Task A_change_produces_a_diff_of_just_that_line()
    {
        // The whole point of the history: a readable diff.
        await Record(Machine(Setting("Kept"), Setting("Changed", 1)), "before");
        await Record(Machine(Setting("Kept"), Setting("Changed", 2)), "after");

        using var repository = new Repository(_repositoryPath);

        var commits = repository.Commits.Take(2).ToList();
        var patch = repository.Diff.Compare<Patch>(commits[1].Tree, commits[0].Tree);

        var changed = patch.Content.Split('\n')
            .Where(l => (l.StartsWith('+') || l.StartsWith('-')) && !l.StartsWith("+++") && !l.StartsWith("---"))
            .ToList();

        Assert.Equal(2, changed.Count);
        Assert.Contains(changed, l => l.StartsWith('-') && l.Contains("Changed = [Dword] 1", StringComparison.Ordinal));
        Assert.Contains(changed, l => l.StartsWith('+') && l.Contains("Changed = [Dword] 2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Emptying_a_hive_removes_its_file()
    {
        await Record(Machine(Setting("A")));
        await Record(new Dictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>>());

        Assert.False(File.Exists(Path.Combine(GpoFolder, "machine.txt")));
    }

    [Fact]
    public async Task The_commit_names_the_person_who_made_the_change()
    {
        await Record(Machine(Setting("A")));

        using var repository = new Repository(_repositoryPath);

        // Edict never impersonates, so the process identity is the honest author.
        Assert.Equal(@"FAKE\tester", repository.Commits.First().Author.Name);
    }

    [Fact]
    public async Task The_summary_becomes_the_commit_message()
    {
        await Record(Machine(Setting("A")), "Turned off multicast name resolution");

        using var repository = new Repository(_repositoryPath);

        Assert.Contains(
            "Turned off multicast name resolution",
            repository.Commits.First().Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task History_follows_the_gpo_through_a_rename()
    {
        // Folders are named by GUID, so renaming a GPO continues its history rather
        // than starting a new one.
        await Record(Machine(Setting("A")), name: "Original name");
        await Record(Machine(Setting("A"), Setting("B", 2)), name: "Renamed");

        // Excluding .git, which is a directory in the repository root too.
        var gpoFolders = Directory.EnumerateDirectories(_repositoryPath)
            .Where(d => Path.GetFileName(d) != ".git")
            .ToList();

        Assert.Single(gpoFolders);

        var gpo = await File.ReadAllTextAsync(Path.Combine(GpoFolder, "gpo.txt"));
        Assert.Contains("Renamed", gpo, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Both_hives_are_recorded_separately()
    {
        await Record(new Dictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>>
        {
            [PolicyHive.Machine] = [Setting("M")],
            [PolicyHive.User] = [Setting("U")],
        });

        Assert.True(File.Exists(Path.Combine(GpoFolder, "machine.txt")));
        Assert.True(File.Exists(Path.Combine(GpoFolder, "user.txt")));
    }

    [Fact]
    public async Task Recording_can_be_turned_off()
    {
        var disabled = new GpoHistory(
            Options.Create(new GpoHistoryOptions { RepositoryPath = _repositoryPath, Enabled = false }),
            NullLogger<GpoHistory>.Instance,
            TimeProvider.System);

        Assert.Null(await disabled.RecordAsync(
            new GpoHistoryEntry(GpoId, "Test", Machine(Setting("A")), "x", "y")));

        Assert.False(Directory.Exists(_repositoryPath));
    }

    [Fact]
    public async Task A_broken_repository_does_not_fail_the_write()
    {
        // A GPO changed correctly but not recorded is a worse-documented success,
        // not a failure. Throwing here would turn it into one after the fact.
        var path = Path.Combine(_repositoryPath, "blocked");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "not a directory");

        var broken = new GpoHistory(
            Options.Create(new GpoHistoryOptions { RepositoryPath = path }),
            NullLogger<GpoHistory>.Instance,
            TimeProvider.System);

        Assert.Null(await broken.RecordAsync(
            new GpoHistoryEntry(GpoId, "Test", Machine(Setting("A")), "x", "y")));
    }
}
