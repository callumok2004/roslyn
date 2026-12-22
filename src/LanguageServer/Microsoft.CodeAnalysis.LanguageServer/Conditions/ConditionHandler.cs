// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Composition;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.LanguageServer.Handler;
using Microsoft.CodeAnalysis.Text;
using Roslyn.LanguageServer.Protocol;

namespace Microsoft.CodeAnalysis.LanguageServer.Conditions;

internal sealed class ConditionParams
{
    [JsonPropertyName("textDocument")]
    public required TextDocumentIdentifier TextDocument { get; set; }

    /// <summary>
    /// Where the debugger stopped.
    /// </summary>
    [JsonPropertyName("position")]
    public required Position Position { get; set; }
}

internal sealed class ConditionNode
{
    /// <summary>
    /// "and", "or", "not" or "leaf".
    /// </summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("parts")]
    public ConditionNode[]? Parts { get; init; }

    [JsonPropertyName("text")]
    public string? Text { get; init; }

    [JsonPropertyName("line")]
    public int Line { get; init; }

    /// <summary>
    /// Where the part is on its line. Both are zero when it spans several lines.
    /// </summary>
    [JsonPropertyName("start")]
    public int Start { get; init; }

    [JsonPropertyName("end")]
    public int End { get; init; }

    /// <summary>
    /// An expression for the debugger, or null when evaluating it could change something.
    /// </summary>
    [JsonPropertyName("evaluate")]
    public string? Evaluate { get; init; }

    /// <summary>
    /// The expressions whose values explain the outcome.
    /// </summary>
    [JsonPropertyName("values")]
    public string[]? Values { get; init; }

    /// <summary>
    /// How the debugger shows the null or enum member that the first value is compared with, which it can't compare itself.
    /// </summary>
    [JsonPropertyName("expected")]
    public string? Expected { get; init; }

    /// <summary>
    /// Whether the part is true when the value is anything but <see cref="Expected"/>.
    /// </summary>
    [JsonPropertyName("negated")]
    public bool Negated { get; init; }
}

[ExportCSharpVisualBasicStatelessLspService(typeof(ConditionHandler)), Shared]
[Method(MethodName)]
[method: ImportingConstructor]
[method: Obsolete(MefConstruction.ImportingConstructorMessage, error: true)]
internal sealed class ConditionHandler() : ILspServiceDocumentRequestHandler<ConditionParams, ConditionNode?>
{
    public const string MethodName = "textDocument/_roslyn_condition";

    public bool MutatesSolutionState => false;
    public bool RequiresLSPSolution => true;

    public TextDocumentIdentifier GetTextDocumentIdentifier(ConditionParams request) => request.TextDocument;

    public async Task<ConditionNode?> HandleRequestAsync(ConditionParams request, RequestContext context, CancellationToken cancellationToken)
    {
        var document = await context.GetRequiredDocumentAsync(cancellationToken).ConfigureAwait(false);

        if (document.Project.Language != LanguageNames.CSharp)
            return null;

        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);

        if (request.Position.Line >= text.Lines.Count)
            return null;

        var line = text.Lines[request.Position.Line];
        var position = Math.Min(line.Start + request.Position.Character, line.End);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);

        return model is null ? null : ConditionFinder.Find(model, position, cancellationToken);
    }
}
