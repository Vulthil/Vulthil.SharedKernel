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
        var outcome = await SendAsync(new Reserve(5));

        // Assert
        outcome.Value.ShouldBe(new Reservation(5));
        _unitOfWork.Commits.ShouldBe([true]);
        _logs.Messages.ShouldContain("Completed request Reserve");
    }

    [Fact]
    public async Task AFailedOutcomeRollsBackAndIsLoggedWithItsError()
    {
        // Act
        var outcome = await SendAsync(new Reserve(1));

        // Assert
        outcome.Value.ShouldBe(new TooShort(3));
        _unitOfWork.Commits.ShouldBe([false]);
        _logs.ErrorScopes.ShouldHaveSingleItem().ShouldContain("Reserve.TooShort");
    }

    [Fact]
    public async Task AnInvalidCommandReturnsAFailedOutcomeWithTheValidationErrorAndOpensNoTransaction()
    {
        // Act
        var outcome = await SendAsync(new Reserve(-1));

        // Assert
        var validationError = outcome.Value.ShouldBeOfType<ValidationError>();
        validationError.Errors.ShouldHaveSingleItem().Field.ShouldBe(nameof(Reserve.Nights));
        _unitOfWork.Commits.ShouldBeEmpty();
        _logs.ErrorScopes.ShouldHaveSingleItem().ShouldContain("Validation.General");
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _logs.Dispose();
        return base.DisposeAsyncCore();
    }

    private async Task<Outcome<Reservation, ReserveError>> SendAsync(Reserve command)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(_logs));
        services.AddSingleton<IUnitOfWork>(_unitOfWork);
        services.AddSingleton<IValidator<Reserve>, ReserveValidator>();
        services.AddApplication(options => options
            .RegisterHandlerAssemblies(typeof(OutcomePipelineTests).Assembly)
            .AddRequestLoggingPipelineBehavior()
            .AddValidationPipelineBehavior()
            .AddTransactionalPipelineBehavior());

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<ISender>().SendAsync(command, CancellationToken);
    }

    public sealed record Reservation(int Nights);

    public abstract record ReserveError(string Code, string Description) : Error(Code, Description);

    [ErrorType(ErrorType.Conflict)]
    public sealed record TooShort(int Minimum) : ReserveError("Reserve.TooShort", $"The minimum stay is {Minimum} nights.");

    public sealed record Reserve(int Nights) : ITransactionalCommand<Outcome<Reservation, ReserveError>>;

    public sealed class ReserveHandler : ICommandHandler<Reserve, Outcome<Reservation, ReserveError>>
    {
        public Task<Outcome<Reservation, ReserveError>> HandleAsync(Reserve request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Handle(request));

        private static Outcome<Reservation, ReserveError> Handle(Reserve request)
        {
            if (request.Nights < 3)
            {
                return new TooShort(3);
            }

            return new Reservation(request.Nights);
        }
    }

    public sealed class ReserveValidator : AbstractValidator<Reserve>
    {
        public ReserveValidator() => RuleFor(command => command.Nights).GreaterThan(0);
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
