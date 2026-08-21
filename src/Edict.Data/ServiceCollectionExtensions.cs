using Edict.Admx;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Edict.Data;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPolicyCatalog(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<CatalogOptions>(configuration.GetSection(CatalogOptions.SectionName));

        services.AddDbContextFactory<EdictDbContext>((provider, builder) =>
        {
            var options = provider.GetRequiredService<IOptions<CatalogOptions>>().Value;

            var directory = Path.GetDirectoryName(options.DatabasePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            builder.UseSqlite($"Data Source={options.DatabasePath}");
        });

        services.AddSingleton<PolicyDefinitionsLoader>();
        services.AddSingleton<PolicyCatalogStore>();
        services.AddSingleton<CatalogRefreshService>();

        return services;
    }
}
