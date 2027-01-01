using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Gives the problem body to a request that authorization refuses, or that fails, before it reaches the middleware of
/// <see cref="ProblemDetailsExtensions.UseProblemDetailsHandling"/>. <see cref="WebApplication"/> adds the authorization
/// middleware in front of all middleware of the application, unless the application adds it itself.
/// </summary>
internal sealed class EarlyProblemDetails : IStartupFilter
{
    private const string InUseKey = "Vulthil.ProblemDetailsHandling";
    private static readonly object _reachedKey = new();
    private static readonly object _failureKey = new();

    /// <summary>
    /// Adds the middleware that marks a request as one that the other middleware of the application answers.
    /// </summary>
    public static void UseMark(IApplicationBuilder app)
    {
        app.Properties[InUseKey] = true;
        app.Use(static next => context =>
        {
            context.Items[_reachedKey] = true;
            return next(context);
        });
    }

    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        // The server calls this function last, so the properties of the whole application are known. A mark in a branch of
        // the pipeline is not in them: the requests outside of that branch do not get a problem body.
        app.Use(pipeline => app.Properties.ContainsKey(InUseKey) ? AnswerEarlyFailures(app, pipeline) : pipeline);
        next(app);
    };

    private static RequestDelegate AnswerEarlyFailures(IApplicationBuilder app, RequestDelegate pipeline)
    {
        var answerBuilder = app.New();
        answerBuilder.UseExceptionHandler();
        answerBuilder.UseStatusCodePages();
        answerBuilder.Run(context => RepeatFailureAsync(context, pipeline));
        var answer = answerBuilder.Build();

        return async context =>
        {
            try
            {
                await pipeline(context).ConfigureAwait(false);
            }
            catch (Exception exception) when (!HasReachedTheApplication(context))
            {
                context.Items[_failureKey] = ExceptionDispatchInfo.Capture(exception);
                await answer(context).ConfigureAwait(false);
                return;
            }

            if (!HasReachedTheApplication(context) && context.Response.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
            {
                context.Items[_failureKey] = null;
                await answer(context).ConfigureAwait(false);
            }
        };
    }

    /// <summary>
    /// Repeats the end of the request for the middleware that answers it. That middleware can then send the request through
    /// the pipeline again, to a page of the application.
    /// </summary>
    private static Task RepeatFailureAsync(HttpContext context, RequestDelegate pipeline)
    {
        if (!context.Items.Remove(_failureKey, out var failure))
        {
            return pipeline(context);
        }

        (failure as ExceptionDispatchInfo)?.Throw();

        return Task.CompletedTask;
    }

    private static bool HasReachedTheApplication(HttpContext context) => context.Items.ContainsKey(_reachedKey);
}
