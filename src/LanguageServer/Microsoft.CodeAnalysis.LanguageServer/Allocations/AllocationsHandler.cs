// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Composition;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.LanguageServer.Handler;
using Roslyn.LanguageServer.Protocol;

namespace Microsoft.CodeAnalysis.LanguageServer.Allocations;

internal sealed class AllocationsParams
{
    [JsonPropertyName("textDocument")]
    public required TextDocumentIdentifier TextDocument { get; set; }
}

internal sealed class HiddenAllocation
{
    [JsonPropertyName("line")]
    public required int Line { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    /// <summary>
    /// What is boxed, captured or called, when that helps to find it.
    /// </summary>
    [JsonPropertyName("detail")]
    public string? Detail { get; init; }

    /// <summary>
    /// Null when the size depends on what happens at run time.
    /// </summary>
    [JsonPropertyName("bytes")]
    public int? Bytes { get; init; }

    /// <summary>
    /// Whether the line has a code action that removes the allocation.
    /// </summary>
    [JsonPropertyName("fixable")]
    public bool Fixable { get; set; }

    [JsonPropertyName("inLoop")]
    public bool InLoop { get; init; }
}

[ExportCSharpVisualBasicStatelessLspService(typeof(AllocationsHandler)), Shared]
[Method(MethodName)]
[method: ImportingConstructor]
[method: Obsolete(MefConstruction.ImportingConstructorMessage, error: true)]
internal sealed class AllocationsHandler() : ILspServiceDocumentRequestHandler<AllocationsParams, HiddenAllocation[]>
{
    public const string MethodName = "textDocument/_roslyn_allocations";

    public bool MutatesSolutionState => false;
    public bool RequiresLSPSolution => true;

    public TextDocumentIdentifier GetTextDocumentIdentifier(AllocationsParams request) => request.TextDocument;

    public async Task<HiddenAllocation[]> HandleRequestAsync(AllocationsParams request, RequestContext context, CancellationToken cancellationToken)
    {
        var document = await context.GetRequiredDocumentAsync(cancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);

        if (model is null)
            return [];

        var found = AllocationFinder.Find(model, cancellationToken);
        var copies = document.Project.Language == LanguageNames.CSharp ? CopyFinder.Find(model, cancellationToken) : [];

        if (document.Project.Language == LanguageNames.CSharp && found.Length > 0)
        {
            var root = await model.SyntaxTree.GetRootAsync(cancellationToken).ConfigureAwait(false);
            var lines = new HashSet<int>();

            foreach (var fix in AllocationFixes.Find(root, root.FullSpan, model, cancellationToken))
                lines.Add(model.SyntaxTree.GetLineSpan(fix.Span, cancellationToken).StartLinePosition.Line);

            foreach (var allocation in found)
                allocation.Fixable = lines.Contains(allocation.Line);
        }

        return [.. found, .. copies.Select(copy => new HiddenAllocation
        {
            Line = model.SyntaxTree.GetLineSpan(copy.Span, cancellationToken).StartLinePosition.Line,
            Kind = "copy",
            Detail = copy.Detail,
            Bytes = copy.Bytes,
            InLoop = copy.InLoop,
            Fixable = copy.Declaration is not null,
        })];
    }
}
