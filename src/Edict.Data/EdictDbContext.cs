using Microsoft.EntityFrameworkCore;

namespace Edict.Data;

public sealed class EdictDbContext(DbContextOptions<EdictDbContext> options) : DbContext(options)
{
    /// <summary>
    /// Bumped whenever the cached shape changes. The catalog is a cache of files on
    /// disk, so a mismatch is resolved by rebuilding rather than by migrating.
    ///
    /// This includes the serialised <c>PolicyDefinition</c>, which is stored as JSON.
    /// Version 2 added the element and enum constructs (trueValue, falseValue,
    /// storeAsText, valueList) that the emitter needs; a version 1 cache lacks them,
    /// and reading one produced a null reference rather than a rebuild.
    /// </summary>
    public const int SchemaVersion = 2;

    public DbSet<PolicyRecord> Policies => Set<PolicyRecord>();

    public DbSet<CategoryRecord> Categories => Set<CategoryRecord>();

    public DbSet<CatalogMetadata> CatalogMetadata => Set<CatalogMetadata>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PolicyRecord>(entity =>
        {
            entity.HasKey(p => p.Id);
            entity.HasIndex(p => p.CategoryPath);
            entity.HasIndex(p => p.PolicyClass);
            entity.HasIndex(p => p.DisplayName);
        });

        modelBuilder.Entity<CategoryRecord>(entity =>
        {
            entity.HasKey(c => c.Id);
            entity.HasIndex(c => c.Path);
        });

        modelBuilder.Entity<CatalogMetadata>(entity => entity.HasKey(m => m.Id));
    }
}
