using System.Text;
using Edict.Policy;
using LibGit2Sharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Edict.GroupPolicy;

public sealed class GpoHistoryOptions
{
    public const string SectionName = "History";

    /// <summary>
    /// The git repository holding the readable record of every GPO Edict has
    /// touched. Local only, and given no remote: it contains real domain policy.
    /// See DECISIONS.md D10.
    /// </summary>
    public string RepositoryPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Edict",
        "history");

    /// <summary>Set false to skip recording entirely, for a machine where git is unwanted.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>One snapshot of a GPO's Administrative Template settings.</summary>
public sealed record GpoHistoryEntry(
    Guid GpoId,
    string DisplayName,
    IReadOnlyDictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>> Contents,
    string Summary,
    string Author);

public interface IGpoHistory
{
    /// <summary>
    /// Records a snapshot. Returns the commit id, or null when nothing changed or
    /// recording is disabled.
    /// </summary>
    Task<string?> RecordAsync(GpoHistoryEntry entry, CancellationToken cancellationToken = default);
}

/// <summary>
/// A git-backed record of what each GPO contained, written before and after every
/// change.
/// </summary>
/// <remarks>
/// <para>
/// The brief requires the pre-write backup to be committed. What gets committed is
/// a <i>readable rendering</i> — one sorted line per registry value — rather than
/// the raw backup folder, because the point of the history is a diff a person can
/// read. `registry.pol` is binary and its enclosing folder is named for a fresh
/// GUID each time, so committing it would produce a repository that grows without
/// ever diffing usefully.
/// </para>
/// <para>
/// The raw backups remain on disk, timestamped, and every commit message names the
/// one it came from. So the history answers "what changed and when", and the
/// backup folder answers "put it back".
/// </para>
/// <para>
/// Failures here never fail a write. A GPO that was changed correctly but not
/// recorded is a worse-documented success, not a failure; throwing would turn it
/// into one after the fact.
/// </para>
/// </remarks>
public sealed class GpoHistory : IGpoHistory
{
    private readonly GpoHistoryOptions _options;
    private readonly ILogger<GpoHistory> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public GpoHistory(
        IOptions<GpoHistoryOptions> options,
        ILogger<GpoHistory> logger,
        TimeProvider time)
    {
        _options = options.Value;
        _logger = logger;
        _time = time;
    }

    public async Task<string?> RecordAsync(
        GpoHistoryEntry entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (!_options.Enabled)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return Record(entry);
        }
        catch (Exception ex)
        {
            // Deliberately swallowed: see the note on this class.
            _logger.LogError(
                ex,
                "Could not record '{DisplayName}' in the history repository at {Path}. " +
                "The change itself is unaffected.",
                entry.DisplayName,
                _options.RepositoryPath);

            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private string? Record(GpoHistoryEntry entry)
    {
        var repositoryPath = EnsureRepository();

        var folder = Path.Combine(repositoryPath, FolderNameFor(entry.GpoId));
        Directory.CreateDirectory(folder);

        File.WriteAllText(Path.Combine(folder, "gpo.txt"), DescribeGpo(entry), Encoding.UTF8);

        foreach (var hive in (PolicyHive[])[PolicyHive.Machine, PolicyHive.User])
        {
            var path = Path.Combine(folder, $"{hive.ToString().ToLowerInvariant()}.txt");

            var entries = entry.Contents.TryGetValue(hive, out var values) ? values : [];

            if (entries.Count == 0)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                continue;
            }

            File.WriteAllText(path, Render(entries), Encoding.UTF8);
        }

        using var repository = new Repository(repositoryPath);

        Commands.Stage(repository, "*");

        if (!repository.RetrieveStatus().IsDirty)
        {
            _logger.LogDebug("'{DisplayName}' is unchanged; nothing to record.", entry.DisplayName);
            return null;
        }

        // The author is the account Edict runs as, which is the person who made the
        // change — Edict never impersonates (D12), so this is truthful.
        var signature = new Signature(
            entry.Author,
            $"{entry.Author.Replace('\\', '_')}@edict.local",
            _time.GetUtcNow());

        var commit = repository.Commit(entry.Summary, signature, signature);

        _logger.LogInformation(
            "Recorded '{DisplayName}' as {Commit}",
            entry.DisplayName,
            commit.Sha[..7]);

        return commit.Sha;
    }

    private string EnsureRepository()
    {
        var path = _options.RepositoryPath;

        Directory.CreateDirectory(path);

        if (!Repository.IsValid(path))
        {
            Repository.Init(path);

            File.WriteAllText(
                Path.Combine(path, "README.md"),
                """
                # Edict GPO history

                A readable record of what each Group Policy Object contained, written
                before and after every change Edict makes.

                One folder per GPO. `machine.txt` and `user.txt` list the Administrative
                Template registry values, one per line and sorted, so `git diff` shows
                what actually changed.

                This is not a backup. The restorable backup folders live alongside this
                repository, and each commit message names the one it came from.

                **This repository holds real domain policy. It is deliberately local and
                has no remote.**
                """,
                Encoding.UTF8);

            _logger.LogInformation("Created the history repository at {Path}", path);
        }

        return path;
    }

    /// <summary>
    /// Named by GUID rather than display name: a GPO can be renamed, and the history
    /// should follow the object rather than fragmenting into a new folder.
    /// </summary>
    private static string FolderNameFor(Guid gpoId) => gpoId.ToString("D");

    private static string DescribeGpo(GpoHistoryEntry entry) =>
        $"""
         name: {entry.DisplayName}
         id:   {entry.GpoId:B}

         """;

    /// <summary>
    /// One value per line, sorted, so a diff is a list of what changed rather than
    /// an unreadable reshuffle.
    /// </summary>
    private static string Render(IReadOnlyList<RegistryPolEntry> entries)
    {
        var builder = new StringBuilder();

        foreach (var entry in entries
            .OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.ValueName, StringComparer.OrdinalIgnoreCase))
        {
            builder
                .Append(entry.Key).Append('\\').Append(entry.ValueName)
                .Append(" = [").Append(entry.Type).Append("] ")
                .AppendLine(entry.DescribeValue());
        }

        return builder.ToString();
    }
}
