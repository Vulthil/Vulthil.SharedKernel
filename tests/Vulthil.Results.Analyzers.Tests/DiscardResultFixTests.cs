using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Vulthil.Results.Analyzers.CodeFixes;
using Vulthil.xUnit;

namespace Vulthil.Results.Analyzers.Tests;

public sealed class DiscardResultFixTests : BaseUnitTestCase
{
    [Theory]
    [InlineData("shop.Save();", "_ = shop.Save();")]
    [InlineData("shop?.Reserve();", "_ = shop?.Reserve();")]
    [InlineData("await shop.SaveAsync().ConfigureAwait(false);", "_ = await shop.SaveAsync().ConfigureAwait(false);")]
    [InlineData("/* before */ shop.Save(); // after", "/* before */ _ = shop.Save(); // after")]
    [InlineData("shop.Save()\n    .Tap(() => { });", "_ = shop.Save()\n    .Tap(() => { });")]
    [InlineData("Action save = () => shop.Save();", "Action save = () => _ = shop.Save();")]
    [InlineData("Func<Task> save = async () => await shop.SaveAsync();", "Func<Task> save = async () => _ = await shop.SaveAsync();")]
    [InlineData("void Save() => shop.Save();", "void Save() => _ = shop.Save();")]
    [InlineData("new List<int>().ForEach(number => shop.Save());", "new List<int>().ForEach(number => _ = shop.Save());")]
    [InlineData("for (var index = 0; index < 3; shop.Save()) { index++; }", "for (var index = 0; index < 3; _ = shop.Save()) { index++; }")]
    public async Task TheFixWritesADiscard(string statement, string expected)
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = AddDocument(workspace, statement);

        // Act
        var action = (await GetFixesAsync(document)).ShouldHaveSingleItem();
        var changed = await ApplyAsync(action, document);

        // Assert
        (await changed.GetTextAsync(CancellationToken)).ToString().ShouldBe(ShopCode.MethodWith(expected));
        (await AnalyzeAsync(changed)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Action<int> save = _ => shop.Save();")]
    [InlineData("Action<int> save = _ => { shop.Save(); };")]
    [InlineData("var _ = 1; shop.Save();")]
    public async Task ThereIsNoFixWhenTheNameOfTheDiscardIsTaken(string statement)
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = AddDocument(workspace, statement);

        // Act
        var fixes = await GetFixesAsync(document);

        // Assert
        fixes.ShouldBeEmpty();
    }

    private static Document AddDocument(AdhocWorkspace workspace, string statement) => workspace
        .AddProject(ProjectInfo.Create(
            ProjectId.CreateNewId(),
            VersionStamp.Default,
            "Shop",
            "Shop",
            LanguageNames.CSharp,
            compilationOptions: ShopCode.CompilationOptions,
            parseOptions: ShopCode.ParseOptions,
            metadataReferences: ShopCode.References))
        .AddDocument("Shop.cs", ShopCode.Shop).Project
        .AddDocument("Program.cs", ShopCode.MethodWith(statement));

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(Document document) =>
        await ShopCode.AnalyzeCompilationAsync(new IgnoredResultAnalyzer(), (await document.Project.GetCompilationAsync(CancellationToken))!, CancellationToken);

    private static async Task<List<CodeAction>> GetFixesAsync(Document document)
    {
        var diagnostic = (await AnalyzeAsync(document)).ShouldHaveSingleItem();
        var actions = new List<CodeAction>();
        await new DiscardResultFix().RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), CancellationToken));
        return actions;
    }

    private static async Task<Document> ApplyAsync(CodeAction action, Document document)
    {
        var operations = await action.GetOperationsAsync(CancellationToken);
        return operations.OfType<ApplyChangesOperation>().ShouldHaveSingleItem().ChangedSolution.GetDocument(document.Id)!;
    }
}
