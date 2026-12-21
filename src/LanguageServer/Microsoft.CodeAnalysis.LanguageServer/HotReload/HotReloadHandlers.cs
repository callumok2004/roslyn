// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Composition;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.LanguageServer.Handler;

namespace Microsoft.CodeAnalysis.LanguageServer.HotReload;

internal sealed class HotReloadStartParams
{
    [JsonPropertyName("capabilities")]
    public required string[] Capabilities { get; set; }

    /// <summary>
    /// Output paths of the programs being debugged.
    /// </summary>
    [JsonPropertyName("programs")]
    public required string[] Programs { get; set; }
}

internal sealed class HotReloadCompleteParams
{
    [JsonPropertyName("applied")]
    public required bool Applied { get; set; }
}

internal sealed class HotReloadUpdates
{
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("updates")]
    public HotReloadUpdate[] Updates { get; init; } = [];

    [JsonPropertyName("diagnostics")]
    public HotReloadDiagnostic[] Diagnostics { get; init; } = [];

    [JsonPropertyName("restartRequired")]
    public bool RestartRequired { get; init; }
}

internal sealed class HotReloadUpdate
{
    [JsonPropertyName("module")]
    public required string Module { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("metadataPath")]
    public required string MetadataPath { get; init; }

    [JsonPropertyName("ilPath")]
    public required string ILPath { get; init; }

    [JsonPropertyName("pdbPath")]
    public required string? PdbPath { get; init; }

    [JsonPropertyName("updatedMethods")]
    public required int[] UpdatedMethods { get; init; }
}

internal sealed class HotReloadDiagnostic
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("message")]
    public required string Message { get; init; }

    [JsonPropertyName("severity")]
    public required string Severity { get; init; }

    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("line")]
    public required int Line { get; init; }

    [JsonPropertyName("column")]
    public required int Column { get; init; }
}

[ExportCSharpVisualBasicStatelessLspService(typeof(HotReloadStartHandler)), Shared]
[Method(MethodName)]
[method: ImportingConstructor]
[method: Obsolete(MefConstruction.ImportingConstructorMessage, error: true)]
internal sealed class HotReloadStartHandler(HotReloadSession session) : ILspServiceRequestHandler<HotReloadStartParams, bool>
{
    internal const string MethodName = "workspace/_roslyn_hotReloadStart";

    public bool MutatesSolutionState => false;
    public bool RequiresLSPSolution => true;

    public async Task<bool> HandleRequestAsync(HotReloadStartParams request, RequestContext context, CancellationToken cancellationToken)
    {
        var solution = await context.GetRequiredSolutionAsync(cancellationToken).ConfigureAwait(false);
        return await session.StartAsync(solution, [.. request.Capabilities], [.. request.Programs], cancellationToken).ConfigureAwait(false);
    }
}

[ExportCSharpVisualBasicStatelessLspService(typeof(HotReloadEmitHandler)), Shared]
[Method(MethodName)]
[method: ImportingConstructor]
[method: Obsolete(MefConstruction.ImportingConstructorMessage, error: true)]
internal sealed class HotReloadEmitHandler(HotReloadSession session) : ILspServiceRequestHandler<HotReloadUpdates>
{
    internal const string MethodName = "workspace/_roslyn_hotReloadEmit";

    public bool MutatesSolutionState => false;
    public bool RequiresLSPSolution => true;

    public async Task<HotReloadUpdates> HandleRequestAsync(RequestContext context, CancellationToken cancellationToken)
    {
        var solution = await context.GetRequiredSolutionAsync(cancellationToken).ConfigureAwait(false);
        return await session.EmitAsync(solution, cancellationToken).ConfigureAwait(false);
    }
}

[ExportCSharpVisualBasicStatelessLspService(typeof(HotReloadCompleteHandler)), Shared]
[Method(MethodName)]
[method: ImportingConstructor]
[method: Obsolete(MefConstruction.ImportingConstructorMessage, error: true)]
internal sealed class HotReloadCompleteHandler(HotReloadSession session) : ILspServiceRequestHandler<HotReloadCompleteParams, bool>
{
    internal const string MethodName = "workspace/_roslyn_hotReloadComplete";

    public bool MutatesSolutionState => false;
    public bool RequiresLSPSolution => false;

    public async Task<bool> HandleRequestAsync(HotReloadCompleteParams request, RequestContext context, CancellationToken cancellationToken)
    {
        await session.CompleteAsync(request.Applied, cancellationToken).ConfigureAwait(false);
        return true;
    }
}

[ExportCSharpVisualBasicStatelessLspService(typeof(HotReloadEndHandler)), Shared]
[Method(MethodName)]
[method: ImportingConstructor]
[method: Obsolete(MefConstruction.ImportingConstructorMessage, error: true)]
internal sealed class HotReloadEndHandler(HotReloadSession session) : ILspServiceRequestHandler<bool>
{
    internal const string MethodName = "workspace/_roslyn_hotReloadEnd";

    public bool MutatesSolutionState => false;
    public bool RequiresLSPSolution => false;

    public async Task<bool> HandleRequestAsync(RequestContext context, CancellationToken cancellationToken)
    {
        await session.EndAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
}
