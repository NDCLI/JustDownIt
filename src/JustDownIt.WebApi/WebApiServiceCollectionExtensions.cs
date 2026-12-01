using JustDownIt.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace JustDownIt.WebApi;

public static class WebApiServiceCollectionExtensions
{
    public static IServiceCollection AddJustDownItWebApi(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IRemoteWebHostService, RemoteWebHostService>();
        return services;
    }
}
