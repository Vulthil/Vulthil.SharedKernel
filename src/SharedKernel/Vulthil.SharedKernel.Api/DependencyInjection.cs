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
    /// The name of the readiness health check that <see cref="AddGracefulShutdown(IServiceCollection)"/> registers.
    /// </summary>
    public const string GracefulShutdownHealthCheckName = "graceful-shutdown";

    private const string ReadyTag = "ready";
    private const string KubernetesServiceHostKey = "KUBERNETES_SERVICE_HOST";
    private static readonly TimeSpan KubernetesShutdownDelay = TimeSpan.FromSeconds(10);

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
    /// <remarks>
    /// <para>
    /// Each type gets a component schema of its own: a nested type gets the names of the types around it
    /// (<c>PlaceOrder.Request</c> becomes <c>PlaceOrderRequest</c>), and a name that another type already has gets a
    /// number. <paramref name="configure"/> runs last, so it can replace
    /// <see cref="OpenApiOptions.CreateSchemaReferenceId"/>. A function that gives one name to two types makes the document
    /// describe both with the first schema.
    /// </para>
    /// <para>
    /// The document has the facts that a client generator needs to choose a type: an enum that is sent as text is a
    /// string, a <see cref="decimal"/> has the <c>decimal</c> format, the cases of a JSON polymorphic type inherit from the
    /// schema of that type, the items of a list of nullable structs or enums can be null, and an endpoint that returns or
    /// names a file type has binary content.
    /// </para>
    /// <para>
    /// Every operation has a <c>500</c> answer, an operation that needs a login has a <c>401</c>, and an operation that needs
    /// more than a login, such as a role, has a <c>403</c> too. They have the problem details schema, and a body that the
    /// operation describes itself for its <c>401</c> or <c>403</c> stays. Use
    /// <see cref="SecuritySchemeExtensions.AddSecurityScheme"/> in <paramref name="configure"/> to show the login of the
    /// application in the document.
    /// </para>
    /// <para>
    /// A project that sets the MSBuild property <c>OpenApiGenerateDocuments</c> to <c>true</c> writes the document in its
    /// build, which starts the application to read it. In that run the web server is the only hosted service that starts,
    /// and <c>ValidateOnStart</c> does not check the options, so the build needs no message broker, no database, and no
    /// settings.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="documentName">The OpenAPI document name.</param>
    /// <param name="configure">An action to configure OpenAPI options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddOpenApiServices(this IServiceCollection services, string documentName, Action<OpenApiOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOpenApi(documentName, options =>
        {
            var schemaNames = new SchemaNames();
            options.CreateSchemaReferenceId = schemaNames.NameOf;
            options.AddOperationTransformer(new ProblemDetailsOperationTransformer(options));
            options.AddOperationTransformer(new PublicErrorsOperationTransformer(schemaNames));
            options.AddOperationTransformer(new FileAnswersOperationTransformer());
            // The first one, so that the other transformers do not get the properties that a file type loses.
            options.AddSchemaTransformer(new FileTypesSchemaTransformer());
            options.AddSchemaTransformer(new ProblemDetailsSchemaTransformer());
            options.AddSchemaTransformer(new PropertyFactsSchemaTransformer());
            options.AddSchemaTransformer(new PolymorphicCasesSchemaTransformer(schemaNames));
            options.AddSchemaTransformer(new OtherMembersSchemaTransformer());
            var emptySchemas = new EmptySchemasTransformer();
            options.AddSchemaTransformer(emptySchemas);
            options.AddDocumentTransformer(emptySchemas);
#if NET11_0_OR_GREATER
            // Before the value types, because an enum in a union that can be null has the wrong type.
            var unions = new UnionsTransformer();
            options.AddSchemaTransformer(unions);
#endif
            var nullItems = new NullItemsTransformer();
            options.AddSchemaTransformer(nullItems);
            options.AddDocumentTransformer(nullItems);
#if NET11_0_OR_GREATER
            // After the null items, because an item can be a union that allows null itself.
            options.AddDocumentTransformer(unions);
#endif
            var valueTypes = new ValueTypesSchemaTransformer();
            options.AddSchemaTransformer(valueTypes);
            options.AddDocumentTransformer(valueTypes);
            options.AddDocumentTransformer(new PolymorphicTypesDocumentTransformer());
            configure(options);
        });

        if (OpenApiDocumentTool.IsRunning)
        {
            DocumentBuildHostedServices.StartOnlyTheWebServer(services);
            DocumentBuildStartupValidator.Register(services);
        }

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
    /// Registers the graceful shutdown. When the host starts to stop, the application reports not ready, and keeps
    /// serving for <see cref="GracefulShutdownOptions.Delay"/> before its services stop. The load balancer or
    /// orchestrator in front of it stops sending traffic in that time, so no request reaches a closed port.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Registers the readiness health check <see cref="GracefulShutdownHealthCheckName"/>, tagged <c>ready</c>. It fails
    /// from the moment the host starts to stop. Map it to the readiness endpoint and not to the liveness endpoint: a
    /// stopping application is still alive.
    /// </para>
    /// <para>
    /// The wait applies when the platform stops the application through its lifetime: a signal such as
    /// <c>SIGTERM</c>, a service stop, or <c>IHostApplicationLifetime.StopApplication</c>. Code that calls
    /// <c>IHost.StopAsync</c> directly, such as a test host, stops at once.
    /// </para>
    /// <para>
    /// The options bind from the <see cref="GracefulShutdownOptions.SectionName"/> configuration section. Calling this
    /// method again changes nothing.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddGracefulShutdown(this IServiceCollection services)
    {
        if (services.Any(static service => service.ServiceType == typeof(GracefulShutdown)))
        {
            return services;
        }

        services.AddOptions<GracefulShutdownOptions>()
            .BindConfiguration(GracefulShutdownOptions.SectionName)
            .PostConfigure<IConfiguration>(static (options, configuration) => options.Delay ??= DefaultShutdownDelay(configuration));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<GracefulShutdown>();
        services.AddHostedService(static provider => provider.GetRequiredService<GracefulShutdown>());
        services.AddHealthChecks().Add(new HealthCheckRegistration(
            GracefulShutdownHealthCheckName,
            static provider => provider.GetRequiredService<GracefulShutdown>(),
            failureStatus: null,
            tags: [ReadyTag]));

        return services;
    }

    /// <summary>
    /// Registers the graceful shutdown (see <see cref="AddGracefulShutdown(IServiceCollection)"/>) and configures its options
    /// in code. The code runs after the options bind from configuration, so it overrides them.
    /// </summary>
    /// <remarks>
    /// Calling this method again only adds <paramref name="configure"/>.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">An action to configure the graceful shutdown options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddGracefulShutdown(this IServiceCollection services, Action<GracefulShutdownOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        services.AddGracefulShutdown();
        services.Configure(configure);
        return services;
    }

    private static TimeSpan DefaultShutdownDelay(IConfiguration configuration)
        => string.IsNullOrEmpty(configuration[KubernetesServiceHostKey]) ? TimeSpan.Zero : KubernetesShutdownDelay;
}
