using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Vulthil.Results.Analyzers.Tests;

/// <summary>
/// Runs an analyzer on small pieces of code that call the same shop service.
/// </summary>
internal static class ShopCode
{
    public const string Shop = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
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

    private const string ResultsAssembly = "Vulthil.Results.dll";

    public static ImmutableArray<MetadataReference> References { get; } =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(static path => MetadataReference.CreateFromFile(path))];

    public static CSharpParseOptions ParseOptions { get; } = new(LanguageVersion.Latest);

    public static CSharpCompilationOptions CompilationOptions { get; } = new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable);

    private static readonly CSharpCompilation _shop = CreateCompilation(Shop, References);

    /// <summary>
    /// Puts the statement in a method that has the service as the parameter <c>shop</c>.
    /// </summary>
    public static string MethodWith(string statement) => $$"""
        public static class Program
        {
            public static async Task RunAsync(IShop shop)
            {
                await Task.Yield();
                {{statement}}
            }
        }
        """;

    public static Task<ImmutableArray<Diagnostic>> AnalyzeStatementAsync<TAnalyzer>(string statement, CancellationToken cancellationToken)
        where TAnalyzer : DiagnosticAnalyzer, new() =>
        AnalyzeAsync<TAnalyzer>(MethodWith(statement), cancellationToken);

    public static Task<ImmutableArray<Diagnostic>> AnalyzeAsync<TAnalyzer>(string source, CancellationToken cancellationToken)
        where TAnalyzer : DiagnosticAnalyzer, new() =>
        AnalyzeCompilationAsync(new TAnalyzer(), _shop.AddSyntaxTrees(Parse(source)), cancellationToken);

    /// <summary>
    /// Analyzes code in a project that does not have the package.
    /// </summary>
    public static Task<ImmutableArray<Diagnostic>> AnalyzeWithoutThePackageAsync<TAnalyzer>(string source, CancellationToken cancellationToken)
        where TAnalyzer : DiagnosticAnalyzer, new() =>
        AnalyzeCompilationAsync(
            new TAnalyzer(),
            CreateCompilation(source, References.RemoveAll(static reference => Path.GetFileName(reference.Display) == ResultsAssembly)),
            cancellationToken);

    public static async Task<ImmutableArray<Diagnostic>> AnalyzeCompilationAsync(DiagnosticAnalyzer analyzer, Compilation compilation, CancellationToken cancellationToken)
    {
        compilation.GetDiagnostics(cancellationToken).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        return await compilation.WithAnalyzers([analyzer]).GetAnalyzerDiagnosticsAsync(cancellationToken);
    }

    private static CSharpCompilation CreateCompilation(string source, ImmutableArray<MetadataReference> references) =>
        CSharpCompilation.Create("Shop", [Parse(source)], references, CompilationOptions);

    private static SyntaxTree Parse(string source) => CSharpSyntaxTree.ParseText(source, ParseOptions);
}
