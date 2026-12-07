using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Provides extension methods for registering API-layer services.
/// </summary>
public static class DependencyInjection
{
    /// <summary>
    /// The default OpenAPI document name.
    /// </summary>
    public const string DefaultDocumentName = "v1";

    /// <summary>
    /// The name of the readiness health check that <see cref="AddTrafficDrain(IServiceCollection)"/> registers.
    /// </summary>
    public const string TrafficDrainHealthCheckName = "traffic-drain";

    private const string ReadyTag = "ready";
    private const string KubernetesServiceHostKey = "KUBERNETES_SERVICE_HOST";
    private static readonly TimeSpan KubernetesTrafficDrainDuration = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Registers OpenAPI services with the default document name.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddOpenApiServices(this IServiceCollection services)
    {
        return services.AddOpenApiServices(DefaultDocumentName, static (OpenApiOptions options) => { });
    }

    /// <summary>
    /// Registers OpenAPI services with the specified document name.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="documentName">The OpenAPI document name.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddOpenApiServices(this IServiceCollection services, string documentName)
    {
        return services.AddOpenApiServices(documentName, static (OpenApiOptions options) => { });
    }

    /// <summary>
    /// Registers OpenAPI services with the specified document name and configuration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="documentName">The OpenAPI document name.</param>
    /// <param name="configure">An action to configure OpenAPI options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddOpenApiServices(this IServiceCollection services, string documentName, Action<OpenApiOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOpenApi(documentName, options =>
        {
            options.AddOperationTransformer(new ProblemDetailsOperationTransformer());
            options.AddSchemaTransformer(new ValidationProblemDetailsSchemaTransformer());
            configure(options);
        });

        return services;
    }

    /// <summary>
    /// Maps OpenAPI endpoints to the application's route builder.
    /// </summary>
    /// <param name="app">The endpoint route builder.</param>
    /// <returns>The endpoint convention builder for further configuration.</returns>
    public static IEndpointConventionBuilder MapOpenApiEndpoints(this IEndpointRouteBuilder app)
    {
        return app.MapOpenApi();
    }

    /// <summary>
    /// Registers the traffic drain. When the host starts to stop, the application reports not ready, and keeps
    /// serving for <see cref="TrafficDrainOptions.Duration"/> before its services stop. The load balancer or
    /// orchestrator in front of it stops sending traffic in that time, so no request reaches a closed port.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Registers the readiness health check <see cref="TrafficDrainHealthCheckName"/>, tagged <c>ready</c>. It fails
    /// from the moment the host starts to stop. Map it to the readiness endpoint and not to the liveness endpoint: a
    /// stopping application is still alive.
    /// </para>
    /// <para>
    /// The wait applies when the platform stops the application through its lifetime: a signal such as
    /// <c>SIGTERM</c>, a service stop, or <c>IHostApplicationLifetime.StopApplication</c>. Code that calls
    /// <c>IHost.StopAsync</c> directly, such as a test host, stops at once.
    /// </para>
    /// <para>
    /// The options bind from the <see cref="TrafficDrainOptions.SectionName"/> configuration section. Calling this
    /// method again changes nothing.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddTrafficDrain(this IServiceCollection services)
    {
        if (services.Any(static service => service.ServiceType == typeof(TrafficDrain)))
        {
            return services;
        }

        services.AddOptions<TrafficDrainOptions>()
            .BindConfiguration(TrafficDrainOptions.SectionName)
            .PostConfigure<IConfiguration>(static (options, configuration) => options.Duration ??= DefaultTrafficDrainDuration(configuration));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<TrafficDrain>();
        services.AddHostedService(static provider => provider.GetRequiredService<TrafficDrain>());
        services.AddHealthChecks().Add(new HealthCheckRegistration(
            TrafficDrainHealthCheckName,
            static provider => provider.GetRequiredService<TrafficDrain>(),
            failureStatus: null,
            tags: [ReadyTag]));

        return services;
    }

    /// <summary>
    /// Registers the traffic drain (see <see cref="AddTrafficDrain(IServiceCollection)"/>) and configures its options
    /// in code. The code runs after the options bind from configuration, so it overrides them.
    /// </summary>
    /// <remarks>
    /// Calling this method again only adds <paramref name="configure"/>.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">An action to configure the traffic drain options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddTrafficDrain(this IServiceCollection services, Action<TrafficDrainOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        services.AddTrafficDrain();
        services.Configure(configure);
        return services;
    }

    private static TimeSpan DefaultTrafficDrainDuration(IConfiguration configuration)
        => string.IsNullOrEmpty(configuration[KubernetesServiceHostKey]) ? TimeSpan.Zero : KubernetesTrafficDrainDuration;
}
