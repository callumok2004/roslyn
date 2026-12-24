// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.PooledObjects;

namespace Microsoft.CodeAnalysis.CSharp
{
    public partial class CSharpCompilation
    {
        /// <summary>
        /// Sorted hash codes of every identifier in a tree. Trees survive edits to other trees, so an edit only has to
        /// index the tree that changed.
        /// </summary>
        private static readonly ConditionalWeakTable<SyntaxTree, int[]> s_identifiersInTrees = new();

        /// <summary>
        /// Finds the global using directives in <paramref name="tree"/> that other trees might use, by looking for the names
        /// each directive brings into scope. Binding every other tree would be exact but costs as much as compiling the whole
        /// project, on every edit. A directive missing from the result is not used by any other tree.
        /// </summary>
        private HashSet<int> GetGlobalUsingsPossiblyUsedInOtherTrees(SyntaxTree tree, CancellationToken cancellationToken)
        {
            var result = new HashSet<int>();
            var globalNamespace = (SourceNamespaceSymbol)SourceModule.GlobalNamespace;
            var names = PooledHashSet<int>.GetInstance();

            foreach (var alias in globalNamespace.GetGlobalUsingAliasesMap(basesBeingResolved: null).Values)
            {
                if (isCandidate(alias.UsingDirectiveReference, out var position))
                {
                    names.Clear();
                    names.Add(alias.Alias.Name.GetHashCode());
                    addIfUsed(position, alwaysUsed: false);
                }
            }

            foreach (var import in globalNamespace.GetGlobalUsingNamespacesOrTypes(basesBeingResolved: null))
            {
                if (isCandidate(import.UsingDirectiveReference, out var position))
                {
                    names.Clear();
                    addIfUsed(position, alwaysUsed: !tryAddImportedNames(import.NamespaceOrType));
                }
            }

            names.Free();
            return result;

            bool isCandidate(SyntaxReference? directive, out int position)
            {
                cancellationToken.ThrowIfCancellationRequested();
                position = directive?.Span.Start ?? 0;
                return directive is not null && directive.SyntaxTree == tree && !IsImportDirectiveUsed(tree, position);
            }

            void addIfUsed(int position, bool alwaysUsed)
            {
                if (alwaysUsed || isAnyNameInOtherTrees())
                    result.Add(position);
            }

            bool isAnyNameInOtherTrees()
            {
                foreach (var otherTree in SyntaxTrees)
                {
                    if (otherTree == tree)
                        continue;

                    cancellationToken.ThrowIfCancellationRequested();
                    var identifiers = s_identifiersInTrees.GetValue(otherTree, static t => GetIdentifierHashes(t));

                    foreach (var name in names)
                    {
                        if (Array.BinarySearch(identifiers, name) >= 0)
                            return true;
                    }
                }

                return false;
            }

            // Returns false when a member can be used without its name being written, e.g. an extension 'Deconstruct'.
            bool tryAddImportedNames(NamespaceOrTypeSymbol container)
            {
                foreach (var member in container.GetMembersUnordered())
                {
                    if (member is NamedTypeSymbol type)
                    {
                        if (type.IsExtension)
                            continue;

                        addName(type.Name);

                        if (container is NamespaceSymbol && type.MightContainExtensions && !tryAddExtensionNames(type))
                            return false;
                    }
                    else if (container is NamedTypeSymbol)
                    {
                        addName(member.Name);
                    }
                }

                return container is not NamedTypeSymbol { MightContainExtensions: true } containingType || tryAddExtensionNames(containingType);
            }

            bool tryAddExtensionNames(NamedTypeSymbol type)
            {
                foreach (var member in type.GetMembersUnordered())
                {
                    if (member is MethodSymbol { IsExtensionMethod: true })
                    {
                        if (IsUsableWithoutName(member))
                            return false;

                        addName(member.Name);
                    }
                    else if (member is NamedTypeSymbol { IsExtension: true } extension)
                    {
                        foreach (var extensionMember in extension.GetMembersUnordered())
                        {
                            if (IsUsableWithoutName(extensionMember))
                                return false;

                            addName(extensionMember.Name);
                        }
                    }
                }

                return true;
            }

            void addName(string name)
            {
                const string AttributeSuffix = "Attribute";

                names.Add(name.GetHashCode());

                if (name.Length > AttributeSuffix.Length && name.EndsWith(AttributeSuffix, StringComparison.Ordinal))
                    names.Add(name.Substring(0, name.Length - AttributeSuffix.Length).GetHashCode());
            }
        }

        private static bool IsUsableWithoutName(Symbol member)
        {
            if (member is MethodSymbol { MethodKind: MethodKind.UserDefinedOperator or MethodKind.Conversion } or PropertySymbol { IsIndexer: true })
                return true;

            return member.Name is
                WellKnownMemberNames.CollectionInitializerAddMethodName or
                WellKnownMemberNames.DeconstructMethodName or
                WellKnownMemberNames.GetAwaiter or
                WellKnownMemberNames.GetEnumeratorMethodName or
                WellKnownMemberNames.GetAsyncEnumeratorMethodName or
                "GetPinnableReference" or "Dispose" or "DisposeAsync" or "Slice" or "Length" or "Count" or
                // Query expressions
                "Select" or "SelectMany" or "Where" or "Join" or "GroupJoin" or "GroupBy" or "Cast" or
                "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending";
        }

        private static int[] GetIdentifierHashes(SyntaxTree tree)
        {
            var hashes = PooledHashSet<int>.GetInstance();
            addIdentifiers(tree.GetRoot().Green, hashes);

            var result = new int[hashes.Count];
            hashes.CopyTo(result);
            hashes.Free();
            Array.Sort(result);
            return result;

            static void addIdentifiers(GreenNode root, HashSet<int> hashes)
            {
                foreach (var node in root.EnumerateNodes())
                {
                    if (!node.IsToken)
                        continue;

                    if (node.RawKind == (int)SyntaxKind.IdentifierToken)
                        hashes.Add(node.GetValueText().GetHashCode());

                    // Doc comments can use names too.
                    if (node.ContainsStructuredTrivia)
                    {
                        if (node.GetLeadingTriviaCore() is { } leading)
                            addIdentifiers(leading, hashes);

                        if (node.GetTrailingTriviaCore() is { } trailing)
                            addIdentifiers(trailing, hashes);
                    }
                }
            }
        }
    }
}
