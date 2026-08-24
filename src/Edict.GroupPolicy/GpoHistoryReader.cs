using LibGit2Sharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Edict.GroupPolicy;

/// <summary>One recorded change, as it appears in the timeline.</summary>
public sealed record HistoryEntry(
    string Sha,
    string ShortSha,
    string Summary,
    string Message,
    string Author,
    DateTimeOffset When,
    IReadOnlyList<Guid> GpoIds,
    IReadOnlyList<string> GpoNames);

public enum DiffMarker
{
    Context,
    Added,
    Removed,
}

public sealed record HistoryDiffLine(DiffMarker Marker, string Text);

public sealed record HistoryFileDiff(string Path, IReadOnlyList<HistoryDiffLine> Lines);

public sealed record HistoryDiff(
    string Sha,
    string Summary,
    string Author,
    DateTimeOffset When,
    IReadOnlyList<HistoryFileDiff> Files);

public interface IGpoHistoryReader
{
    bool IsAvailable { get; }

    Task<IReadOnlyList<HistoryEntry>> GetTimelineAsync(
        Guid? gpoId = null,
        int take = 200,
        CancellationToken cancellationToken = default);

    Task<HistoryDiff?> GetDiffAsync(string sha, CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads the git-backed history as a browsable timeline.
/// </summary>
/// <remarks>
/// The thing GPMC has never had: what changed, when, by whom, with a diff a person
/// can read. It works because <see cref="GpoHistory"/> commits a sorted, one
/// value per line rendering rather than the raw binary backup — see D24.
/// </remarks>
public sealed class GpoHistoryReader : IGpoHistoryReader
{
    private readonly GpoHistoryOptions _options;
    private readonly ILogger<GpoHistoryReader> _logger;

    public GpoHistoryReader(IOptions<GpoHistoryOptions> options, ILogger<GpoHistoryReader> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public bool IsAvailable =>
        _options.Enabled
        && Directory.Exists(_options.RepositoryPath)
        && Repository.IsValid(_options.RepositoryPath);

    public Task<IReadOnlyList<HistoryEntry>> GetTimelineAsync(
        Guid? gpoId = null,
        int take = 200,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
        {
            return Task.FromResult<IReadOnlyList<HistoryEntry>>([]);
        }

        try
        {
            using var repository = new Repository(_options.RepositoryPath);

            var entries = new List<HistoryEntry>();

            foreach (var commit in repository.Commits)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var touched = TouchedGpos(repository, commit);

                if (gpoId is { } wanted && !touched.Contains(wanted))
                {
                    continue;
                }

                entries.Add(new HistoryEntry(
                    commit.Sha,
                    commit.Sha[..7],
                    FirstLine(commit.Message),
                    commit.Message,
                    commit.Author.Name,
                    commit.Author.When,
                    [.. touched],
                    [.. NamesOf(repository, commit, touched)]));

                if (entries.Count >= take)
                {
                    break;
                }
            }

            return Task.FromResult<IReadOnlyList<HistoryEntry>>(entries);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read the history repository at {Path}", _options.RepositoryPath);
            return Task.FromResult<IReadOnlyList<HistoryEntry>>([]);
        }
    }

    public Task<HistoryDiff?> GetDiffAsync(string sha, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
        {
            return Task.FromResult<HistoryDiff?>(null);
        }

        try
        {
            using var repository = new Repository(_options.RepositoryPath);

            if (repository.Lookup<Commit>(sha) is not { } commit)
            {
                return Task.FromResult<HistoryDiff?>(null);
            }

            // The first commit has no parent, so it is compared against nothing and
            // every line reads as an addition — which is what it is.
            var parent = commit.Parents.FirstOrDefault();

            var patch = repository.Diff.Compare<Patch>(parent?.Tree, commit.Tree);

            var files = patch
                .Where(change => !change.Path.EndsWith("README.md", StringComparison.OrdinalIgnoreCase))
                .Select(change => new HistoryFileDiff(change.Path, ParseHunk(change.Patch)))
                .Where(file => file.Lines.Count > 0)
                .ToList();

            return Task.FromResult<HistoryDiff?>(new HistoryDiff(
                commit.Sha,
                FirstLine(commit.Message),
                commit.Author.Name,
                commit.Author.When,
                files));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read commit {Sha}", sha);
            return Task.FromResult<HistoryDiff?>(null);
        }
    }

    /// <summary>
    /// Turns a unified patch into lines the UI can colour, dropping the headers and
    /// hunk markers that mean nothing to someone reading a policy change.
    /// </summary>
    private static List<HistoryDiffLine> ParseHunk(string patch)
    {
        var lines = new List<HistoryDiffLine>();

        foreach (var line in patch.Split('\n'))
        {
            var text = line.TrimEnd('\r');

            if (text.Length == 0
                || text.StartsWith("diff --git", StringComparison.Ordinal)
                || text.StartsWith("index ", StringComparison.Ordinal)
                || text.StartsWith("+++", StringComparison.Ordinal)
                || text.StartsWith("---", StringComparison.Ordinal)
                || text.StartsWith("new file", StringComparison.Ordinal)
                || text.StartsWith("deleted file", StringComparison.Ordinal)
                || text.StartsWith("@@", StringComparison.Ordinal)
                || text.StartsWith("\\ No newline", StringComparison.Ordinal))
            {
                continue;
            }

            var marker = text[0] switch
            {
                '+' => DiffMarker.Added,
                '-' => DiffMarker.Removed,
                _ => DiffMarker.Context,
            };

            lines.Add(new HistoryDiffLine(marker, text[1..]));
        }

        return lines;
    }

    /// <summary>The GPOs a commit touched, taken from the folder names it changed.</summary>
    private static HashSet<Guid> TouchedGpos(Repository repository, Commit commit)
    {
        var touched = new HashSet<Guid>();

        var parent = commit.Parents.FirstOrDefault();
        var changes = repository.Diff.Compare<TreeChanges>(parent?.Tree, commit.Tree);

        foreach (var change in changes)
        {
            var folder = change.Path.Split('/', '\\')[0];

            if (Guid.TryParse(folder, out var id))
            {
                touched.Add(id);
            }
        }

        return touched;
    }

    /// <summary>
    /// Reads each touched GPO's name as it was at that commit, so the timeline shows
    /// what the GPO was called then rather than what it is called now.
    /// </summary>
    private static List<string> NamesOf(Repository repository, Commit commit, HashSet<Guid> gpoIds)
    {
        var names = new List<string>();

        foreach (var id in gpoIds)
        {
            var path = $"{id:D}/gpo.txt";

            if (commit[path]?.Target is not Blob blob)
            {
                continue;
            }

            var line = blob.GetContentText()
                .Split('\n')
                .FirstOrDefault(l => l.StartsWith("name:", StringComparison.OrdinalIgnoreCase));

            names.Add(line is null ? id.ToString("B") : line["name:".Length..].Trim());
        }

        return names;
    }

    private static string FirstLine(string message)
    {
        var index = message.IndexOf('\n');
        return (index < 0 ? message : message[..index]).Trim();
    }
}
