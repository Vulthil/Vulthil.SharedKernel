using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Vulthil.xUnit;

namespace Vulthil.Results.Analyzers.Tests;

/// <summary>
/// Runs the analyzer on small pieces of code that call the same shop service.
/// </summary>
public sealed class IgnoredResultAnalyzerTests : BaseUnitTestCase
{
    private const string ResultsAssembly = "Vulthil.Results.dll";

    private const string Shop = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq.Expressions;
        global using System.Text.Json;
        global using System.Threading.Tasks;
        global using Vulthil.Results;

        public abstract record StockError(string Code, string Description) : Error(Code, Description);
        public sealed record SoldOut() : StockError("Stock.SoldOut", "Sold out");

        public sealed class ImportResult() : Result(true, Error.None);

        public interface ICommand<TResponse>;
        public sealed record Ship : ICommand<Result<int>>;

        public interface IShop
        {
            Result Save();
            Result<int> Count();
            Outcome<int, StockError> Reserve();
            Task<Result> SaveAsync();
            Task<Result<int>> CountAsync();
            Task<Outcome<int, StockError>> ReserveAsync();
            ValueTask<Result> CloseAsync();
            TResponse Send<TResponse>(ICommand<TResponse> command);
            void Ping();
            Task<int> PingAsync();
        }

        public static class ShopExtensions
        {
            public static Result Log(this Result result) => result;
            public static Task<Result<T>> LogAsync<T>(this Task<Result<T>> result) => result;
            public static Task<T> WithTimeout<T>(this Task<T> task) => task;
            public static Result<string> Print(this Result<int> result) => result.Map(count => $"{count}");
            public static T ShouldBeOfType<T>(this object? value) => (T)value!;
            public static T ShouldNotBeNull<T>(this T value) => value;

            extension(Result result)
            {
                public Result Trace() => result;
            }
        }

        public static class Check
        {
            public static T IsType<T>(object? value) => (T)value!;
        }

        """;

    private static readonly ImmutableArray<MetadataReference> _references =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(static path => MetadataReference.CreateFromFile(path))];

    private static readonly CSharpCompilation _shop = CreateCompilation(Shop, _references);

    public static TheoryData<string, string> ResultsThatNobodyReads => new()
    {
        { "shop.Save();", "Save" },
        { "shop.Count();", "Count" },
        { "shop.Reserve();", "Reserve" },
        { "shop?.Save();", "Save" },
        { "shop?.Reserve();", "Reserve" },
        { "shop.Send(new Ship());", "Send" },
        { "new ImportResult();", "ImportResult" },
        { "Func<Result> save = shop.Save; save();", "save" },
        { "Func<Result>? save = shop.Save; save?.Invoke();", "Invoke" },
        { "Func<object, Result> save = _ => shop.Save(); save(shop);", "save" },
        { """JsonSerializer.Deserialize<Outcome<int, StockError>>("1");""", "Deserialize" },
    };

    public static TheoryData<string, string> AwaitedResultsThatNobodyReads => new()
    {
        { "await shop.SaveAsync();", "SaveAsync" },
        { "await shop.CountAsync();", "CountAsync" },
        { "await shop.ReserveAsync();", "ReserveAsync" },
        { "await shop.CloseAsync();", "CloseAsync" },
        { "await shop.SaveAsync().ConfigureAwait(false);", "SaveAsync" },
        { "await shop.CloseAsync().ConfigureAwait(false);", "CloseAsync" },
        { "await shop.SaveAsync().WaitAsync(TimeSpan.FromSeconds(1));", "SaveAsync" },
        { "shop.SaveAsync().GetAwaiter().GetResult();", "SaveAsync" },
        { "var saving = shop.SaveAsync(); await saving;", "saving" },
    };

    public static TheoryData<string, string> TasksThatNobodyAwaits => new()
    {
        { "shop.SaveAsync();", "SaveAsync" },
        { "shop.CloseAsync();", "CloseAsync" },
        { "shop.ReserveAsync();", "ReserveAsync" },
        { "shop.SaveAsync().ConfigureAwait(false);", "SaveAsync" },
    };

    public static TheoryData<string, string> ResultsThatALambdaOrALoopDrops => new()
    {
        { "Action save = () => shop.Save();", "Save" },
        { "Func<Task> save = async () => { await Task.Yield(); shop.Save(); };", "Save" },
        { "for (var index = 0; index < 3; shop.Save()) { index++; }", "Save" },
        { "void Save() => shop.Save();", "Save" },
    };

    public static TheoryData<string, string> ChainsThatDropTheirFailure => new()
    {
        { "shop.Save().Tap(() => { });", "Tap" },
        { "shop.Count().Bind(_ => shop.Save());", "Bind" },
        { "shop.Count().Map(count => count + 1);", "Map" },
        { "shop.Count().Ensure(count => count > 0, new SoldOut());", "Ensure" },
        { "await shop.SaveAsync().TapAsync(() => { });", "TapAsync" },
        { "await shop.SaveAsync().MapErrorAsync(_ => new SoldOut());", "MapErrorAsync" },
        { "shop.Count().TapError(_ => { }).Bind(_ => shop.Save());", "Bind" },
        { "shop.Reserve().Map(count => count + 1);", "Map" },
        { "shop.Count().Print();", "Print" },
        { "await shop.CountAsync().WithTimeout();", "WithTimeout" },
    };

    public static TheoryData<string> ResultsThatTheCodeUsesOrDiscards =>
    [
        "_ = shop.Save();",
        "_ = await shop.SaveAsync();",
        "_ = shop.SaveAsync();",
        "var result = shop.Save();",
        "Result? result = null; result = shop.Save(); result ??= shop.Save();",
        "var results = new List<Result>(); results.Add(shop.Save());",
        "if (shop.Save().IsFailure) { }",
        "var failed = shop.Save() switch { { IsSuccess: true } => 1, _ => 2 };",
        "Func<Result> save = () => shop.Save();",
        "Func<Task<Result>> save = async () => await shop.SaveAsync();",
        "shop.Save().Match(() => { }, _ => { });",
        "await shop.SaveAsync().MatchAsync(() => { }, _ => { });",
    ];

    public static TheoryData<string> FailuresThatAFunctionGot =>
    [
        "shop.Save().TapError(_ => { });",
        "shop?.Save().TapError(_ => { });",
        "await shop.SaveAsync().TapErrorAsync(_ => { });",
        "await shop.SaveAsync().TapErrorAsync(_ => { }).ConfigureAwait(false);",
        "shop.SaveAsync().TapErrorAsync(_ => { }).GetAwaiter().GetResult();",
        "await shop.CountAsync().TapErrorAsync(_ => { }).WithTimeout();",
        "await shop.Save().TapError(_ => { }).TapAsync(() => Task.CompletedTask);",
        "shop.Save().TapError(_ => { }).Tap(() => { }).Tap(() => { });",
        "ResultExtensions.Tap(action: () => { }, result: shop.Save().TapError(_ => { }));",
        "shop.Count().Recover(_ => 0);",
        "await shop.CountAsync().RecoverAsync(_ => 0);",
    ];

    public static TheoryData<string> ResultsThatAnotherMethodGivesBack =>
    [
        "shop.Save().Log();",
        "shop.Save().Trace();",
        "await shop.CountAsync().LogAsync();",
        "shop.Save().ShouldBeOfType<Result>();",
        "shop.Save().ShouldBeOfType<Result<int>>();",
        "shop.Reserve().ShouldNotBeNull();",
        "Check.IsType<Result<int>>(shop.Save());",
        "object result = shop.Save(); Check.IsType<Result<int>>(result);",
    ];

    public static TheoryData<string> StatementsWithoutAResult =>
    [
        "shop.Ping();",
        "await shop.PingAsync();",
        "await Task.Delay(1);",
        "dynamic anything = shop; anything.Save();",
        "Expression<Action<IShop>> save = target => target.Save();",
    ];

    [Theory]
    [MemberData(nameof(ResultsThatNobodyReads))]
    [MemberData(nameof(AwaitedResultsThatNobodyReads))]
    [MemberData(nameof(TasksThatNobodyAwaits))]
    [MemberData(nameof(ResultsThatALambdaOrALoopDrops))]
    [MemberData(nameof(ChainsThatDropTheirFailure))]
    public async Task AnIgnoredResultIsReported(string statement, string name)
    {
        // Act
        var diagnostics = await AnalyzeStatementAsync(statement);

        // Assert
        ShouldReport(diagnostics, name);
    }

    [Theory]
    [MemberData(nameof(ResultsThatTheCodeUsesOrDiscards))]
    [MemberData(nameof(FailuresThatAFunctionGot))]
    [MemberData(nameof(ResultsThatAnotherMethodGivesBack))]
    [MemberData(nameof(StatementsWithoutAResult))]
    public async Task AResultThatIsNotIgnoredIsNotReported(string statement)
    {
        // Act
        var diagnostics = await AnalyzeStatementAsync(statement);

        // Assert
        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task AResponseWithTheOutcomeConstraintIsReported()
    {
        // Act
        var diagnostics = await AnalyzeAsync("""
            public sealed class Behavior<TResponse>
                where TResponse : IOutcome
            {
                public async Task HandleAsync(Func<Task<TResponse>> next) => await next();
            }
            """);

        // Assert
        ShouldReport(diagnostics, "next");
    }

    [Fact]
    public async Task TheReportIsAWarningOnTheIgnoredCall()
    {
        // Act
        var diagnostics = await AnalyzeStatementAsync("await shop.SaveAsync();");

        // Assert
        var diagnostic = diagnostics.ShouldHaveSingleItem();
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Warning);
        diagnostic.Location.SourceTree!.ToString().Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length).ShouldBe("await shop.SaveAsync()");
    }

    [Fact]
    public async Task GeneratedCodeIsNotReported()
    {
        // Act
        var diagnostics = await AnalyzeAsync("// <auto-generated/>\npublic static class Program { public static void Run(IShop shop) => shop.Save(); }");

        // Assert
        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACompilationWithoutThePackageIsNotReported()
    {
        // Arrange
        const string Source = """
            public sealed class Result;
            public static class Program
            {
                public static Result Save() => new();
                public static void Run() => Save();
            }
            """;
        var references = _references.RemoveAll(static reference => Path.GetFileName(reference.Display) == ResultsAssembly);

        // Act
        var diagnostics = await AnalyzeAsync(CreateCompilation(Source, references));

        // Assert
        diagnostics.ShouldBeEmpty();
    }

    private static void ShouldReport(ImmutableArray<Diagnostic> diagnostics, string name)
    {
        var diagnostic = diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("VRES001");
        diagnostic.GetMessage(null).ShouldBe($"The result of '{name}' is ignored, so a failure is lost. Handle the result or return it. To ignore it on purpose, assign it to '_'.");
    }

    private static Task<ImmutableArray<Diagnostic>> AnalyzeStatementAsync(string statement) => AnalyzeAsync($$"""
        public static class Program
        {
            public static async Task RunAsync(IShop shop)
            {
                await Task.Yield();
                {{statement}}
            }
        }
        """);

    private static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source) =>
        AnalyzeAsync(_shop.AddSyntaxTrees(Parse(source)));

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(CSharpCompilation compilation)
    {
        compilation.GetDiagnostics(CancellationToken).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        return await compilation.WithAnalyzers([new IgnoredResultAnalyzer()]).GetAnalyzerDiagnosticsAsync(CancellationToken);
    }

    private static CSharpCompilation CreateCompilation(string source, ImmutableArray<MetadataReference> references) => CSharpCompilation.Create(
        "Shop",
        [Parse(source)],
        references,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    private static SyntaxTree Parse(string source) => CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest));
}
