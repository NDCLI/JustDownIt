using JustDownIt.Core.Abstractions;
using JustDownIt.Data.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace JustDownIt.Data;

public static class DataServiceCollectionExtensions
{
    public static IServiceCollection AddJustDownItData(this IServiceCollection services, string databasePath)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        services.AddSingleton(new SqliteConnectionFactory(databasePath));
        services.AddSingleton<DatabaseMigrator>();
        services.AddSingleton<IDownloadRepository, DownloadRepository>();
        services.AddSingleton<IQueueRepository, QueueRepository>();
        services.AddSingleton<ICategoryRuleRepository, CategoryRuleRepository>();
        services.AddSingleton<ISettingsRepository, SettingsRepository>();

        return services;
    }
}
