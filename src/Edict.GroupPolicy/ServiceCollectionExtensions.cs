using Edict.GroupPolicy.PowerShell;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Edict.GroupPolicy;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddGroupPolicyGateway(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<GroupPolicyOptions>(
            configuration.GetSection(GroupPolicyOptions.SectionName));

        services.Configure<GpoWriteOptions>(
            configuration.GetSection(GpoWriteOptions.SectionName));

        services.Configure<GpoHistoryOptions>(
            configuration.GetSection(GpoHistoryOptions.SectionName));

        services.Configure<RecipeStoreOptions>(
            configuration.GetSection(RecipeStoreOptions.SectionName));

        services.TryAddTimeProvider();
        services.AddSingleton<PowerShellRunner>();
        services.AddSingleton<IGroupPolicyGateway, PowerShellGroupPolicyGateway>();
        services.AddSingleton<IGpoHistory, GpoHistory>();
        services.AddSingleton<IGpoHistoryReader, GpoHistoryReader>();
        services.AddSingleton<IBackupCatalog, BackupCatalog>();
        services.AddSingleton<GpoWriteService>();
        services.AddSingleton<IRecipeStore, RecipeStore>();

        return services;
    }

    private static void TryAddTimeProvider(this IServiceCollection services)
    {
        if (services.All(d => d.ServiceType != typeof(TimeProvider)))
        {
            services.AddSingleton(TimeProvider.System);
        }
    }
}
