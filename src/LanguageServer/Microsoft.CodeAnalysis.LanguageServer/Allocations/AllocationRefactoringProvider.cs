// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Composition;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;

namespace Microsoft.CodeAnalysis.LanguageServer.Allocations;

[ExportCodeRefactoringProvider(LanguageNames.CSharp, Name = "RemoveHiddenAllocation"), Shared]
[method: ImportingConstructor]
[method: Obsolete(MefConstruction.ImportingConstructorMessage, error: true)]
internal sealed class AllocationRefactoringProvider() : CodeRefactoringProvider
{
    public override async Task ComputeRefactoringsAsync(CodeRefactoringContext context)
    {
        var (document, span, cancellationToken) = (context.Document, context.Span, context.CancellationToken);
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);

        if (root is null || model is null)
            return;

        // The hint sits at the end of the line, so the caret can be anywhere on it.
        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        var line = text.Lines.GetLineFromPosition(span.Start).Span;
        var titles = new HashSet<string>();

        // The hint promises the fix, so it goes first unless the line has an error to fix.
        var priority = model.GetDiagnostics(line, cancellationToken).Any(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) ? CodeActionPriority.Default : CodeActionPriority.High;

        void Register(CodeAction action, TextSpan span)
        {
            action.CustomTags = action.CustomTags.Add(CodeAction.CanBeHighPriorityTag);
            context.RegisterRefactoring(action, span);
        }

        foreach (var fix in AllocationFixes.Find(root, line, model, cancellationToken))
        {
            if (text.Lines.GetLineFromPosition(fix.Span.Start).Span != line || !titles.Add(fix.Title))
                continue;

            Register(CodeAction.Create(fix.Title, async cancellation =>
            {
                var editor = await DocumentEditor.CreateAsync(document, cancellation).ConfigureAwait(false);
                fix.Apply(editor);
                return editor.GetChangedDocument();
            }, fix.Title, priority), fix.Span);
        }

        foreach (var copy in CopyFinder.Find(model, cancellationToken, line))
        {
            if (copy.Declaration is not { } declaration || text.Lines.GetLineFromPosition(copy.Span.Start).Span != line)
                continue;

            var title = declaration is IParameterSymbol ? $"Remove copy: take '{declaration.Name}' by 'in'" : $"Remove copy: make '{((IMethodSymbol)declaration).AssociatedSymbol?.Name ?? declaration.Name}' readonly";

            if (!titles.Add(title) || declaration is IParameterSymbol parameter && await IsUsedAsDelegateAsync(parameter.ContainingSymbol, document.Project.Solution, cancellationToken).ConfigureAwait(false))
                continue;

            Register(CodeAction.Create(title, cancellation => RemoveCopyAsync(document.Project.Solution, declaration.OriginalDefinition, cancellation), title, priority), copy.Span);
        }
    }

    private static async Task<bool> IsUsedAsDelegateAsync(ISymbol method, Solution solution, CancellationToken cancellationToken)
    {
        foreach (var reference in await SymbolFinder.FindReferencesAsync(method, solution, cancellationToken).ConfigureAwait(false))
        {
            foreach (var location in reference.Locations)
            {
                var root = await location.Document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                var name = root?.FindToken(location.Location.SourceSpan.Start).Parent;

                while (name?.Parent is SimpleNameSyntax or MemberAccessExpressionSyntax or MemberBindingExpressionSyntax && (name.Parent is not MemberAccessExpressionSyntax access || access.Name == name))
                    name = name.Parent;

                if (name?.Parent is not InvocationExpressionSyntax)
                    return true;
            }
        }

        return false;
    }

    private static async Task<Solution> RemoveCopyAsync(Solution solution, ISymbol declaration, CancellationToken cancellationToken)
    {
        var node = await declaration.DeclaringSyntaxReferences[0].GetSyntaxAsync(cancellationToken).ConfigureAwait(false);
        var document = solution.GetDocument(node.SyntaxTree)!;
        var editor = await DocumentEditor.CreateAsync(document, cancellationToken).ConfigureAwait(false);

        switch (node)
        {
            case ParameterSyntax parameter:
                editor.ReplaceNode(parameter, parameter.WithType(parameter.Type!.WithoutLeadingTrivia())
                    .WithModifiers(parameter.Modifiers.Add(SyntaxFactory.Token(SyntaxKind.InKeyword).WithTrailingTrivia(SyntaxFactory.Space)))
                    .WithLeadingTrivia(parameter.GetLeadingTrivia()));
                break;

            case AccessorDeclarationSyntax { Parent: AccessorListSyntax { Accessors.Count: > 1 } } accessor:
                editor.ReplaceNode(accessor, accessor.WithoutLeadingTrivia()
                    .WithModifiers(accessor.Modifiers.Add(SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword).WithTrailingTrivia(SyntaxFactory.Space)))
                    .WithLeadingTrivia(accessor.GetLeadingTrivia()));
                break;

            default:
                var member = node.FirstAncestorOrSelf<MemberDeclarationSyntax>()!;
                editor.SetModifiers(member, editor.Generator.GetModifiers(member).WithIsReadOnly(true));
                break;
        }

        return editor.GetChangedDocument().Project.Solution;
    }
}
