// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.LanguageServer.Conditions;

namespace Microsoft.CodeAnalysis.LanguageServer.UnitTests;

public sealed class ConditionTests
{
    private static string? Explain(string code)
    {
        var position = code.IndexOf("$$", StringComparison.Ordinal);
        var tree = CSharpSyntaxTree.ParseText("using System; class C { bool alive; int hp; string name; object target; int[] all; bool Call() => true;\n" + code.Replace("$$", "") + "\n}");
        var compilation = CSharpCompilation.Create("Test", [tree], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        var offset = tree.ToString().IndexOf('\n') + 1;
        return ConditionFinder.Find(compilation.GetSemanticModel(tree), offset + position, CancellationToken.None) is { } node ? Describe(node) : null;
    }

    private static string Describe(ConditionNode node)
        => node.Kind == "leaf" ? $"[{node.Evaluate ?? "?"}{(node.Values is { Length: > 0 } values ? " | " + string.Join(", ", values) : "")}{(node.Expected is { } expected ? $" {(node.Negated ? "!=" : "==")} {expected}" : "")}]" : $"{node.Kind}({string.Join(" ", node.Parts!.Select(Describe))})";

    [Theory]
    [InlineData("void M() { $$if (alive && hp > 0) { } }", "and([alive] [hp > 0 | hp])")]
    [InlineData("void M() { $$while (alive || (hp > 0 && name != null)) { } }", "or([alive] and([hp > 0 | hp] [name != null | name != null]))")]
    [InlineData("void M() { for (int i = 0; $$i < all.Length; i++) { } }", "[i < all.Length | i, all.Length]")]
    [InlineData("void M() { do { } $$while (hp > 1); }", "[hp > 1 | hp]")]
    [InlineData("bool M() { $$return !(alive || hp == 2); }", "not(or([alive] [hp == 2 | hp]))")]
    [InlineData("int M() { $$return hp > 3 ? 1 : 2; }", "[hp > 3 | hp]")]
    [InlineData("bool M() => $$alive && hp > 0;", "and([alive] [hp > 0 | hp])")]
    [InlineData("void M() { $$if (Call() && hp > 0) { } }", "and([?] [hp > 0 | hp])")]
    [InlineData("void M() { $$if (hp++ > 0) { } }", "[?]")]
    [InlineData("void M() { $$if (target is string s && s.Length > 0) { } }", "and([?] [?])")]
    [InlineData("void M() { $$if (target is not null) { } }", "[target != null | target != null]")]
    [InlineData("void M() { $$if (hp is > 1 and < 5) { } }", "[hp > 1 && hp < 5 | hp]")]
    [InlineData("void M() { $$if (hp is 1 or > 3 and < 5) { } }", "[hp == 1 || hp > 3 && hp < 5 | hp]")]
    [InlineData("void M(DayOfWeek day) { $$if (day == DayOfWeek.Monday) { } }", "[day == DayOfWeek.Monday | day == Monday]")]
    [InlineData("void M(DayOfWeek day) { $$if (day is not DayOfWeek.Monday) { } }", "[day != DayOfWeek.Monday | day != Monday]")]
    [InlineData("void M() { $$if (name.StartsWith(\"a\")) { } }", "[name.StartsWith(\"a\") | name]")]
    [InlineData("void M() { if (alive) { $$hp = 2; } }", null)]
    [InlineData("void M() { if (alive) $${ hp = 2; } }", null)]
    public void SplitsWhatCanBeEvaluated(string code, string? expected)
        => Assert.Equal(expected, Explain(code));
}
