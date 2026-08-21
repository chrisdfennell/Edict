using Microsoft.EntityFrameworkCore;

namespace Edict.Data;

public sealed class EdictDbContext(DbContextOptions<EdictDbContext> options) : DbContext(options)
{
    /// <summary>
    /// Bumped whenever the cached schema changes. The catalog is a cache of files on
    /// disk, so a mismatch is resolved by rebuilding rather than by migrating.
    /// </summary>
    public const int SchemaVersion = 1;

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
