// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;
using Microsoft.CodeAnalysis.Text;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Microsoft.CodeAnalysis.LanguageServer.Allocations;

/// <param name="Span">Where the allocation is.</param>
/// <param name="Apply">Edits the document through an editor for its root.</param>
internal sealed record AllocationFix(TextSpan Span, string Title, Action<DocumentEditor> Apply);

/// <summary>
/// Rewrites that remove an allocation without changing what the code does.
/// </summary>
internal static class AllocationFixes
{
    public static IEnumerable<AllocationFix> Find(SyntaxNode root, TextSpan span, SemanticModel model, CancellationToken cancellationToken)
    {
        foreach (var node in root.DescendantNodes(node => node.FullSpan.IntersectsWith(span)))
        {
            if (!node.Span.IntersectsWith(span))
                continue;

            cancellationToken.ThrowIfCancellationRequested();

            var fix = node switch
            {
                InvocationExpressionSyntax invocation => AppendInParts(invocation, model, cancellationToken) ??
                                                         EnumName(invocation, model, cancellationToken) ??
                                                         PassFactoryArgument(invocation, model, cancellationToken),
                ForEachStatementSyntax loop => CheckInsideLoop(loop, model, cancellationToken),
                AssignmentExpressionSyntax assignment => UseStringBuilder(assignment, model, cancellationToken),
                _ => null,
            };

            if (fix is not null && fix.Span.IntersectsWith(span))
                yield return fix;
        }
    }

    private static bool IsNamed(ISymbol? symbol, string name, params ReadOnlySpan<string> namespaces)
    {
        if (symbol?.Name != name)
            return false;

        var container = symbol.ContainingNamespace;

        for (var i = namespaces.Length - 1; i >= 0; i--)
        {
            if (container?.Name != namespaces[i])
                return false;

            container = container.ContainingNamespace;
        }

        return container is { IsGlobalNamespace: true };
    }

    #region Append(a + b)

    private static AllocationFix? AppendInParts(InvocationExpressionSyntax invocation, SemanticModel model, CancellationToken cancellationToken)
    {
        if (invocation is not { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Append" or "AppendLine" } access, ArgumentList.Arguments: [{ Expression: var argument, NameColon: null }] })
            return null;

        if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol { Parameters: [{ Type.SpecialType: SpecialType.System_String }] } method ||
            !IsNamed(method.ContainingType, "StringBuilder", "System", "Text"))
        {
            return null;
        }

        if (!TryGetParts(argument, model, cancellationToken, out var parts) || parts.Count < 2)
            return null;

        // The parts used to be evaluated before the builder changed.
        var builder = access.Expression;

        while (builder is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax inner })
            builder = inner.Expression;

        if (model.GetSymbolInfo(builder, cancellationToken).Symbol is not { Kind: SymbolKind.Local or SymbolKind.Parameter } target)
            return null;

        // Only the first part still runs before anything is appended.
        if (parts.Skip(1).Any(part => part.DescendantNodesAndSelf().Any(node => node is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax or AwaitExpressionSyntax or AssignmentExpressionSyntax ||
                                                                               node is IdentifierNameSyntax name && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(name, cancellationToken).Symbol, target))))
        {
            return null;
        }

        return new AllocationFix(argument.Span, "Remove allocation: append each part", editor =>
        {
            var line = access.Name.Identifier.ValueText == "AppendLine";
            var lastIsString = model.GetTypeInfo(parts[^1]).Type?.SpecialType == SpecialType.System_String;
            var result = access.Expression;

            for (var i = 0; i < parts.Count; i++)
                result = Call(result, line && lastIsString && i == parts.Count - 1 ? "AppendLine" : "Append", parts[i]);

            if (line && !lastIsString)
                result = InvocationExpression(MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, result, IdentifierName("AppendLine")));

            editor.ReplaceNode(invocation, result.WithTriviaFrom(invocation).WithAdditionalAnnotations(Formatter.Annotation));
        });
    }

    private static InvocationExpressionSyntax Call(ExpressionSyntax target, string method, ExpressionSyntax argument)
        => InvocationExpression(
            MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, target, IdentifierName(method)),
            ArgumentList([Argument(argument.WithoutTrivia())]));

    /// <summary>
    /// Splits a concatenation into parts that StringBuilder.Append writes the same way.
    /// </summary>
    private static bool TryGetParts(ExpressionSyntax expression, SemanticModel model, CancellationToken cancellationToken, out List<ExpressionSyntax> parts)
    {
        var found = parts = [];
        return Add(expression);

        bool Add(ExpressionSyntax part)
        {
            while (part is ParenthesizedExpressionSyntax parenthesized)
                part = parenthesized.Expression;

            var type = model.GetTypeInfo(part, cancellationToken).Type;

            if (part is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } sum && type?.SpecialType == SpecialType.System_String && !model.GetConstantValue(part, cancellationToken).HasValue &&
                model.GetSymbolInfo(part, cancellationToken).Symbol is null or IMethodSymbol { ContainingType.SpecialType: SpecialType.System_String })
                return Add(sum.Left) && Add(sum.Right);

            found.Add(part);
            return type?.SpecialType is SpecialType.System_String or SpecialType.System_Char or SpecialType.System_Boolean or (>= SpecialType.System_SByte and <= SpecialType.System_Double);
        }
    }

    #endregion

    #region DayOfWeek.Monday.ToString()

    private static AllocationFix? EnumName(InvocationExpressionSyntax invocation, SemanticModel model, CancellationToken cancellationToken)
    {
        if (invocation is not { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ToString", Expression: var member }, ArgumentList.Arguments.Count: 0 })
            return null;

        if (member is not (MemberAccessExpressionSyntax or IdentifierNameSyntax) ||
            model.GetSymbolInfo(member, cancellationToken).Symbol is not IFieldSymbol { HasConstantValue: true, ContainingType: { TypeKind: TypeKind.Enum } type } field ||
            type.GetMembers().OfType<IFieldSymbol>().Count(other => Equals(other.ConstantValue, field.ConstantValue)) != 1)
        {
            return null;
        }

        return new AllocationFix(invocation.Span, "Remove allocation: use nameof", editor => editor.ReplaceNode(
            invocation,
            InvocationExpression(IdentifierName(Identifier(default, SyntaxKind.NameOfKeyword, "nameof", "nameof", default)), ArgumentList([Argument(member.WithoutTrivia())])).WithTriviaFrom(invocation)));
    }

    #endregion

    #region GetOrAdd(key, k => Make(k, value))

    private static AllocationFix? PassFactoryArgument(InvocationExpressionSyntax invocation, SemanticModel model, CancellationToken cancellationToken)
    {
        if (invocation is not { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "GetOrAdd" }, ArgumentList.Arguments: [_, { Expression: LambdaExpressionSyntax lambda, NameColon: null }] arguments } ||
            lambda.AsyncKeyword != default || lambda.Modifiers.Count > 0)
        {
            return null;
        }

        if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol method || !IsNamed(method.ContainingType, "ConcurrentDictionary", "System", "Collections", "Concurrent") ||
            !method.ContainingType.GetMembers("GetOrAdd").OfType<IMethodSymbol>().Any(other => other.Parameters.Length == 3) ||
            ((CSharpParseOptions)lambda.SyntaxTree.Options).LanguageVersion < LanguageVersion.CSharp9)
        {
            return null;
        }

        var parameter = lambda switch
        {
            SimpleLambdaExpressionSyntax simple => simple.Parameter.Identifier,
            ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters: [{ Type: null } only] } => only.Identifier,
            _ => default,
        };

        if (parameter == default || model.AnalyzeDataFlow(lambda) is not { Succeeded: true } flow)
            return null;

        // One captured value keeps its name, so the body stays as it is.
        var captured = flow.DataFlowsIn.Concat(flow.ReadInside.Where(symbol => flow.CapturedInside.Contains(symbol))).Where(symbol => !flow.VariablesDeclared.Contains(symbol)).Distinct<ISymbol>(SymbolEqualityComparer.Default).ToArray();

        if (captured is not [(ILocalSymbol { IsRef: false } or IParameterSymbol { RefKind: RefKind.None, IsThis: false }) and var value] || value.Name == parameter.ValueText || flow.WrittenInside.Contains(value))
            return null;

        if (lambda.Body.DescendantNodesAndSelf().Any(node => node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or ThisExpressionSyntax or BaseExpressionSyntax ||
                                                             node is SimpleNameSyntax name && UsesThis(name, model, cancellationToken)))
        {
            return null;
        }

        return new AllocationFix(lambda.Span, $"Remove allocation: pass '{value.Name}' to the factory", editor =>
        {
            var changed = ParenthesizedLambdaExpression(
                [Token(SyntaxKind.StaticKeyword)],
                ParameterList([Parameter(parameter.WithoutTrivia()), Parameter(Identifier(value.Name))]),
                lambda.Block,
                lambda.ExpressionBody).WithAdditionalAnnotations(Formatter.Annotation);

            editor.ReplaceNode(invocation.ArgumentList, invocation.ArgumentList.WithArguments([arguments[0], Argument(changed), Argument(IdentifierName(value.Name))]).WithAdditionalAnnotations(Formatter.Annotation));
        });
    }

    private static bool UsesThis(SimpleNameSyntax name, SemanticModel model, CancellationToken cancellationToken)
        => name.Parent is not MemberAccessExpressionSyntax { Name: var member } || member != name
            ? name.Parent is not (MemberBindingExpressionSyntax or AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax }) &&
              model.GetSymbolInfo(name, cancellationToken).Symbol is { IsStatic: false, Kind: SymbolKind.Field or SymbolKind.Property or SymbolKind.Method or SymbolKind.Event }
            : false;

    #endregion

    #region foreach (x in list.Where(...))

    private static AllocationFix? CheckInsideLoop(ForEachStatementSyntax loop, SemanticModel model, CancellationToken cancellationToken)
    {
        if (loop.AwaitKeyword != default || loop.Type is RefTypeSyntax ||
            loop.Expression is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Where", Expression: var source }, ArgumentList.Arguments: [{ Expression: LambdaExpressionSyntax { ExpressionBody: { } condition } lambda }] } call)
        {
            return null;
        }

        if (model.GetSymbolInfo(call, cancellationToken).Symbol is not IMethodSymbol { TypeArguments: [var element] } method || !IsNamed(method.ContainingType, "Enumerable", "System", "Linq") ||
            model.GetSymbolInfo(lambda, cancellationToken).Symbol is not IMethodSymbol { Parameters: [var parameter] } ||
            model.GetDeclaredSymbol(loop, cancellationToken) is not ILocalSymbol variable || !SymbolEqualityComparer.Default.Equals(variable.Type, element))
        {
            return null;
        }

        if (model.GetTypeInfo(source, cancellationToken).Type is not { } type ||
            !(type is IArrayTypeSymbol { Rank: 1 } || type.OriginalDefinition is { ContainingNamespace: { Name: "Generic", ContainingNamespace.Name: "Collections" } }))
        {
            return null;
        }

        // Variables declared in the condition could clash with names in the loop.
        if (condition.DescendantNodesAndSelf().Any(node => node is VariableDesignationSyntax or AnonymousFunctionExpressionSyntax or QueryExpressionSyntax))
            return null;

        var declared = loop.Statement.DescendantNodesAndSelf().Select(node => node switch
        {
            VariableDeclaratorSyntax declarator => declarator.Identifier.ValueText,
            SingleVariableDesignationSyntax designation => designation.Identifier.ValueText,
            ForEachStatementSyntax inner => inner.Identifier.ValueText,
            LocalFunctionStatementSyntax function => function.Identifier.ValueText,
            _ => null,
        }).Append(variable.Name).ToHashSet();

        if (condition.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(name => declared.Contains(name.Identifier.ValueText) &&
            !(name.Parent is MemberAccessExpressionSyntax access && access.Name == name) && !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(name, cancellationToken).Symbol, parameter)))
        {
            return null;
        }

        return new AllocationFix(call.Span, "Remove allocation: check inside the loop", editor =>
        {
            var renamed = condition.ReplaceNodes(
                condition.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Where(name => SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(name).Symbol, parameter)),
                (name, _) => name.WithIdentifier(loop.Identifier.WithTriviaFrom(name.Identifier)));

            var newLine = loop.SyntaxTree.GetText().ToString().Contains("\r\n") ? CarriageReturnLineFeed : LineFeed;
            var skip = IfStatement(Negate(condition, renamed.WithoutTrivia(), model), ContinueStatement())
                .WithTrailingTrivia(newLine, newLine).WithAdditionalAnnotations(Formatter.Annotation);

            var body = loop.Statement is BlockSyntax block ? block.WithStatements(block.Statements.Insert(0, skip)) : Block(skip, loop.Statement).WithAdditionalAnnotations(Formatter.Annotation);

            editor.ReplaceNode(loop, loop.WithExpression(source.WithTriviaFrom(call)).WithStatement(body));
        });
    }

    private static ExpressionSyntax Negate(ExpressionSyntax original, ExpressionSyntax renamed, SemanticModel model)
    {
        if (original is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression } && renamed is PrefixUnaryExpressionSyntax not && model.GetTypeInfo(((PrefixUnaryExpressionSyntax)original).Operand).Type?.SpecialType == SpecialType.System_Boolean)
            return not.Operand is ParenthesizedExpressionSyntax inner ? inner.Expression : not.Operand;

        // Flipping a comparison is only the same thing when there is no NaN or null involved.
        if (original is BinaryExpressionSyntax comparison && renamed is BinaryExpressionSyntax binary && IsPlain(comparison.Left) && IsPlain(comparison.Right))
        {
            (SyntaxKind Kind, SyntaxKind Token)? flipped = binary.Kind() switch
            {
                SyntaxKind.EqualsExpression => (SyntaxKind.NotEqualsExpression, SyntaxKind.ExclamationEqualsToken),
                SyntaxKind.NotEqualsExpression => (SyntaxKind.EqualsExpression, SyntaxKind.EqualsEqualsToken),
                SyntaxKind.LessThanExpression => (SyntaxKind.GreaterThanOrEqualExpression, SyntaxKind.GreaterThanEqualsToken),
                SyntaxKind.LessThanOrEqualExpression => (SyntaxKind.GreaterThanExpression, SyntaxKind.GreaterThanToken),
                SyntaxKind.GreaterThanExpression => (SyntaxKind.LessThanOrEqualExpression, SyntaxKind.LessThanEqualsToken),
                SyntaxKind.GreaterThanOrEqualExpression => (SyntaxKind.LessThanExpression, SyntaxKind.LessThanToken),
                _ => null,
            };

            if (flipped is var (kind, token))
                return BinaryExpression(kind, binary.Left, Token(token).WithTriviaFrom(binary.OperatorToken), binary.Right);
        }

        return PrefixUnaryExpression(
            SyntaxKind.LogicalNotExpression,
            renamed is IdentifierNameSyntax or MemberAccessExpressionSyntax or InvocationExpressionSyntax or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax ? renamed : ParenthesizedExpression(renamed));

        bool IsPlain(ExpressionSyntax side)
            => model.GetTypeInfo(side).Type is { } type && (type.TypeKind == TypeKind.Enum || type.SpecialType is SpecialType.System_Char or SpecialType.System_Decimal or (>= SpecialType.System_SByte and <= SpecialType.System_UInt64));
    }

    #endregion

    #region text += part, in a loop

    private static AllocationFix? UseStringBuilder(AssignmentExpressionSyntax assignment, SemanticModel model, CancellationToken cancellationToken)
    {
        if (assignment is not { RawKind: (int)SyntaxKind.AddAssignmentExpression, Left: IdentifierNameSyntax name, Parent: ExpressionStatementSyntax } ||
            model.GetSymbolInfo(name, cancellationToken).Symbol is not ILocalSymbol { Type.SpecialType: SpecialType.System_String, DeclaringSyntaxReferences: [var reference] } local ||
            reference.GetSyntax(cancellationToken) is not VariableDeclaratorSyntax { Initializer.Value: var initial, Parent: VariableDeclarationSyntax { Variables.Count: 1, Parent: LocalDeclarationStatementSyntax { Parent: BlockSyntax block } declaration } declared })
        {
            return null;
        }

        if (assignment.Ancestors().OfType<StatementSyntax>().FirstOrDefault(statement => statement.Parent == block) is not { } loop || loop is not (ForStatementSyntax or ForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax))
            return null;

        var isEmpty = model.GetConstantValue(initial, cancellationToken) is { HasValue: true, Value: "" } || model.GetSymbolInfo(initial, cancellationToken).Symbol is IFieldSymbol { Name: "Empty", ContainingType.SpecialType: SpecialType.System_String };

        if (!isEmpty && model.GetConstantValue(initial, cancellationToken) is not { HasValue: true, Value: string })
            return null;

        var appends = new List<(AssignmentExpressionSyntax Assignment, List<ExpressionSyntax> Parts)>();

        foreach (var use in block.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (use.Identifier.ValueText != local.Name || !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(use, cancellationToken).Symbol, local) || use.SpanStart > loop.Span.End)
                continue;

            if (!loop.Span.Contains(use.Span) || use.Parent is not AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.AddAssignmentExpression, Parent: ExpressionStatementSyntax } append || append.Left != use ||
                append.Ancestors().TakeWhile(node => node != loop).Any(node => node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or TryStatementSyntax) ||
                !TryGetParts(append.Right, model, cancellationToken, out var parts))
            {
                return null;
            }

            appends.Add((append, parts));
        }

        if (model.Compilation.GetTypeByMetadataName("System.Text.StringBuilder") is not { } builderType)
            return null;

        return new AllocationFix(assignment.Span, "Remove allocations: build the string with StringBuilder", editor =>
        {
            var taken = editor.OriginalRoot.DescendantTokens().Where(token => token.IsKind(SyntaxKind.IdentifierToken)).Select(token => token.ValueText).ToHashSet();
            var builder = "builder";

            for (var i = 2; taken.Contains(builder); i++)
                builder = "builder" + i;

            var type = (TypeSyntax)editor.Generator.TypeExpression(builderType, addImport: true).WithAdditionalAnnotations(Simplifier.AddImportsAnnotation, Simplifier.Annotation);
            var creation = ObjectCreationExpression(type, isEmpty ? ArgumentList() : ArgumentList([Argument(initial.WithoutTrivia())]), null);

            editor.ReplaceNode(declaration, LocalDeclarationStatement(VariableDeclaration(declared.Type.IsVar ? declared.Type : type.WithTriviaFrom(declared.Type), [VariableDeclarator(Identifier(builder), null, EqualsValueClause(creation))]))
                .WithTriviaFrom(declaration).WithAdditionalAnnotations(Formatter.Annotation));

            foreach (var (append, parts) in appends)
            {
                ExpressionSyntax result = IdentifierName(builder);

                foreach (var part in parts)
                    result = Call(result, "Append", part);

                editor.ReplaceNode(append, result.WithTriviaFrom(append).WithAdditionalAnnotations(Formatter.Annotation));
            }

            var text = InvocationExpression(MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, IdentifierName(builder), IdentifierName("ToString")));
            editor.InsertAfter(loop, LocalDeclarationStatement(VariableDeclaration(declared.Type.WithoutTrivia(), [VariableDeclarator(Identifier(local.Name), null, EqualsValueClause(text))]))
                .WithAdditionalAnnotations(Formatter.Annotation));
        });
    }

    #endregion
}
