using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Vulthil.Results.Analyzers.CodeFixes;

/// <summary>
/// Writes <c>_ =</c> before an ignored result, so the code says that it ignores the result on purpose.
/// </summary>
[Shared]
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(DiscardResultFix))]
internal sealed class DiscardResultFix : CodeFixProvider
{
    private const string Title = "Ignore the result on purpose";
    private const string Discard = "_";

    public override ImmutableArray<string> FixableDiagnosticIds => ["VRES001"];

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var model = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);

        // With a parameter or a variable of this name, '_ =' is an assignment to it.
        if (root?.FindNode(context.Span, getInnermostNodeForTie: true) is not ExpressionSyntax ignored ||
            model is null ||
            !model.LookupSymbols(ignored.SpanStart, name: Discard).IsEmpty)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                Title,
                _ => Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(ignored, Discarded(ignored)))),
                equivalenceKey: nameof(DiscardResultFix)),
            context.Diagnostics);
    }

    // Every token has its own trivia, because the editor formats the tokens that the factory gives elastic trivia.
    private static AssignmentExpressionSyntax Discarded(ExpressionSyntax value)
    {
        var space = SyntaxFactory.TriviaList(SyntaxFactory.Space);
        var discard = SyntaxFactory.Identifier(value.GetLeadingTrivia(), SyntaxKind.UnderscoreToken, Discard, Discard, space);
        var assign = SyntaxFactory.Token(SyntaxFactory.TriviaList(), SyntaxKind.EqualsToken, space);

        return SyntaxFactory.AssignmentExpression(SyntaxKind.SimpleAssignmentExpression, SyntaxFactory.IdentifierName(discard), assign, value.WithoutLeadingTrivia());
    }
}
