using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Data;
using Vulthil.SharedKernel.Application.Messaging;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Application.Tests.Pipeline;

/// <summary>
/// Sends a transactional command that returns an <see cref="Outcome{TValue, TError}"/> through the real pipeline with
/// every built-in behavior, so each behavior is proven to treat a failed outcome like a failed <see cref="Result"/>.
/// </summary>
public sealed class OutcomePipelineTests : BaseUnitTestCase
{
    private readonly RecordingUnitOfWork _unitOfWork = new();
    private readonly RecordingLoggerProvider _logs = new();

    [Fact]
    public async Task ASuccessfulOutcomeCommitsAndIsLoggedAsCompleted()
    {
        // Act
        var outcome = await SendAsync(new Reschedule(5));

        // Assert
        outcome.Value.ShouldBe(new Delivery(5));
        _unitOfWork.Commits.ShouldBe([true]);
        _logs.Messages.ShouldContain("Completed request Reschedule");
    }

    [Fact]
    public async Task AFailedOutcomeRollsBackAndIsLoggedWithItsError()
    {
        // Act
        var outcome = await SendAsync(new Reschedule(1));

        // Assert
        outcome.Value.ShouldBe(new TooSoon(3));
        _unitOfWork.Commits.ShouldBe([false]);
        _logs.ErrorScopes.ShouldHaveSingleItem().ShouldContain("Delivery.TooSoon");
    }

    [Fact]
    public async Task AnInvalidCommandReturnsAFailedOutcomeWithTheValidationErrorAndOpensNoTransaction()
    {
        // Act
        var outcome = await SendAsync(new Reschedule(-1));

        // Assert
        var validationError = outcome.Value.ShouldBeOfType<ValidationError>();
        validationError.Errors.ShouldHaveSingleItem().Field.ShouldBe(nameof(Reschedule.Days));
        _unitOfWork.Commits.ShouldBeEmpty();
        _logs.ErrorScopes.ShouldHaveSingleItem().ShouldContain("Validation.General");
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _logs.Dispose();
        return base.DisposeAsyncCore();
    }

    private async Task<Outcome<Delivery, RescheduleError>> SendAsync(Reschedule command)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(_logs));
        services.AddSingleton<IUnitOfWork>(_unitOfWork);
        services.AddSingleton<IValidator<Reschedule>, RescheduleValidator>();
        services.AddApplication(options => options
            .RegisterHandlerAssemblies(typeof(OutcomePipelineTests).Assembly)
            .AddRequestLoggingPipelineBehavior()
            .AddValidationPipelineBehavior()
            .AddTransactionalPipelineBehavior());

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<ISender>().SendAsync(command, CancellationToken);
    }

    public sealed record Delivery(int Days);

    public abstract record RescheduleError(string Code, string Description) : Error(Code, Description);

    [ErrorType(ErrorType.Conflict)]
    public sealed record TooSoon(int Minimum) : RescheduleError("Delivery.TooSoon", $"A delivery needs at least {Minimum} days.");

    public sealed record Reschedule(int Days) : ITransactionalCommand<Outcome<Delivery, RescheduleError>>;

    public sealed class RescheduleHandler : ICommandHandler<Reschedule, Outcome<Delivery, RescheduleError>>
    {
        public Task<Outcome<Delivery, RescheduleError>> HandleAsync(Reschedule request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Handle(request));

        private static Outcome<Delivery, RescheduleError> Handle(Reschedule request)
        {
            if (request.Days < 3)
            {
                return new TooSoon(3);
            }

            return new Delivery(request.Days);
        }
    }

    public sealed class RescheduleValidator : AbstractValidator<Reschedule>
    {
        public RescheduleValidator() => RuleFor(command => command.Days).GreaterThan(0);
    }

    private sealed class RecordingUnitOfWork : IUnitOfWork
    {
        public List<bool> Commits { get; } = [];

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

        public Task<IUnitOfWorkTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<TResult> ExecuteInTransactionAsync<TResult>(Func<CancellationToken, Task<TResult>> operation, CancellationToken cancellationToken) =>
            ExecuteInTransactionAsync(operation, static _ => true, cancellationToken);

        public async Task<TResult> ExecuteInTransactionAsync<TResult>(Func<CancellationToken, Task<TResult>> operation, Func<TResult, bool> shouldCommit, CancellationToken cancellationToken = default)
        {
            var result = await operation(cancellationToken);
            Commits.Add(shouldCommit(result));

            return result;
        }
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider, ILogger
    {
        public List<string> Messages { get; } = [];

        public List<string> ErrorScopes { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            if (state is Dictionary<string, string> scope)
            {
                ErrorScopes.Add(scope["Error"]);
            }

            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));

        public void Dispose()
        {
        }
    }
}
