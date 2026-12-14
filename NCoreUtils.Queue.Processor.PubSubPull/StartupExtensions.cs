using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NCoreUtils.Google;
using NCoreUtils.Google.Cloud.Monitoring;
using NCoreUtils.Google.Cloud.PubSub;

namespace NCoreUtils.Queue;

internal static class StartupExtensions
{
    private sealed class OverrideHttpClientFactory(IHttpClientFactory factory, string gsutilsHttpConfigurationName)
        : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            return factory.CreateClient(name == GoogleCloudStorageUtils.HttpClientConfigurationName
                ? gsutilsHttpConfigurationName
                : name
            );
        }
    }

    public static IServiceCollection AddGoogleHttp(
        this IServiceCollection services,
        ServiceAccountCredentialData credentials,
        string httpConfigurationName)
    {
        services.TryAddTransient<InjectGoogleAccessTokenHandler>();
        services
            .AddGoogleCloudServiceAccount(credentials)
            .AddHttpClient(httpConfigurationName)
            .AddHttpMessageHandler<InjectGoogleAccessTokenHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .UseSocketsHttpHandler((handler, _) =>
            {
                handler.PooledConnectionLifetime = TimeSpan.FromHours(1);
                handler.PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5);
            });
        return services;
    }

    public static IServiceCollection AddImagesHttp(
        this IServiceCollection services,
        string httpConfigurationName)
    {
        services
            .AddHttpClient(httpConfigurationName)
            .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromMinutes(15))
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .UseSocketsHttpHandler((handler, _) =>
            {
                handler.PooledConnectionLifetime = TimeSpan.FromHours(1);
                handler.PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5);
            });
        return services;
    }

    public static IServiceCollection AddVideosHttp(
        this IServiceCollection services,
        string httpConfigurationName)
    {
        services
            .AddHttpClient(httpConfigurationName)
            .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromMinutes(120))
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .UseSocketsHttpHandler((handler, _) =>
            {
                handler.PooledConnectionLifetime = TimeSpan.FromHours(1);
                handler.PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5);
            });
        return services;
    }

    public static IServiceCollection AddConfiguredGoogleCloudStorageUtils(
        this IServiceCollection services,
        string httpConfigurationName)
        => services.AddSingleton(serviceProvider => new GoogleCloudStorageUtils(
            httpClientFactory: new OverrideHttpClientFactory(
                serviceProvider.GetRequiredService<IHttpClientFactory>(),
                httpConfigurationName
            )
        ));

    public static IServiceCollection AddConfiguredGoogleCloudPubSubClient(
        this IServiceCollection services,
        string httpConfigurationName)
        => services.AddPubSubV1ApiClient(
            ServiceCollectionGoogleCloudPubSubServiceAccountExtensions.DefaultGoogleCloudPubSubServiceEndpoint,
            httpConfigurationName
        );

    public static IServiceCollection AddConfiguredGoogleCloudMonitoringClient(
        this IServiceCollection services,
        string httpConfigurationName)
        => services.AddMonitoringV3ApiClient(
            ServiceCollectionGoogleCloudMonitoringServiceAccountExtensions.DefaultGoogleCloudMonitoringServiceEndpoint,
            httpConfigurationName
        );
}