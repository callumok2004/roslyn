// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Classification;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Options;

namespace Microsoft.CodeAnalysis.FindUsages;

/// <summary>
/// Passed to find usages by callers that only consume locations, so that no result text gets classified.
/// </summary>
internal sealed class UnclassifiedOptionsProvider : OptionsProvider<ClassificationOptions>
{
    public static readonly UnclassifiedOptionsProvider Instance = new();

    public ValueTask<ClassificationOptions> GetOptionsAsync(LanguageServices languageServices, CancellationToken cancellationToken)
        => new(ClassificationOptions.Default);
}
