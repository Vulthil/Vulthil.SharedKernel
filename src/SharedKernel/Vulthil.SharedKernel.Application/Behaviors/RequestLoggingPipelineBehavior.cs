using System.Text.Json;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;
using Vulthil.SharedKernel.Application.Pipeline;
using Vulthil.SharedKernel.Events;

namespace Vulthil.SharedKernel.Application.Behaviors;

internal static partial class LoggingBehaviors
{
    internal sealed partial class RequestLoggingPipelineBehavior<TRequest, TResponse>(
        ILogger<RequestLoggingPipelineBehavior<TRequest, TResponse>> logger)
        : IPipelineHandler<TRequest, TResponse>
        where TRequest : IRequest<TResponse>
        where TResponse : IOutcome
    {
        private static readonly string _requestName = typeof(TRequest).Name;
        private readonly ILogger<RequestLoggingPipelineBehavior<TRequest, TResponse>> _logger = logger;

        /// <inheritdoc />
        public async Task<TResponse> HandleAsync(TRequest request, PipelineDelegate<TResponse> next, CancellationToken cancellationToken = default)
        {
            LogProcessingRequest(_logger, _requestName);

            var result = await next(cancellationToken).ConfigureAwait(false);

            if (result.IsSuccess)
            {
                LogCompletedRequest(_logger, _requestName);
            }
            else
            {
                using (_logger.BeginScope(new Dictionary<string, string>
                {
                    ["Error"] = JsonSerializer.Serialize(result.Error, result.Error.GetType())
                }))
                {
                    LogCompletedRequestWithError(_logger, _requestName);
                }
            }

            return result;
        }

        [LoggerMessage(Level = LogLevel.Information, Message = "Processing request {RequestName}")]
        private static partial void LogProcessingRequest(ILogger logger, string requestName);
        [LoggerMessage(Level = LogLevel.Information, Message = "Completed request {RequestName}")]
        private static partial void LogCompletedRequest(ILogger logger, string requestName);

        [LoggerMessage(Level = LogLevel.Information, Message = "Completed request {RequestName} with error")]
        private static partial void LogCompletedRequestWithError(ILogger logger, string requestName);
    }

    internal sealed partial class DomainEventLoggingPipelineBehavior<TDomainEvent>(
        ILogger<DomainEventLoggingPipelineBehavior<TDomainEvent>> logger)
        : IDomainEventPipelineHandler<TDomainEvent>
        where TDomainEvent : IDomainEvent
    {
        private static readonly string _domainEventName = typeof(TDomainEvent).Name;
        private readonly ILogger<DomainEventLoggingPipelineBehavior<TDomainEvent>> _logger = logger;

        /// <inheritdoc />
        public async Task HandleAsync(TDomainEvent domainEvent, DomainEventPipelineDelegate next, CancellationToken cancellationToken = default)
        {
            LogProcessingEvent(_logger, _domainEventName);

            await next(cancellationToken).ConfigureAwait(false);

            LogCompletedEvent(_logger, _domainEventName);
        }


        [LoggerMessage(Level = LogLevel.Information, Message = "Processing event {DomainEventName}")]
        private static partial void LogProcessingEvent(ILogger logger, string domainEventName);
        [LoggerMessage(Level = LogLevel.Information, Message = "Completed processing event {DomainEventName}")]
        private static partial void LogCompletedEvent(ILogger logger, string domainEventName);
    }
}
