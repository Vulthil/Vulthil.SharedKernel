using Microsoft.CodeAnalysis;
using Vulthil.xUnit;

namespace Vulthil.Results.Analyzers.Tests;

public sealed class UnreadResultAnalyzerTests : BaseUnitTestCase
{
    public static TheoryData<string, string> VariablesThatNobodyReads => new()
    {
        { "var result = shop.Save();", "result" },
        { "var result = await shop.SaveAsync();", "result" },
        { "var outcome = shop.Reserve();", "outcome" },
        { "var saving = shop.SaveAsync();", "saving" },
        { "var result = shop.Save().Tap(() => { });", "result" },
        { "Result? result = null; result = shop.Save();", "result" },
        { "Result result; result = shop.Save(); result = shop.Save();", "result" },
        { "Result? result = null; result ??= shop.Save();", "result" },
        { "Action save = () => { var result = shop.Save(); };", "result" },
        { "void Save() { var result = shop.Save(); }", "result" },
    };

    public static TheoryData<string> OtherVariables =>
    [
        "var result = shop.Save(); if (result.IsFailure) { }",
        "var result = shop.Count(); Console.WriteLine(result.Value);",
        "var result = shop.Save(); Action print = () => Console.WriteLine(result.IsFailure);",
        "var saving = shop.SaveAsync(); await saving;",
        "Result result; new List<Result>().Add(result = shop.Save());",
        "var result = shop.Save().TapError(_ => { });",
        "var result = await shop.CountAsync().RecoverAsync(_ => 0);",
        "var _ = shop.Save();",
        "_ = shop.Save();",
        "Result? result = null;",
        "Result<int> result = 5;",
        "var count = await shop.PingAsync();",
        "foreach (var result in new List<Result>()) { }",
    ];

    [Theory]
    [MemberData(nameof(VariablesThatNobodyReads))]
    public async Task AVariableThatNobodyReadsIsReported(string statement, string name)
    {
        // Act
        var diagnostics = await ShopCode.AnalyzeStatementAsync<UnreadResultAnalyzer>(statement, CancellationToken);

        // Assert
        var diagnostic = diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("VRES002");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Warning);
        diagnostic.GetMessage(null).ShouldBe($"No code reads the result in '{name}', so a failure is lost. Handle the result or return it. To ignore it on purpose, assign it to '_'.");
    }

    [Theory]
    [MemberData(nameof(OtherVariables))]
    public async Task AnotherVariableIsNotReported(string statement)
    {
        // Act
        var diagnostics = await ShopCode.AnalyzeStatementAsync<UnreadResultAnalyzer>(statement, CancellationToken);

        // Assert
        diagnostics.ShouldBeEmpty();
    }
}
