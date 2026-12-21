// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.CodeAnalysis.Contracts.EditAndContinue;

namespace Microsoft.CodeAnalysis.LanguageServer.HotReload;

/// <summary>
/// Combines the Portable PDB of a module generation with the PDB delta of the next generation into a complete Portable PDB,
/// so a debugger can keep reading the symbols of an updated module the same way as those of any other module.
/// </summary>
internal sealed class MergedPdbBuilder
{
    private const int HiddenLine = SequencePoint.HiddenLine;

    private readonly MetadataReader _baseline;
    private readonly MetadataReader _delta;
    private readonly ImmutableArray<SequencePointUpdates> _lineUpdates;
    private readonly MetadataBuilder _builder = new();

    private readonly Dictionary<string, DocumentHandle> _documents = new(StringComparer.Ordinal);
    private readonly Dictionary<(MetadataReader, ImportScopeHandle), ImportScopeHandle> _importScopes = [];
    private readonly Dictionary<int, int> _deltaRows = [];
    private readonly Dictionary<string, ImmutableArray<SourceLineUpdate>> _lineUpdatesByFile = new(StringComparer.OrdinalIgnoreCase);

    private MergedPdbBuilder(MetadataReader baseline, MetadataReader delta, ImmutableArray<SequencePointUpdates> lineUpdates)
    {
        _baseline = baseline;
        _delta = delta;
        _lineUpdates = lineUpdates;
    }

    public static byte[] Merge(MetadataReader baseline, MetadataReader delta, ImmutableArray<SequencePointUpdates> lineUpdates)
        => new MergedPdbBuilder(baseline, delta, lineUpdates).Build();

    private byte[] Build()
    {
        foreach (var update in _lineUpdates)
            _lineUpdatesByFile[update.FileName] = update.LineUpdates;

        var methodCount = _baseline.MethodDebugInformation.Count;
        var deltaRow = 0;

        // Method debug information rows of a delta are listed in EncMap order.
        foreach (var handle in _delta.GetEditAndContinueMapEntries())
        {
            if (handle.Kind != HandleKind.MethodDebugInformation)
                continue;

            var methodRow = MetadataTokens.GetRowNumber(handle);
            _deltaRows[methodRow] = ++deltaRow;
            methodCount = Math.Max(methodCount, methodRow);
        }

        AddDocuments();

        for (var row = 1; row <= methodCount; row++)
            AddMethod(row);

        CopyCustomDebugInformation(_baseline, EntityHandle.ModuleDefinition, EntityHandle.ModuleDefinition);

        var rowCounts = new int[MetadataTokens.TableCount];
        rowCounts[(int)TableIndex.MethodDef] = methodCount;

        var header = _baseline.DebugMetadataHeader;
        var id = header != null ? new BlobContentId(header.Id) : default;
        var pdb = new PortablePdbBuilder(_builder, [.. rowCounts], header?.EntryPoint ?? default, _ => id);

        var blob = new BlobBuilder();
        pdb.Serialize(blob);
        return blob.ToArray();
    }

    private void AddDocuments()
    {
        var latest = new Dictionary<string, (MetadataReader reader, DocumentHandle handle)>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var reader in new[] { _baseline, _delta })
        {
            foreach (var handle in reader.Documents)
            {
                var name = reader.GetString(reader.GetDocument(handle).Name);
                if (!latest.ContainsKey(name))
                    order.Add(name);

                latest[name] = (reader, handle);
            }
        }

        foreach (var name in order)
        {
            var (reader, handle) = latest[name];
            var document = reader.GetDocument(handle);

            var merged = _builder.AddDocument(
                _builder.GetOrAddDocumentName(name),
                _builder.GetOrAddGuid(reader.GetGuid(document.HashAlgorithm)),
                _builder.GetOrAddBlob(reader.GetBlobBytes(document.Hash)),
                _builder.GetOrAddGuid(reader.GetGuid(document.Language)));

            _documents.Add(name, merged);
            CopyCustomDebugInformation(reader, handle, merged);
        }
    }

    private void AddMethod(int row)
    {
        var isUpdated = _deltaRows.TryGetValue(row, out var deltaRow);
        var reader = isUpdated ? _delta : _baseline;

        if (!isUpdated && row > _baseline.MethodDebugInformation.Count)
        {
            _builder.AddMethodDebugInformation(default, default);
            return;
        }

        var info = reader.GetMethodDebugInformation(MetadataTokens.MethodDebugInformationHandle(isUpdated ? deltaRow : row));
        AddSequencePoints(reader, info, shiftLines: !isUpdated);

        // All tables of a delta refer to a method by its position in the delta, except for the kickoff methods of state machines.
        var method = MetadataTokens.MethodDefinitionHandle(row);
        var sourceMethod = MetadataTokens.MethodDefinitionHandle(isUpdated ? deltaRow : row);
        var kickoff = info.GetStateMachineKickoffMethod();
        if (!kickoff.IsNil)
            _builder.AddStateMachineMethod(method, kickoff);

        foreach (var scopeHandle in reader.GetLocalScopes(sourceMethod))
        {
            var scope = reader.GetLocalScope(scopeHandle);
            var variables = MetadataTokens.LocalVariableHandle(_builder.GetRowCount(TableIndex.LocalVariable) + 1);
            var constants = MetadataTokens.LocalConstantHandle(_builder.GetRowCount(TableIndex.LocalConstant) + 1);

            foreach (var handle in scope.GetLocalVariables())
            {
                var variable = reader.GetLocalVariable(handle);
                var merged = _builder.AddLocalVariable(variable.Attributes, variable.Index, _builder.GetOrAddString(reader.GetString(variable.Name)));
                CopyCustomDebugInformation(reader, handle, merged);
            }

            foreach (var handle in scope.GetLocalConstants())
            {
                var constant = reader.GetLocalConstant(handle);
                var merged = _builder.AddLocalConstant(_builder.GetOrAddString(reader.GetString(constant.Name)), CopyBlob(reader, constant.Signature));
                CopyCustomDebugInformation(reader, handle, merged);
            }

            _builder.AddLocalScope(method, GetImportScope(reader, scope.ImportScope), variables, constants, scope.StartOffset, scope.Length);
        }

        CopyCustomDebugInformation(reader, sourceMethod, method);
    }

    private void AddSequencePoints(MetadataReader reader, MethodDebugInformation info, bool shiftLines)
    {
        if (info.SequencePointsBlob.IsNil)
        {
            _builder.AddMethodDebugInformation(info.Document.IsNil ? default : GetDocument(reader, info.Document), default);
            return;
        }

        if (!info.Document.IsNil && (!shiftLines || GetLineUpdates(reader, info.Document).IsEmpty))
        {
            _builder.AddMethodDebugInformation(GetDocument(reader, info.Document), CopyBlob(reader, info.SequencePointsBlob));
            return;
        }

        var points = info.GetSequencePoints().ToImmutableArray();
        var blob = new BlobBuilder();
        blob.WriteCompressedInteger(info.LocalSignature.IsNil ? 0 : MetadataTokens.GetRowNumber(info.LocalSignature));

        if (points.IsEmpty)
        {
            _builder.AddMethodDebugInformation(info.Document.IsNil ? default : GetDocument(reader, info.Document), default);
            return;
        }

        var currentDocument = points[0].Document;
        if (info.Document.IsNil)
            blob.WriteCompressedInteger(MetadataTokens.GetRowNumber(GetDocument(reader, currentDocument)));

        var previousLine = -1;
        var previousColumn = -1;

        for (var i = 0; i < points.Length; i++)
        {
            var point = points[i];

            if (point.Document != currentDocument)
            {
                currentDocument = point.Document;
                blob.WriteCompressedInteger(0);
                blob.WriteCompressedInteger(MetadataTokens.GetRowNumber(GetDocument(reader, currentDocument)));
            }

            blob.WriteCompressedInteger(i == 0 ? point.Offset : point.Offset - points[i - 1].Offset);

            if (point.StartLine == HiddenLine)
            {
                blob.WriteInt16(0);
                continue;
            }

            var shift = shiftLines ? GetLineShift(GetLineUpdates(reader, point.Document), point.StartLine) : 0;
            var startLine = point.StartLine + shift;
            var lines = point.EndLine - point.StartLine;
            var columns = point.EndColumn - point.StartColumn;

            blob.WriteCompressedInteger(lines);
            if (lines == 0)
                blob.WriteCompressedInteger(columns);
            else
                blob.WriteCompressedSignedInteger(columns);

            if (previousLine < 0)
            {
                blob.WriteCompressedInteger(startLine);
                blob.WriteCompressedInteger(point.StartColumn);
            }
            else
            {
                blob.WriteCompressedSignedInteger(startLine - previousLine);
                blob.WriteCompressedSignedInteger(point.StartColumn - previousColumn);
            }

            previousLine = startLine;
            previousColumn = point.StartColumn;
        }

        _builder.AddMethodDebugInformation(info.Document.IsNil ? default : GetDocument(reader, info.Document), _builder.GetOrAddBlob(blob));
    }

    private ImmutableArray<SourceLineUpdate> GetLineUpdates(MetadataReader reader, DocumentHandle handle)
        => _lineUpdatesByFile.Count > 0 && _lineUpdatesByFile.TryGetValue(reader.GetString(reader.GetDocument(handle).Name), out var updates) ? updates : [];

    /// <summary>
    /// Each update applies from its old line up to the old line of the next one. Lines of the updates are 0-based.
    /// </summary>
    private static int GetLineShift(ImmutableArray<SourceLineUpdate> updates, int line)
    {
        var shift = 0;
        foreach (var update in updates)
        {
            if (update.OldLine > line - 1)
                break;

            shift = update.NewLine - update.OldLine;
        }

        return shift;
    }

    private DocumentHandle GetDocument(MetadataReader reader, DocumentHandle handle)
        => _documents[reader.GetString(reader.GetDocument(handle).Name)];

    private ImportScopeHandle GetImportScope(MetadataReader reader, ImportScopeHandle handle)
    {
        if (handle.IsNil)
            return default;

        if (_importScopes.TryGetValue((reader, handle), out var merged))
            return merged;

        var scope = reader.GetImportScope(handle);
        var parent = GetImportScope(reader, scope.Parent);
        var blob = new BlobBuilder();

        foreach (var import in scope.GetImports())
        {
            blob.WriteCompressedInteger((int)import.Kind);

            if (import.Kind is ImportDefinitionKind.ImportAssemblyReferenceAlias or >= ImportDefinitionKind.AliasAssemblyReference)
                WriteBlobReference(import.Alias);

            if (import.Kind is ImportDefinitionKind.ImportXmlNamespace)
                WriteBlobReference(import.Alias);

            if (import.Kind is ImportDefinitionKind.ImportAssemblyNamespace or ImportDefinitionKind.AliasAssemblyReference or ImportDefinitionKind.AliasAssemblyNamespace)
                blob.WriteCompressedInteger(MetadataTokens.GetRowNumber(import.TargetAssembly));

            if (import.Kind is ImportDefinitionKind.ImportNamespace or ImportDefinitionKind.ImportAssemblyNamespace or ImportDefinitionKind.ImportXmlNamespace
                or ImportDefinitionKind.AliasNamespace or ImportDefinitionKind.AliasAssemblyNamespace)
            {
                WriteBlobReference(import.TargetNamespace);
            }

            if (import.Kind is ImportDefinitionKind.ImportType or ImportDefinitionKind.AliasType)
                blob.WriteCompressedInteger(CodedIndex.TypeDefOrRefOrSpec(import.TargetType));
        }

        merged = _builder.AddImportScope(parent, _builder.GetOrAddBlob(blob));
        _importScopes.Add((reader, handle), merged);
        return merged;

        void WriteBlobReference(BlobHandle value)
            => blob.WriteCompressedInteger(MetadataTokens.GetHeapOffset(CopyBlob(reader, value)));
    }

    private void CopyCustomDebugInformation(MetadataReader reader, EntityHandle parent, EntityHandle mergedParent)
    {
        foreach (var handle in reader.GetCustomDebugInformation(parent))
        {
            var info = reader.GetCustomDebugInformation(handle);
            _builder.AddCustomDebugInformation(mergedParent, _builder.GetOrAddGuid(reader.GetGuid(info.Kind)), CopyBlob(reader, info.Value));
        }
    }

    private BlobHandle CopyBlob(MetadataReader reader, BlobHandle handle)
        => handle.IsNil ? default : _builder.GetOrAddBlob(reader.GetBlobContent(handle));
}
