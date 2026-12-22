// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Microsoft.CodeAnalysis.LanguageServer.Conditions;

/// <summary>
/// Splits the condition that is about to run into the parts that decide it.
/// </summary>
internal sealed partial class ConditionFinder
{
    private readonly SemanticModel _model;
    private readonly ExpressionSyntax _condition;
    private readonly CancellationToken _cancellationToken;

    private ConditionFinder(SemanticModel model, ExpressionSyntax condition, CancellationToken cancellationToken)
    {
        _model = model;
        _condition = condition;
        _cancellationToken = cancellationToken;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    public static ConditionNode? Find(SemanticModel model, int position, CancellationToken cancellationToken)
    {
        var root = model.SyntaxTree.GetRoot(cancellationToken);

        return FindCondition(root.FindToken(position), position) is { } condition
            ? new ConditionFinder(model, condition, cancellationToken).Split(condition)
            : null;
    }

    private static ExpressionSyntax? FindCondition(SyntaxToken token, int position)
    {
        foreach (var node in token.Parent?.AncestorsAndSelf() ?? [])
        {
            switch (node)
            {
                case IfStatementSyntax statement when position <= statement.CloseParenToken.SpanStart:
                    return statement.Condition;
                case WhileStatementSyntax statement when position <= statement.CloseParenToken.SpanStart:
                    return statement.Condition;
                case DoStatementSyntax statement when position >= statement.WhileKeyword.SpanStart:
                    return statement.Condition;
                case ForStatementSyntax { Condition: { } condition } when condition.Span.Contains(position):
                    return condition;
                case AnonymousFunctionExpressionSyntax { ExpressionBody: { } body } when body.Span.Contains(position):
                    return FirstCondition(body);
                case ArrowExpressionClauseSyntax arrow:
                    return FirstCondition(arrow.Expression);
                case ExpressionStatementSyntax or LocalDeclarationStatementSyntax or ReturnStatementSyntax or YieldStatementSyntax or ThrowStatementSyntax:
                    return FirstCondition(node);
                case StatementSyntax or MemberDeclarationSyntax:
                    return null;
            }
        }

        return null;
    }

    private static ExpressionSyntax? FirstCondition(SyntaxNode node)
    {
        foreach (var child in node.DescendantNodesAndSelf(child => child is not AnonymousFunctionExpressionSyntax))
        {
            if (child is ConditionalExpressionSyntax conditional)
                return conditional.Condition;

            var inner = child is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression } not ? Unwrap(not.Operand) : child;

            if (inner.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression)
                return (ExpressionSyntax)child;
        }

        return null;
    }

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized.Expression;

        return expression;
    }

    private ConditionNode Split(ExpressionSyntax expression)
    {
        expression = Unwrap(expression);

        switch (expression.Kind())
        {
            case SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression when IsBoolean(((BinaryExpressionSyntax)expression).Left):
                var parts = new List<ConditionNode>();
                Flatten(expression, expression.Kind(), parts);
                return new() { Kind = expression.IsKind(SyntaxKind.LogicalAndExpression) ? "and" : "or", Parts = [.. parts] };

            case SyntaxKind.LogicalNotExpression when Unwrap(((PrefixUnaryExpressionSyntax)expression).Operand) is var operand &&
                                                      operand.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression && IsBoolean(operand):
                return new() { Kind = "not", Parts = [Split(operand)] };

            default:
                return Leaf(expression);
        }
    }

    private void Flatten(ExpressionSyntax expression, SyntaxKind kind, List<ConditionNode> parts)
    {
        expression = Unwrap(expression);

        if (expression.IsKind(kind))
        {
            Flatten(((BinaryExpressionSyntax)expression).Left, kind, parts);
            Flatten(((BinaryExpressionSyntax)expression).Right, kind, parts);
        }
        else
        {
            parts.Add(Split(expression));
        }
    }

    private bool IsBoolean(ExpressionSyntax expression)
        => _model.GetTypeInfo(expression, _cancellationToken).Type?.SpecialType == SpecialType.System_Boolean;

    private bool IsConstant(ExpressionSyntax expression)
        => _model.GetConstantValue(expression, _cancellationToken).HasValue;

    private ConditionNode Leaf(ExpressionSyntax expression)
    {
        var pure = IsPure(expression);
        var (expected, negated) = pure ? Comparison(expression) : default;
        var span = expression.SyntaxTree.GetLineSpan(expression.Span, _cancellationToken).Span;

        return new()
        {
            Kind = "leaf",
            Text = Whitespace().Replace(expression.ToString(), " "),
            Line = span.End.Line,
            Start = span.Start.Line == span.End.Line ? span.Start.Character : 0,
            End = span.Start.Line == span.End.Line ? span.End.Character : 0,
            Evaluate = _model.GetConstantValue(expression, _cancellationToken) is { HasValue: true, Value: bool constant } ? constant ? "true" : "false" : pure ? Translate(expression) : null,
            Values = pure ? [.. Operands(expression).Where(operand => !IsConstant(operand)).Select(operand => operand.ToString()).Distinct()] : null,
            Expected = expected,
            Negated = negated,
        };
    }

    private (string? Expected, bool Negated) Comparison(ExpressionSyntax expression)
    {
        switch (expression)
        {
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression } binary:
                if (_model.GetSymbolInfo(binary, _cancellationToken).Symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator, ContainingType.SpecialType: not SpecialType.System_String })
                    return default;

                return ((IsConstant(binary.Right), IsConstant(binary.Left)) switch
                {
                    (true, false) => Displayed(binary.Right, binary.Left),
                    (false, true) => Displayed(binary.Left, binary.Right),
                    _ => null,
                }, binary.IsKind(SyntaxKind.NotEqualsExpression));

            case IsPatternExpressionSyntax { Pattern: ConstantPatternSyntax constant } pattern:
                return (Displayed(constant.Expression, pattern.Expression), false);

            case IsPatternExpressionSyntax { Pattern: UnaryPatternSyntax { Pattern: ConstantPatternSyntax constant } } pattern:
                return (Displayed(constant.Expression, pattern.Expression), true);

            default:
                return default;
        }
    }

    private string? Displayed(ExpressionSyntax constant, ExpressionSyntax value)
    {
        if (_model.GetConstantValue(constant, _cancellationToken) is not { HasValue: true, Value: var expected })
            return null;

        if (expected is null)
            return "null";

        if (_model.GetTypeInfo(value, _cancellationToken).Type is not INamedTypeSymbol { TypeKind: TypeKind.Enum } type)
            return null;

        return type.GetMembers().OfType<IFieldSymbol>().Where(field => field.HasConstantValue && field.ConstantValue.Equals(expected)).ToArray() is [var member] ? member.Name : null;
    }

    private static IEnumerable<ExpressionSyntax> Operands(ExpressionSyntax expression)
    {
        switch (expression)
        {
            case IsPatternExpressionSyntax pattern:
                return [Unwrap(pattern.Expression)];
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.IsExpression } type:
                return [Unwrap(type.Left)];
            case BinaryExpressionSyntax binary:
                return [Unwrap(binary.Left), Unwrap(binary.Right)];
            case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression } not:
                return Operands(Unwrap(not.Operand));
            case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call:
                return [.. access.Expression is PredefinedTypeSyntax ? [] : (IEnumerable<ExpressionSyntax>)[access.Expression], .. call.ArgumentList.Arguments.Select(argument => argument.Expression)];
            default:
                return [];
        }
    }

    /// <summary>
    /// The debugger does not know patterns, but most of them are comparisons.
    /// </summary>
    private static string? Translate(ExpressionSyntax expression)
    {
        if (expression is IsPatternExpressionSyntax { Expression: var value, Pattern: var pattern })
            return Translate(value is IdentifierNameSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax ? value.ToString() : $"({value})", pattern);

        if (expression is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression } not && Unwrap(not.Operand) is IsPatternExpressionSyntax inner)
            return Translate(inner) is { } positive ? $"!({positive})" : null;

        return expression.ToString();
    }

    private static string? Translate(string value, PatternSyntax pattern)
    {
        switch (pattern)
        {
            case ParenthesizedPatternSyntax parenthesized:
                return Translate(value, parenthesized.Pattern);
            case ConstantPatternSyntax constant:
                return $"{value} == {constant.Expression}";
            case RelationalPatternSyntax relational:
                return $"{value} {relational.OperatorToken.Text} {relational.Expression}";
            case UnaryPatternSyntax { Pattern: ConstantPatternSyntax constant }:
                return $"{value} != {constant.Expression}";
            case UnaryPatternSyntax unary:
                return Translate(value, unary.Pattern) is { } negated ? $"!({negated})" : null;
            case RecursivePatternSyntax { Type: null, PositionalPatternClause: null, PropertyPatternClause.Subpatterns.Count: 0, Designation: null }:
                return $"{value} != null";
            case BinaryPatternSyntax binary:
                return Translate(value, binary.Left) is { } left && Translate(value, binary.Right) is { } right
                    ? binary.IsKind(SyntaxKind.OrPattern) ? $"{left} || {right}" : $"{Group(left)} && {Group(right)}"
                    : null;
            default:
                return null;
        }
    }

    private static string Group(string condition) => condition.Contains(" || ") ? $"({condition})" : condition;

    /// <summary>
    /// Whether the debugger can evaluate this now without changing the program or reading something that isn't assigned yet.
    /// </summary>
    private bool IsPure(ExpressionSyntax expression)
    {
        foreach (var node in expression.DescendantNodesAndSelf())
        {
            switch (node)
            {
                case InvocationExpressionSyntax call when !IsConstant(call) &&
                    _model.GetSymbolInfo(call, _cancellationToken).Symbol is not IMethodSymbol { ContainingType.SpecialType: SpecialType.System_String }:
                case AssignmentExpressionSyntax or BaseObjectCreationExpressionSyntax or AwaitExpressionSyntax or AnonymousFunctionExpressionSyntax or QueryExpressionSyntax:
                case SwitchExpressionSyntax or WithExpressionSyntax or VariableDesignationSyntax or CollectionExpressionSyntax:
                case PostfixUnaryExpressionSyntax { RawKind: not (int)SyntaxKind.SuppressNullableWarningExpression }:
                case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PreIncrementExpression or (int)SyntaxKind.PreDecrementExpression }:
                    return false;

                case IdentifierNameSyntax name when _model.GetSymbolInfo(name, _cancellationToken).Symbol is ILocalSymbol local &&
                    local.DeclaringSyntaxReferences.Any(reference => _condition.Span.Contains(reference.Span)):
                    return false;
            }
        }

        return true;
    }
}
