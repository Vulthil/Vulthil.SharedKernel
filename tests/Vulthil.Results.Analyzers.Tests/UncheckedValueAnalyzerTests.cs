using Microsoft.CodeAnalysis;
using Vulthil.xUnit;

namespace Vulthil.Results.Analyzers.Tests;

public sealed class UncheckedValueAnalyzerTests : BaseUnitTestCase
{
    public static TheoryData<string, string> ValuesThatNobodyChecks => new()
    {
        { "var result = shop.Count(); Console.WriteLine(result.Value);", "result" },
        { "Result<int> result; result = shop.Count(); Console.WriteLine(result.Value);", "result" },
        { "var result = shop.Count(); Func<int> read = () => result.Value;", "result" },
        { "var result = shop.Count().TapError(_ => { }); Console.WriteLine(result.Value);", "result" },
        { "Console.WriteLine(shop.Count().Value);", "Count" },
        { "Console.WriteLine(shop.Count().TapError(_ => { }).Value);", "TapError" },
        { "Console.WriteLine(shop.Send(new Ship()).Map(count => count + 1).Value);", "Map" },
        { "Console.WriteLine((await shop.CountAsync()).Value);", "CountAsync" },
        { "Console.WriteLine((await shop.CountAsync().ConfigureAwait(false)).Value);", "CountAsync" },
        { "var counting = shop.CountAsync(); Console.WriteLine((await counting).Value);", "counting" },
    };

    public static TheoryData<string> OtherValues =>
    [
        "var result = shop.Count(); if (result.IsSuccess) { Console.WriteLine(result.Value); }",
        "var result = shop.Count(); if (result is { IsFailure: true }) { return; } Console.WriteLine(result.Value);",
        "var result = shop.Count(); result.ShouldNotBeNull(); Console.WriteLine(result.Value);",
        "var first = shop.CountAsync(); var second = shop.CountAsync(); await Task.WhenAll(first, second); Console.WriteLine((await first).Value);",
        "Console.WriteLine(shop.Count().Recover(_ => 0).Value);",
        "var result = shop.Count().Recover(_ => 0); Console.WriteLine(result.Value);",
        "Console.WriteLine(shop.Count().ShouldNotBeNull().Value);",
        "foreach (var result in new List<Result<int>>().Where(result => result.IsSuccess)) { Console.WriteLine(result.Value); }",
        "var results = new List<Result<int>>(); Console.WriteLine(results[0].Value);",
        "Console.WriteLine(new List<Result<int>>().First(result => result.IsSuccess).Value);",
        "var first = new List<Result<int>>().First(result => result.IsSuccess); Console.WriteLine(first.Value);",
        "var values = new List<Result<int>>().Select(result => result.Value);",
        "int Read(Result<int> result) => result.Value;",
        "Console.WriteLine(new Lazy<int>(() => 1).Value);",
        "int Next() => 1; Result<int> result = Next(); Console.WriteLine(result.Value);",
        "var result = Result.Success(1); Console.WriteLine(result.Value);",
        "Console.WriteLine(Result.Success(1).Value);",
    ];

    [Theory]
    [MemberData(nameof(ValuesThatNobodyChecks))]
    public async Task AValueThatNobodyChecksIsReported(string statement, string name)
    {
        // Act
        var diagnostics = await ShopCode.AnalyzeStatementAsync<UncheckedValueAnalyzer>(statement, CancellationToken);

        // Assert
        var diagnostic = diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("VRES003");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Warning);
        diagnostic.GetMessage(null).ShouldBe($"The value of '{name}' is read without a check, and a failure throws an exception here. Check 'IsSuccess' first, or use 'Match', 'Map' or 'Bind'.");
    }

    [Theory]
    [MemberData(nameof(OtherValues))]
    public async Task AnotherValueIsNotReported(string statement)
    {
        // Act
        var diagnostics = await ShopCode.AnalyzeStatementAsync<UncheckedValueAnalyzer>(statement, CancellationToken);

        // Assert
        diagnostics.ShouldBeEmpty();
    }
}
