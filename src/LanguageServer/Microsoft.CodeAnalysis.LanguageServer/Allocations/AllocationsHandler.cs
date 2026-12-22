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
        return model is null ? [] : AllocationFinder.Find(model, cancellationToken);
    }
}
