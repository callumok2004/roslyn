// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Composition;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.Editing;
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

        foreach (var fix in AllocationFixes.Find(root, line, model, cancellationToken))
        {
            if (text.Lines.GetLineFromPosition(fix.Span.Start).Span != line || !titles.Add(fix.Title))
                continue;

            context.RegisterRefactoring(CodeAction.Create(fix.Title, async cancellation =>
            {
                var editor = await DocumentEditor.CreateAsync(document, cancellation).ConfigureAwait(false);
                fix.Apply(editor);
                return editor.GetChangedDocument();
            }, fix.Title), fix.Span);
        }
    }
}
