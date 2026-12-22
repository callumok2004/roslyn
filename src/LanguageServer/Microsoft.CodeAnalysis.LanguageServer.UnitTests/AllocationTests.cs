// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.LanguageServer.Allocations;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.Test.Utilities;

namespace Microsoft.CodeAnalysis.LanguageServer.UnitTests;

[UseExportProvider]
public sealed class AllocationTests
{
    private const string Usings = """
        using System;
        using System.Collections.Concurrent;
        using System.Collections.Generic;
        using System.Linq;

        """;

    private static Document CreateDocument(string body)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path) is var name && (name.StartsWith("System.", StringComparison.Ordinal) || name is "mscorlib.dll" or "netstandard.dll"))
            .Select(path => MetadataReference.CreateFromFile(path));

        return new AdhocWorkspace().CurrentSolution
            .AddProject("Test", "Test", LanguageNames.CSharp)
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .WithParseOptions(new CSharpParseOptions(LanguageVersion.Preview))
            .AddMetadataReferences(references)
            .AddDocument("Test.cs", Usings + "class C\n{\n" + body + "\n}\n");
    }

    private static async Task<(string Before, string? After)> FixAsync(string body, string line)
    {
        var document = CreateDocument(body);
        var text = await document.GetTextAsync();
        var position = text.ToString().IndexOf(line, StringComparison.Ordinal);
        Assert.True(position >= 0);
        await AssertCompilesAsync(document);

        var actions = new List<CodeAction>();
        var provider = (CodeRefactoringProvider)Activator.CreateInstance(typeof(AllocationRefactoringProvider))!;
        await provider.ComputeRefactoringsAsync(new CodeRefactoringContext(document, new TextSpan(position, 0), actions.Add, CancellationToken.None));

        if (actions.Count == 0)
            return (text.ToString(), null);

        Assert.Equal(CodeActionPriority.High, Assert.Single(actions).Priority);
        var operation = Assert.Single((await Assert.Single(actions).GetOperationsAsync(CancellationToken.None)).OfType<ApplyChangesOperation>());
        var changed = operation.ChangedSolution.GetDocument(document.Id)!;
        await AssertCompilesAsync(changed);
        return (text.ToString(), (await changed.GetTextAsync()).ToString().ReplaceLineEndings("\n"));
    }

    private static async Task AssertCompilesAsync(Document document)
        => Assert.Empty((await document.Project.GetCompilationAsync())!.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));

    private static async Task AssertFixAsync(string body, string line, string expected)
        => Assert.Contains(expected.ReplaceLineEndings("\n"), (await FixAsync(body, line)).After);

    private static async Task AssertNoFixAsync(string body, string line)
        => Assert.Null((await FixAsync(body, line)).After);

    [Fact]
    public Task AppendsEachPart()
        => AssertFixAsync("    void M(System.Text.StringBuilder b, string s, int n) { b.Append(s + \", \" + n); }", "b.Append", "b.Append(s).Append(\", \").Append(n);");

    [Fact]
    public Task AppendsEachPartOfALine()
        => AssertFixAsync("    void M(System.Text.StringBuilder b, string s, int n) { b.AppendLine(s + n); }", "b.AppendLine", "b.Append(s).Append(n).AppendLine();");

    [Fact]
    public Task KeepsCallsThatCouldSeeTheBuilder()
        => AssertNoFixAsync("    string F() => \"\"; void M(System.Text.StringBuilder b, string s) { b.Append(s + F()); }", "b.Append");

    [Fact]
    public Task KeepsPartsWithTheirOwnToString()
        => AssertNoFixAsync("    void M(System.Text.StringBuilder b, string s, char[] c) { b.Append(s + c); }", "b.Append");

    [Fact]
    public Task UsesNameof()
        => AssertFixAsync("    string M() => DayOfWeek.Monday.ToString();", "string M", "=> nameof(DayOfWeek.Monday);");

    [Fact]
    public Task KeepsEnumNamesThatShareAValue()
        => AssertNoFixAsync("    enum E { A, B = A } string M() => E.B.ToString();", "string M");

    [Fact]
    public Task PassesTheCapturedValue()
        => AssertFixAsync("    int M(ConcurrentDictionary<int, int> d, int add) => d.GetOrAdd(1, k => k + add);", "int M", "d.GetOrAdd(1, static (k, add) => k + add, add);");

    [Fact]
    public Task KeepsFactoriesThatUseThis()
        => AssertNoFixAsync("    int _f; int M(ConcurrentDictionary<int, int> d, int add) => d.GetOrAdd(1, k => k + add + _f);", "int M");

    [Fact]
    public Task ChecksInsideTheLoop()
        => AssertFixAsync("""
                int M(List<int> list, int limit)
                {
                    int sum = 0;
                    foreach (var item in list.Where(x => x > limit))
                    {
                        sum += item;
                    }
                    return sum;
                }
            """, "foreach", """
                    foreach (var item in list)
                    {
                        if (item <= limit)
                            continue;

                        sum += item;
                    }
            """);

    [Fact]
    public Task KeepsTheBraceWhereItIs()
        => AssertFixAsync("""
                void M(List<int> list) {
                    foreach (var item in list.Where(x => x > 1)) {
                        Console.Write(item);
                    }
                }
            """, "foreach", """
                    foreach (var item in list) {
                        if (item <= 1)
                            continue;

                        Console.Write(item);
                    }
            """);

    [Fact]
    public Task NegatesFloatingPointAsAWhole()
        => AssertFixAsync("    void M(double[] all) { foreach (var item in all.Where(x => x > 1)) Console.Write(item); }", "foreach", "if (!(item > 1))");

    [Fact]
    public Task KeepsLoopsThatHideAFieldTheConditionReads()
        => AssertNoFixAsync("    int limit; void M(List<int> list) { foreach (var item in list.Where(x => x > limit)) { int limit = item; Console.Write(limit); } }", "foreach");

    [Fact]
    public async Task BuildsStringsWithABuilder()
    {
        var (_, after) = await FixAsync("""
                string M(string[] parts)
                {
                    string text = "";
                    foreach (var part in parts)
                    {
                        text += part + ",";
                    }
                    return text;
                }
            """, "text += part");

        Assert.Contains("using System.Text;", after);
        Assert.Contains("StringBuilder builder = new StringBuilder();", after);
        Assert.Contains("builder.Append(part).Append(\",\");", after);
        Assert.Contains("string text = builder.ToString();", after);
    }

    [Fact]
    public Task KeepsStringsReadInsideTheLoop()
        => AssertNoFixAsync("""
                string M(string[] parts)
                {
                    string text = "";
                    foreach (var part in parts)
                    {
                        text += part;
                        Console.Write(text);
                    }
                    return text;
                }
            """, "text += part");

    private const string Big = "public struct Big { public double A, B, C, D, E; public int N; public double Sum() => A + B; public void Move() => A++; public double Twice { get { return A * 2; } set { A = value; } } public double Auto { get; set; } public readonly double Fine() => A; public double Deep() => Sum(); }\n";

    [Theory]
    [InlineData("readonly Big _b; double M() => _b.Sum();", "Sum() isn't readonly", true)]
    [InlineData("readonly Big _b; void M() => _b.Move();", "Move() isn't readonly", false)]
    [InlineData("readonly Big _b; double M() => _b.Twice;", "Twice isn't readonly", true)]
    [InlineData("readonly Big _b; double M() => _b.Deep();", "Deep() isn't readonly", false)]
    [InlineData("double M(in Big b) => b.Sum();", "Sum() isn't readonly", true)]
    [InlineData("static double Take(Big b) => b.A; double M(Big[] all) => Take(all[0]);", "b is passed by value", true)]
    [InlineData("readonly Big _b; double M() => _b.Fine() + _b.A;", null, false)]
    [InlineData("readonly Big _b; double M() => _b.Auto;", null, false)]
    [InlineData("Big _b; double M() => _b.Sum();", null, false)]
    [InlineData("readonly Big _b; C() { _b.Move(); }", null, false)]
    [InlineData("double M(Big[] all) { double s = 0; foreach (var b in all) s += b.Sum(); return s; }", null, false)]
    [InlineData("static double Take(Big b) { b.A = 2; return b.A; } double M(Big b) => Take(b);", null, false)]
    [InlineData("double _s; double Take(Big b) { _s = 1; return b.A; } double M(Big b) => Take(b);", null, false)]
    [InlineData("static async System.Threading.Tasks.Task Take(Big b) { await System.Threading.Tasks.Task.Yield(); } void M(Big b) => Take(b);", null, false)]
    [InlineData("protected virtual double Take(Big b) => b.A; double M(Big b) => Take(b);", null, false)]
    [InlineData("void M(List<Big> all, Big b) => all.Add(b);", null, false)]
    public async Task FindsHiddenCopies(string code, string? detail, bool fixable)
    {
        var document = CreateDocument(Big + code);
        await AssertCompilesAsync(document);
        var copies = CopyFinder.Find((await document.GetSemanticModelAsync())!, CancellationToken.None);

        if (detail is null)
        {
            Assert.Empty(copies);
            return;
        }

        var copy = Assert.Single(copies);
        Assert.Equal((detail, 56, fixable), (copy.Detail, copy.Bytes, copy.Declaration is not null));
    }

    [Fact]
    public Task MakesTheMemberReadOnly()
        => AssertFixAsync(Big + "readonly Big _b; double M() => _b.Sum();", "double M()", "public readonly double Sum() => A + B;");

    [Fact]
    public Task MakesTheGetterReadOnly()
        => AssertFixAsync(Big + "readonly Big _b; double M() => _b.Twice;", "double M()", "{ readonly get { return A * 2; } set");

    [Fact]
    public Task TakesTheParameterByReference()
        => AssertFixAsync(Big + "static double Take(Big b, int n) => b.A;\ndouble M(Big[] all) => Take(all[0], 1);", "double M(", "Take(in Big b, int n)");

    [Fact]
    public Task KeepsParametersOfMethodsUsedAsDelegates()
        => AssertNoFixAsync(Big + "static double Take(Big b) => b.A;\nstatic Func<Big, double> F = Take;\ndouble M(Big[] all) => Take(all[0]);", "double M(");

    [Theory]
    [InlineData("object M(int x) => x;", "boxing", 24)]
    [InlineData("object M(decimal x) => x;", "boxing", 32)]
    [InlineData("object M((byte, string, byte) x) => x;", "boxing", 32)]
    [InlineData("int _f; Func<int> M() => () => _f;", "delegate", 56)]
    [InlineData("Func<int> M(int x) => () => x;", "closure", 80)]
    [InlineData("Func<string> M(int x, string y, long z) => () => x + y + z;", "closure", 96)]
    [InlineData("IEnumerable<int> M(List<int> x) => x.Where(static y => y > 1);", "LINQ", 72)]
    [InlineData("IEnumerable<int> M(int[] x) => x.Where(static y => y > 1);", "LINQ", 48)]
    [InlineData("int M(List<int> x) => x.Sum(static y => y);", "enumerator", 40)]
    public async Task KnowsTheSize(string code, string kind, int bytes)
    {
        var model = await CreateDocument(code).GetSemanticModelAsync();
        Assert.Equal(bytes, Assert.Single(AllocationFinder.Find(model!, CancellationToken.None), allocation => allocation.Kind == kind).Bytes);
    }

    [Theory]
    [InlineData("int M(List<int> x) => x.Count(static y => y > 1);")]
    [InlineData("bool M(int[] x) => x.Any();")]
    [InlineData("int M(List<int> x) => x.First(static y => y > 1);")]
    public async Task KnowsLinqThatAllocatesNothing(string code)
    {
        var model = await CreateDocument(code).GetSemanticModelAsync();
        Assert.Empty(AllocationFinder.Find(model!, CancellationToken.None));
    }

    [Fact]
    public async Task CountsALoopOverLinqOnce()
    {
        var model = await CreateDocument("void M(List<int> x) { foreach (var y in x.Where(static y => y > 1)) { } }").GetSemanticModelAsync();
        Assert.Equal("LINQ", Assert.Single(AllocationFinder.Find(model!, CancellationToken.None)).Kind);
    }
}
