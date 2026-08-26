using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Edict.GroupPolicy;

/// <summary>One backup on disk that a GPO could be put back to.</summary>
/// <param name="Purpose">
/// Why the backup was taken — "before" for the mandatory pre-write backup, which
/// is the one an operator almost always wants.
/// </param>
public sealed record RestorePoint(
    Guid GpoId,
    string GpoDisplayName,
    Guid BackupId,
    string Path,
    DateTimeOffset TakenAt,
    string Purpose,
    string Author,
    string? Note);

public interface IBackupCatalog
{
    /// <summary>Every restore point for one GPO, newest first.</summary>
    Task<IReadOnlyList<RestorePoint>> ForGpoAsync(Guid gpoId, CancellationToken cancellationToken = default);

    /// <summary>Records that a backup folder holds a restorable copy of a GPO.</summary>
    Task WriteAsync(RestorePoint point, CancellationToken cancellationToken = default);
}

/// <summary>
/// Finds the backups Edict has taken, so a GPO can be put back to one of them.
/// </summary>
/// <remarks>
/// <para>
/// DECISIONS.md D24 says the history repository answers "what changed and when"
/// and the backup folder answers "put it back". This is the half that reads the
/// backup folders.
/// </para>
/// <para>
/// Each folder gets a small <c>edict-backup.json</c> written beside the backup
/// recording which GPO it came from and when. That metadata is <em>ours</em>
/// rather than read out of Microsoft's <c>Backup.xml</c>: no real Backup.xml has
/// been captured and read here, and four assumptions taken from documentation
/// have already been wrong. Authoring a file we define is not a guess.
/// </para>
/// <para>
/// The consequence is that backups taken before this existed are not listed. They
/// are still on disk and can be imported by hand; they simply have nothing saying
/// which GPO they belong to.
/// </para>
/// </remarks>
public sealed class BackupCatalog : IBackupCatalog
{
    public const string MetadataFileName = "edict-backup.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly GpoWriteOptions _options;
    private readonly ILogger<BackupCatalog> _logger;

    public BackupCatalog(IOptions<GpoWriteOptions> options, ILogger<BackupCatalog> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public Task<IReadOnlyList<RestorePoint>> ForGpoAsync(
        Guid gpoId,
        CancellationToken cancellationToken = default)
    {
        var points = new List<RestorePoint>();

        if (!Directory.Exists(_options.WorkingDirectory))
        {
            return Task.FromResult<IReadOnlyList<RestorePoint>>(points);
        }

        foreach (var folder in Directory.EnumerateDirectories(_options.WorkingDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (Read(folder) is { } point && point.GpoId == gpoId)
            {
                points.Add(point);
            }
        }

        // The folder name is timestamp-prefixed, which breaks ties when two backups
        // share a moment and gives a stable order even where the domain reports a
        // coarse or missing backup time.
        return Task.FromResult<IReadOnlyList<RestorePoint>>(
            [.. points
                .OrderByDescending(p => p.TakenAt)
                .ThenByDescending(p => p.Path, StringComparer.OrdinalIgnoreCase)]);
    }

    public async Task WriteAsync(RestorePoint point, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(point);

        try
        {
            var document = new BackupMetadata
            {
                Folder = point.Path,
                GpoId = point.GpoId.ToString(),
                GpoDisplayName = point.GpoDisplayName,
                BackupId = point.BackupId.ToString(),
                TakenAt = point.TakenAt.ToString("o"),
                Purpose = point.Purpose,
                Author = point.Author,
                Note = point.Note,
            };

            await File.WriteAllTextAsync(
                System.IO.Path.Combine(point.Path, MetadataFileName),
                JsonSerializer.Serialize(document, Options),
                new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A backup that was taken but not indexed is still a backup, and the
            // write it belongs to must not fail because of a sidecar file.
            _logger.LogWarning(
                ex,
                "Could not record restore point metadata in {Path}. The backup itself is unaffected.",
                point.Path);
        }
    }

    private RestorePoint? Read(string folder)
    {
        var file = System.IO.Path.Combine(folder, MetadataFileName);

        if (!File.Exists(file))
        {
            return null;
        }

        try
        {
            var document = JsonSerializer.Deserialize<BackupMetadata>(File.ReadAllText(file), Options);

            if (document is null
                || !Guid.TryParse(document.GpoId, out var gpoId)
                || !Guid.TryParse(document.BackupId, out var backupId))
            {
                return null;
            }

            // Applying a write copies the whole working folder, sidecar included, so
            // the same metadata turns up in folders that are not restore points. The
            // folder it names is the one it belongs to; a copy names somewhere else.
            if (document.Folder is { Length: > 0 } origin
                && !string.Equals(
                    System.IO.Path.TrimEndingDirectorySeparator(origin),
                    System.IO.Path.TrimEndingDirectorySeparator(folder),
                    StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // A folder whose backup is gone cannot be restored from, so listing it
            // would only offer something that fails at the point of no return.
            if (!Directory.EnumerateDirectories(folder).Any())
            {
                return null;
            }

            return new RestorePoint(
                gpoId,
                document.GpoDisplayName ?? "(unnamed)",
                backupId,
                folder,
                DateTimeOffset.TryParse(document.TakenAt, out var takenAt) ? takenAt : default,
                document.Purpose ?? "unknown",
                document.Author ?? "unknown",
                document.Note);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger.LogWarning(ex, "Could not read restore point metadata in {Folder}", folder);
            return null;
        }
    }

    private sealed class BackupMetadata
    {
        /// <summary>The folder this metadata was written into, so copies are ignored.</summary>
        public string? Folder { get; set; }

        public string? GpoId { get; set; }
        public string? GpoDisplayName { get; set; }
        public string? BackupId { get; set; }
        public string? TakenAt { get; set; }
        public string? Purpose { get; set; }
        public string? Author { get; set; }
        public string? Note { get; set; }
    }
}
