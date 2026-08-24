using System.Diagnostics;
using System.Text.Json;
using Edict.Admx.Model;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Edict.Data;

public sealed record CatalogStatus(
    bool IsPopulated,
    DateTimeOffset? RefreshedAt,
    string? SourcePath,
    bool IsCentralStore,
    string? Language,
    int PolicyCount,
    int CategoryCount,
    IReadOnlyList<CatalogProblem> Problems);

public sealed record PolicySearchResult(
    string Id,
    string DisplayName,
    string CategoryPath,
    string? SupportedOn,
    string PolicyClass,
    string RegistryKey,
    string? ValueName,
    int ElementCount,
    string? ExplainSnippet);

/// <summary>
/// The SQLite-backed policy catalogue: a cache of the ADMX store on disk, with a
/// full-text index over names, explain text, category paths and registry values.
///
/// Search is the point of this slice, so it uses SQLite's FTS5 with BM25 ranking
/// rather than LIKE — matching a phrase in explain text across three and a half
/// thousand settings is exactly what LIKE is bad at.
/// </summary>
public sealed class PolicyCatalogStore
{
    private const string FtsTable = "PolicySearch";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly IDbContextFactory<EdictDbContext> _factory;
    private readonly ILogger<PolicyCatalogStore> _logger;

    public PolicyCatalogStore(
        IDbContextFactory<EdictDbContext> factory,
        ILogger<PolicyCatalogStore> logger)
    {
        _factory = factory;
        _logger = logger;
    }

    /// <summary>
    /// Creates the database if needed. Because this is a cache of files on disk, a
    /// schema version mismatch is resolved by discarding and rebuilding rather than
    /// by migrating — there is nothing here that cannot be regenerated.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _factory.CreateDbContextAsync(cancellationToken);

        var existingVersion = await ReadSchemaVersionAsync(context, cancellationToken);

        if (existingVersion != 0 && existingVersion != EdictDbContext.SchemaVersion)
        {
            _logger.LogInformation(
                "Catalog cache is schema version {Existing}; rebuilding for version {Current}.",
                existingVersion,
                EdictDbContext.SchemaVersion);

            // Microsoft.Data.Sqlite pools connections, and a pooled handle keeps the
            // file open even after the context that opened it is gone — so deleting
            // fails with "the process cannot access the file". Release them first.
            SqliteConnection.ClearAllPools();

            try
            {
                await context.Database.EnsureDeletedAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"The settings catalog at '{context.Database.GetConnectionString()}' is from an " +
                    $"older version and must be rebuilt, but it could not be deleted: {ex.Message} " +
                    "Stop Edict, delete the file, and start it again.",
                    ex);
            }
        }

        await context.Database.EnsureCreatedAsync(cancellationToken);
        await CreateSearchTableAsync(context, cancellationToken);
        await WriteSchemaVersionAsync(context, cancellationToken);
    }

    /// <summary>
    /// Replaces the cached catalogue wholesale, inside a transaction. A partially
    /// refreshed catalogue would be worse than a stale one, so this is all or nothing.
    /// </summary>
    public async Task RefreshAsync(PolicyCatalog catalog, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        await using var context = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        await context.Database.ExecuteSqlRawAsync($"DELETE FROM {FtsTable};", cancellationToken);
        await context.Policies.ExecuteDeleteAsync(cancellationToken);
        await context.Categories.ExecuteDeleteAsync(cancellationToken);
        await context.CatalogMetadata.ExecuteDeleteAsync(cancellationToken);

        var policyCountsByPath = catalog.Policies
            .GroupBy(p => p.CategoryPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        // Change tracking over thousands of inserts is pure overhead here.
        context.ChangeTracker.AutoDetectChangesEnabled = false;

        context.Policies.AddRange(catalog.Policies.Select(ToRecord));

        context.Categories.AddRange(catalog.Categories.Select(c => new CategoryRecord
        {
            Id = c.Id,
            DisplayName = c.DisplayName,
            Path = c.Path,
            ParentId = c.ParentId,
            PolicyCount = policyCountsByPath.GetValueOrDefault(c.Path),
        }));

        var problems = catalog.Problems;

        context.CatalogMetadata.Add(new CatalogMetadata
        {
            Id = 1,
            RefreshedAt = DateTimeOffset.UtcNow,
            SourcePath = catalog.SourcePath,
            IsCentralStore = catalog.IsCentralStore,
            Language = catalog.Language,
            PolicyCount = catalog.Policies.Count,
            CategoryCount = catalog.Categories.Count,
            WarningCount = problems.Count(p => p.Severity == CatalogProblemSeverity.Warning),
            ErrorCount = problems.Count(p => p.Severity == CatalogProblemSeverity.Error),
            ProblemsJson = JsonSerializer.Serialize(problems, Json),
        });

        await context.SaveChangesAsync(cancellationToken);

        // Populate the index from the table we just wrote, rather than round-tripping
        // every row through the application again.
        await context.Database.ExecuteSqlRawAsync(
            $"""
             INSERT INTO {FtsTable} (Id, DisplayName, Keywords, ExplainText, CategoryPath, Registry)
             SELECT Id,
                    DisplayName,
                    Keywords,
                    COALESCE(ExplainText, ''),
                    CategoryPath,
                    RegistryKey || ' ' || COALESCE(ValueName, '')
             FROM Policies;
             """,
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        _logger.LogInformation(
            "Cached {PolicyCount} policies and {CategoryCount} categories from {Source} in {ElapsedMs} ms",
            catalog.Policies.Count,
            catalog.Categories.Count,
            catalog.SourcePath,
            stopwatch.ElapsedMilliseconds);
    }

    /// <summary>
    /// Full-text search ranked by BM25, weighted so a display-name hit outranks a
    /// mention buried in explain text. An empty query lists alphabetically, so the
    /// page is useful before anything is typed.
    /// </summary>
    public async Task<IReadOnlyList<PolicySearchResult>> SearchAsync(
        string? query,
        string? categoryPath = null,
        string? policyClass = null,
        int take = 100,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _factory.CreateDbContextAsync(cancellationToken);
        var connection = (SqliteConnection)context.Database.GetDbConnection();

        await connection.OpenAsync(cancellationToken);

        var match = SearchText.BuildMatchExpression(query);

        await using var command = connection.CreateCommand();

        var filters = string.Empty;

        if (!string.IsNullOrWhiteSpace(categoryPath))
        {
            filters += " AND p.CategoryPath = $category";
            command.Parameters.AddWithValue("$category", categoryPath);
        }

        if (!string.IsNullOrWhiteSpace(policyClass))
        {
            // "Both" policies are offered under either half, so a Machine filter must
            // include them or the operator silently loses a third of the catalogue.
            filters += " AND (p.PolicyClass = $class OR p.PolicyClass = 'Both')";
            command.Parameters.AddWithValue("$class", policyClass);
        }

        if (match is null)
        {
            command.CommandText =
                $"""
                 SELECT p.Id, p.DisplayName, p.CategoryPath, p.SupportedOn, p.PolicyClass,
                        p.RegistryKey, p.ValueName, p.ElementCount, NULL
                 FROM Policies p
                 WHERE 1 = 1{filters}
                 ORDER BY p.DisplayName COLLATE NOCASE
                 LIMIT $take;
                 """;
        }
        else
        {
            // Column weights, in the order the FTS table declares them. A name match is
            // worth far more than an explain-text match, which is otherwise so much
            // longer that BM25 favours it.
            command.CommandText =
                $"""
                 SELECT p.Id, p.DisplayName, p.CategoryPath, p.SupportedOn, p.PolicyClass,
                        p.RegistryKey, p.ValueName, p.ElementCount,
                        snippet({FtsTable}, 3, '', '', '…', 12)
                 FROM {FtsTable} s
                 JOIN Policies p ON p.Id = s.Id
                 WHERE {FtsTable} MATCH $match{filters}
                 ORDER BY bm25({FtsTable}, 0.0, 12.0, 6.0, 1.0, 3.0, 4.0)
                 LIMIT $take;
                 """;

            command.Parameters.AddWithValue("$match", match);
        }

        command.Parameters.AddWithValue("$take", take);

        var results = new List<PolicySearchResult>();

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new PolicySearchResult(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetInt32(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return results;
    }

    public async Task<PolicyDefinition?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var context = await _factory.CreateDbContextAsync(cancellationToken);

        var record = await context.Policies
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

        return record is null
            ? null
            : JsonSerializer.Deserialize<PolicyDefinition>(record.DetailJson, Json);
    }

    /// <summary>
    /// Every policy definition. Needed to work out which settings a GPO's registry
    /// values represent, which cannot be narrowed in advance: an element may write
    /// under a key quite different from its policy's.
    /// </summary>
    public async Task<IReadOnlyList<PolicyDefinition>> GetAllAsync(
        CancellationToken cancellationToken = default)
    {
        await using var context = await _factory.CreateDbContextAsync(cancellationToken);

        var details = await context.Policies
            .AsNoTracking()
            .Select(p => p.DetailJson)
            .ToListAsync(cancellationToken);

        var policies = new List<PolicyDefinition>(details.Count);

        foreach (var json in details)
        {
            if (JsonSerializer.Deserialize<PolicyDefinition>(json, Json) is { } policy)
            {
                policies.Add(policy);
            }
        }

        return policies;
    }

    public async Task<IReadOnlyList<CategoryRecord>> GetCategoriesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var context = await _factory.CreateDbContextAsync(cancellationToken);

        return await context.Categories
            .AsNoTracking()
            .Where(c => c.PolicyCount > 0)
            .OrderBy(c => c.Path)
            .ToListAsync(cancellationToken);
    }

    public async Task<CatalogStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _factory.CreateDbContextAsync(cancellationToken);

        var metadata = await context.CatalogMetadata
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);

        if (metadata is null)
        {
            return new CatalogStatus(false, null, null, false, null, 0, 0, []);
        }

        var problems = JsonSerializer.Deserialize<List<CatalogProblem>>(metadata.ProblemsJson, Json) ?? [];

        return new CatalogStatus(
            metadata.PolicyCount > 0,
            metadata.RefreshedAt,
            metadata.SourcePath,
            metadata.IsCentralStore,
            metadata.Language,
            metadata.PolicyCount,
            metadata.CategoryCount,
            problems);
    }

    private static PolicyRecord ToRecord(PolicyDefinition policy) => new()
    {
        Id = policy.Id,
        Name = policy.Name,
        Namespace = policy.Namespace,
        DisplayName = policy.DisplayName,
        ExplainText = policy.ExplainText,
        CategoryPath = policy.CategoryPath,
        SupportedOn = policy.SupportedOn,
        PolicyClass = policy.Class.ToString(),
        RegistryKey = policy.RegistryKey,
        ValueName = policy.ValueName,
        SourceFile = policy.SourceFile,
        ElementCount = policy.Elements.Count,
        Keywords = SearchText.BuildKeywords(
            policy.Name,
            policy.ValueName,
            policy.RegistryKey,
            policy.Elements.SelectMany(e => new[] { e.ValueName, e.RegistryKey })
                .Concat(policy.EnabledList.Select(w => w.ValueName))
                .Concat(policy.DisabledList.Select(w => w.ValueName))),
        DetailJson = JsonSerializer.Serialize(policy, Json),
    };

    private static async Task CreateSearchTableAsync(EdictDbContext context, CancellationToken cancellationToken)
    {
        // Contentless would save space, but we want snippet() over explain text and a
        // rebuildable index; storing the text is the simpler, more predictable choice.
        await context.Database.ExecuteSqlRawAsync(
            $"""
             CREATE VIRTUAL TABLE IF NOT EXISTS {FtsTable} USING fts5 (
                 Id UNINDEXED,
                 DisplayName,
                 Keywords,
                 ExplainText,
                 CategoryPath,
                 Registry,
                 tokenize = 'porter unicode61'
             );
             """,
            cancellationToken);
    }

    private static async Task<int> ReadSchemaVersionAsync(
        EdictDbContext context,
        CancellationToken cancellationToken)
    {
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";

        var value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task WriteSchemaVersionAsync(
        EdictDbContext context,
        CancellationToken cancellationToken) =>
        await context.Database.ExecuteSqlRawAsync(
            $"PRAGMA user_version = {EdictDbContext.SchemaVersion};",
            cancellationToken);
}
