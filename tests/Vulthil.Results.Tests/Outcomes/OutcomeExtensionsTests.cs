using Vulthil.xUnit;

namespace Vulthil.Results.Tests.Outcomes;

public sealed class OutcomeExtensionsTests : BaseUnitTestCase
{
    private static readonly OutOfStock Failure = new();
    private static readonly ValidationError Invalid = new([Error.Validation("Test", "Test")]);

    public static TheoryData<string> FailedCases => ["error", "validation"];

    [Fact]
    public async Task MapTransformsTheValueInEveryForm()
    {
        // Arrange
        Outcome<int, StockError> outcome = 2;
        Outcome<string, StockError> expected = "2";

        // Act
        Outcome<string, StockError>[] mapped =
        [
            outcome.Map(Text),
            await outcome.MapAsync(TextAsync),
            await Task.FromResult(outcome).MapAsync(Text),
            await Task.FromResult(outcome).MapAsync(TextAsync),
        ];

        // Assert
        mapped.ShouldAllBe(result => result == expected);
    }

    [Theory]
    [MemberData(nameof(FailedCases))]
    public async Task MapKeepsTheFailedCaseAndDoesNotRunTheFunction(string failedCase)
    {
        // Arrange
        var outcome = Failed(failedCase);

        // Act
        Outcome<string, StockError>[] mapped =
        [
            outcome.Map(NeverRuns<string>),
            await outcome.MapAsync(NeverRuns<Task<string>>),
            await Task.FromResult(outcome).MapAsync(NeverRuns<string>),
            await Task.FromResult(outcome).MapAsync(NeverRuns<Task<string>>),
        ];

        // Assert
        mapped.ShouldAllBe(result => result.IsFailure && ReferenceEquals(result.Value, outcome.Value));
        mapped.ShouldAllBe(result => CaseOf(result) == failedCase);
    }

    [Fact]
    public async Task BindReturnsTheOutcomeOfTheNextOperationInEveryForm()
    {
        // Arrange
        Outcome<int, StockError> outcome = 2;
        Outcome<string, StockError> next = Failure;

        // Act
        Outcome<string, StockError>[] bound =
        [
            outcome.Bind(_ => next),
            await outcome.BindAsync(_ => Task.FromResult(next)),
            await Task.FromResult(outcome).BindAsync(_ => next),
            await Task.FromResult(outcome).BindAsync(_ => Task.FromResult(next)),
        ];

        // Assert
        bound.ShouldAllBe(result => ReferenceEquals(result.Value, next.Value));
    }

    [Theory]
    [MemberData(nameof(FailedCases))]
    public async Task BindKeepsTheFailedCaseAndDoesNotRunTheNextOperation(string failedCase)
    {
        // Arrange
        var outcome = Failed(failedCase);

        // Act
        Outcome<string, StockError>[] bound =
        [
            outcome.Bind(NeverRuns<Outcome<string, StockError>>),
            await outcome.BindAsync(NeverRuns<Task<Outcome<string, StockError>>>),
            await Task.FromResult(outcome).BindAsync(NeverRuns<Outcome<string, StockError>>),
            await Task.FromResult(outcome).BindAsync(NeverRuns<Task<Outcome<string, StockError>>>),
        ];

        // Assert
        bound.ShouldAllBe(result => CaseOf(result) == failedCase && ReferenceEquals(result.Value, outcome.Value));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("error")]
    [InlineData("validation")]
    public async Task MatchRunsOnlyTheFunctionOfTheCaseInEveryForm(string expected)
    {
        // Arrange
        var outcome = expected == "success" ? 2 : Failed(expected);
        List<string> invoked = [];

        // Act
        string[] matched =
        [
            outcome.Match(_ => "success", _ => "error", _ => "validation"),
            await outcome.MatchAsync(_ => Task.FromResult("success"), _ => Task.FromResult("error"), _ => Task.FromResult("validation")),
            await Task.FromResult(outcome).MatchAsync(_ => "success", _ => "error", _ => "validation"),
            await Task.FromResult(outcome).MatchAsync(_ => Task.FromResult("success"), _ => Task.FromResult("error"), _ => Task.FromResult("validation")),
        ];
        outcome.Match(_ => invoked.Add("success"), _ => invoked.Add("error"), _ => invoked.Add("validation"));

        // Assert
        matched.ShouldAllBe(result => result == expected);
        invoked.ShouldBe([expected]);
    }

    private static string Text(int value) => $"{value}";

    private static Task<string> TextAsync(int value) => Task.FromResult(Text(value));

    private static T NeverRuns<T>(int value) => throw new InvalidOperationException($"The function ran with {value}.");

    private static Outcome<int, StockError> Failed(string failedCase) => failedCase == "error" ? Failure : Invalid;

    private static string CaseOf<T>(Outcome<T, StockError> outcome) where T : notnull =>
        outcome.Match(_ => "success", _ => "error", _ => "validation");

    public abstract record StockError(string Code, string Description) : Error(Code, Description);

    [ErrorType(ErrorType.Conflict)]
    public sealed record OutOfStock() : StockError("Stock.Empty", "Out of stock");
}
