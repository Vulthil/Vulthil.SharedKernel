using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Provides extension methods for wiring RFC 7807 ProblemDetails responses across the request pipeline,
/// covering handled failures, uncaught exceptions, and bare error status codes.
/// </summary>
public static class ProblemDetailsExtensions
{
    /// <summary>
    /// Registers ProblemDetails generation and the global exception handler.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every produced <see cref="Microsoft.AspNetCore.Mvc.ProblemDetails"/> is enriched with the request
    /// method and path as the instance, the request identifier, and the current trace identifier when available. The
    /// path is the one that the client asked for, also when an error page of the application answers the request.
    /// This enrichment composes with any consumer-supplied <see cref="ProblemDetailsOptions.CustomizeProblemDetails"/>
    /// delegate (configured via <see cref="Microsoft.Extensions.DependencyInjection.OptionsServiceCollectionExtensions.Configure{TOptions}(IServiceCollection, Action{TOptions})"/>
    /// or another call to <c>AddProblemDetails</c>) rather than overwriting it, regardless of registration order.
    /// </para>
    /// <para>
    /// This turns on <see cref="ExceptionHandlerOptions.AllowStatusCode404Response"/>. A client that does not accept JSON
    /// can get the status code of an exception without a body, and the exception handler middleware otherwise replaces
    /// such a 404 with a 500. Configure <see cref="ExceptionHandlerOptions"/> after this call to change the setting.
    /// </para>
    /// <para>
    /// This also sets <see cref="ExceptionHandlerOptions.SuppressDiagnosticsCallback"/>, unless the application sets its own
    /// callback. The global exception handler logs an exception that maps to a client error as a warning, and the exception
    /// handler middleware then adds no error log for it, also when the client does not accept JSON. The middleware keeps
    /// its default behavior for a server error.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddProblemDetailsHandling(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddProblemDetails();
        services.PostConfigure<ProblemDetailsOptions>(ComposeProblemDetailsEnrichment);
        services.Configure<ExceptionHandlerOptions>(options =>
        {
            options.AllowStatusCode404Response = true;
            options.SuppressDiagnosticsCallback ??= GlobalExceptionHandler.SuppressMiddlewareDiagnostics;
        });
        services.AddExceptionHandler<GlobalExceptionHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, EarlyProblemDetails>());

        return services;
    }

    /// <summary>
    /// Adds the exception-handling and status-code-pages middleware that produce ProblemDetails responses.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Register this as the first middleware so it wraps the entire request pipeline. The parameterless
    /// exception handler relies on the registered <see cref="IProblemDetailsService"/>.
    /// </para>
    /// <para>
    /// Middleware in front of this one can refuse a request with a <c>401</c> or a <c>403</c>, or can throw. Such an answer gets
    /// a problem body too, because <see cref="WebApplication"/> puts the authorization middleware in front of the middleware of
    /// the application when the application does not add it itself. This does not apply to a call in a branch of the pipeline,
    /// such as in <c>UseWhen</c>.
    /// </para>
    /// </remarks>
    /// <param name="app">The application builder.</param>
    /// <returns>The application builder for chaining.</returns>
    public static IApplicationBuilder UseProblemDetailsHandling(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        EarlyProblemDetails.UseMark(app);
        app.UseExceptionHandler();
        app.UseStatusCodePages();

        return app;
    }

    private static void ComposeProblemDetailsEnrichment(ProblemDetailsOptions options)
    {
        var existingCustomization = options.CustomizeProblemDetails;
        options.CustomizeProblemDetails = context =>
        {
            existingCustomization?.Invoke(context);
            EnrichProblemDetails(context);
        };
    }

    private static void EnrichProblemDetails(ProblemDetailsContext context)
    {
        var httpContext = context.HttpContext;
        var problemDetails = context.ProblemDetails;

        problemDetails.Instance ??= $"{httpContext.Request.Method} {httpContext.GetRequestedPath()}";
        problemDetails.Extensions["requestId"] = httpContext.TraceIdentifier;

        var traceId = Activity.Current?.Id;
        if (traceId is not null)
        {
            problemDetails.Extensions["traceId"] = traceId;
        }
    }
}
