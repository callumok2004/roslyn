// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using System.Composition;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using Microsoft.CodeAnalysis.Contracts.EditAndContinue;
using Microsoft.CodeAnalysis.EditAndContinue;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Shared.Extensions;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.LanguageServer.HotReload;

/// <summary>
/// Tracks the hot reload session of the client's debugger and produces the updates it applies.
/// </summary>
[Export(typeof(HotReloadSession)), Shared]
[method: ImportingConstructor]
[method: Obsolete(MefConstruction.ImportingConstructorMessage, error: true)]
internal sealed class HotReloadSession(ILoggerFactory loggerFactory)
{
    private static readonly ActiveStatementSpanProvider s_noActiveStatementSpans = (_, _, _) => ValueTask.FromResult(ImmutableArray<ActiveStatementSpan>.Empty);

    private readonly ILogger _logger = loggerFactory.CreateLogger<HotReloadSession>();
    private readonly SemaphoreSlim _gate = new(initialCount: 1);

    private readonly Dictionary<Guid, string> _pdbPaths = [];
    private readonly Dictionary<Guid, string> _pendingPdbPaths = [];

    private IEditAndContinueService? _service;
    private DebuggingSessionId _sessionId;
    private ImmutableArray<string> _programs = [];
    private string? _directory;
    private int _generation;
    private bool _hasPendingUpdate;

    public async Task<bool> StartAsync(Solution solution, ImmutableArray<string> capabilities, ImmutableArray<string> programs, CancellationToken cancellationToken)
    {
        using (await _gate.DisposableWaitAsync(cancellationToken).ConfigureAwait(false))
        {
            End();

            var running = GetRunningProjects(solution, programs);
            if (running.IsEmpty)
                return false;

            var graph = solution.GetProjectDependencyGraph();
            var closure = running.Concat(running.SelectMany(graph.GetProjectsThatThisProjectTransitivelyDependsOn)).ToHashSet();

            // Later edits are compared with the content the files have now, so it has to be read before they change on disk.
            var texts =
                from projectId in closure
                from document in solution.GetRequiredProject(projectId).Documents
                select document.GetTextAsync(cancellationToken);

            await Task.WhenAll(texts).ConfigureAwait(false);

            var service = solution.Services.GetRequiredService<IEditAndContinueWorkspaceService>().Service;
            _sessionId = service.StartDebuggingSession(solution, new DebuggerState(capabilities), new SessionSourceTextProvider(solution), reportDiagnostics: true);
            _service = service;
            _programs = programs;
            _directory = Path.Combine(Path.GetTempPath(), "roslyn-hot-reload", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            return true;
        }
    }

    public async Task<HotReloadUpdates> EmitAsync(Solution solution, CancellationToken cancellationToken)
    {
        using (await _gate.DisposableWaitAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_service is not { } service)
                return new HotReloadUpdates { Status = "inactive" };

            CompletePending(applied: false);

            var running = GetRunningProjects(solution, _programs).ToImmutableDictionary(
                static id => id,
                static _ => new RunningProjectOptions { RestartWhenChangesHaveNoEffect = false });

            var results = await service.EmitSolutionUpdateAsync(_sessionId, solution, running, s_noActiveStatementSpans, cancellationToken).ConfigureAwait(false);
            _hasPendingUpdate = results.SolutionAction == SolutionAction.PendingUpdate;

            try
            {
                var updates = new List<HotReloadUpdate>();
                foreach (var update in results.ModuleUpdates.Updates)
                    updates.Add(Write(solution, update));

                var diagnostics = results.Dehydrate().GetAllDiagnostics();

                return new HotReloadUpdates
                {
                    Status = results.ModuleUpdates.Status switch
                    {
                        ModuleUpdateStatus.Ready => "ready",
                        ModuleUpdateStatus.Blocked => "blocked",
                        _ => "none",
                    },
                    Updates = [.. updates],
                    Diagnostics = [.. diagnostics.Select(static diagnostic => new HotReloadDiagnostic
                    {
                        Id = diagnostic.Id,
                        Message = diagnostic.Message,
                        Severity = diagnostic.Severity switch
                        {
                            ManagedHotReloadDiagnosticSeverity.Warning => "warning",
                            ManagedHotReloadDiagnosticSeverity.RestartRequired => "restart",
                            _ => "error",
                        },
                        Path = diagnostic.FilePath,
                        Line = diagnostic.Span.StartLine,
                        Column = diagnostic.Span.StartColumn,
                    })],
                    RestartRequired = !results.ProjectsToRestart.IsEmpty,
                };
            }
            catch
            {
                CompletePending(applied: false);
                throw;
            }
        }
    }

    public async Task CompleteAsync(bool applied, CancellationToken cancellationToken)
    {
        using (await _gate.DisposableWaitAsync(cancellationToken).ConfigureAwait(false))
            CompletePending(applied);
    }

    public async Task EndAsync(CancellationToken cancellationToken)
    {
        using (await _gate.DisposableWaitAsync(cancellationToken).ConfigureAwait(false))
            End();
    }

    private static ImmutableArray<ProjectId> GetRunningProjects(Solution solution, ImmutableArray<string> programs)
    {
        var running = solution.Projects.Where(project => programs.Any(program =>
            PathUtilities.Comparer.Equals(project.OutputFilePath, program) ||
            project.OutputFilePath is { } output && PathUtilities.Comparer.Equals(Path.ChangeExtension(output, null), Path.ChangeExtension(program, null))));

        return [.. running.Select(static project => project.Id)];
    }

    private void CompletePending(bool applied)
    {
        if (applied)
        {
            foreach (var (module, path) in _pendingPdbPaths)
                _pdbPaths[module] = path;
        }

        _pendingPdbPaths.Clear();

        if (!_hasPendingUpdate)
            return;

        _hasPendingUpdate = false;

        if (applied)
            _service!.CommitSolutionUpdate(_sessionId);
        else
            _service!.DiscardSolutionUpdate(_sessionId);
    }

    private void End()
    {
        if (_service is not { } service)
            return;

        CompletePending(applied: false);
        service.EndDebuggingSession(_sessionId);

        _service = null;
        _programs = [];
        _pdbPaths.Clear();
        _generation = 0;

        try
        {
            Directory.Delete(_directory!, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "Failed to delete hot reload files");
        }
    }

    private HotReloadUpdate Write(Solution solution, ManagedHotReloadUpdate update)
    {
        var prefix = Path.Combine(_directory!, $"{Path.GetFileNameWithoutExtension(update.ModuleName)}.{update.Module:N}.{++_generation}");
        var metadataPath = prefix + ".dmeta";
        var ilPath = prefix + ".dil";

        File.WriteAllBytes(metadataPath, [.. update.MetadataDelta]);
        File.WriteAllBytes(ilPath, [.. update.ILDelta]);

        string? pdbPath = null;
        if (MergePdb(solution, update) is { } pdb)
        {
            pdbPath = prefix + ".pdb";
            File.WriteAllBytes(pdbPath, pdb);
            _pendingPdbPaths[update.Module] = pdbPath;
        }

        return new HotReloadUpdate
        {
            Module = update.Module.ToString("D"),
            Name = update.ModuleName,
            MetadataPath = metadataPath,
            ILPath = ilPath,
            PdbPath = pdbPath,
            UpdatedMethods = [.. update.UpdatedMethods],
        };
    }

    private byte[]? MergePdb(Solution solution, ManagedHotReloadUpdate update)
    {
        try
        {
            using var baseline = OpenBaselinePdb(solution, update);
            if (baseline == null)
                return null;

            using var delta = MetadataReaderProvider.FromPortablePdbImage(update.PdbDelta);
            return MergedPdbBuilder.Merge(baseline.GetMetadataReader(), delta.GetMetadataReader(), update.SequencePoints);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            _logger.LogError(exception, "Failed to update the symbols of {Module}", update.ModuleName);
            return null;
        }
    }

    private MetadataReaderProvider? OpenBaselinePdb(Solution solution, ManagedHotReloadUpdate update)
    {
        if (_pdbPaths.TryGetValue(update.Module, out var previous))
            return MetadataReaderProvider.FromPortablePdbImage([.. File.ReadAllBytes(previous)]);

        if (solution.GetProject(update.ProjectId)?.CompilationOutputInfo.AssemblyPath is not { } assemblyPath)
            return null;

        using var peReader = new PEReader(File.OpenRead(assemblyPath));
        var metadata = peReader.GetMetadataReader();
        if (metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != update.Module)
            return null;

        return peReader.TryOpenAssociatedPortablePdb(assemblyPath, static path => File.Exists(path) ? new MemoryStream(File.ReadAllBytes(path)) : null, out var provider, out _)
            ? provider
            : null;
    }

    /// <summary>
    /// The client sends the text of open documents without the encoding of their files, so the checksum of an open document
    /// can differ from the one in the PDB although the content is the same.
    /// </summary>
    private sealed class SessionSourceTextProvider(Solution solution) : IPdbMatchingSourceTextProvider
    {
        private static readonly Encoding[] s_encodings = [new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), Encoding.UTF8];

        public async ValueTask<string?> TryGetMatchingSourceTextAsync(string filePath, ImmutableArray<byte> requiredChecksum, SourceHashAlgorithm checksumAlgorithm, CancellationToken cancellationToken)
        {
            foreach (var documentId in solution.GetDocumentIdsWithFilePath(filePath))
            {
                if (solution.GetDocument(documentId) is not { } document)
                    continue;

                var text = (await document.GetTextAsync(cancellationToken).ConfigureAwait(false)).ToString();

                foreach (var encoding in s_encodings)
                {
                    if (SourceText.From(text, encoding, checksumAlgorithm).GetChecksum().SequenceEqual(requiredChecksum))
                        return text;
                }
            }

            return null;
        }
    }

    private sealed class DebuggerState(ImmutableArray<string> capabilities) : IManagedHotReloadState
    {
        public ValueTask<ImmutableArray<ManagedActiveStatementDebugInfo>> GetActiveStatementsAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult(ImmutableArray<ManagedActiveStatementDebugInfo>.Empty);

        // The debugger keeps updates of modules that are not loaded yet and applies them on load.
        public ValueTask<ManagedHotReloadAvailability> GetAvailabilityAsync(Guid module, CancellationToken cancellationToken)
            => ValueTask.FromResult(new ManagedHotReloadAvailability(ManagedHotReloadAvailabilityStatus.Available));

        public ValueTask PrepareModuleForUpdateAsync(Guid module, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;

        public ValueTask<ImmutableArray<string>> GetUpdateCapabilitiesAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult(capabilities);
    }
}
