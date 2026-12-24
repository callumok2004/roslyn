// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Microsoft.CodeAnalysis.LanguageServer.Allocations;

/// <param name="Declaration">The member or parameter to change so the copy goes away, or null when that could change what the code does.</param>
internal sealed record HiddenCopy(TextSpan Span, int Bytes, string Detail, bool InLoop, ISymbol? Declaration);

/// <summary>
/// Finds large structs that are copied where the code doesn't say so.
/// </summary>
internal sealed class CopyFinder : OperationWalker
{
    // Up to this size a copy costs about as much as a reference.
    private const int SmallSize = 16;

    // Passing by value is what the code asks for, so only mention the ones that matter.
    private const int LargeArgument = 32;

    private readonly Compilation _compilation;
    private readonly CancellationToken _cancellationToken;
    private readonly List<HiddenCopy> _found = [];
    private readonly Dictionary<ISymbol, bool> _changeable = new(SymbolEqualityComparer.Default);

    private IMethodSymbol? _method;
    private int _loops;

    private CopyFinder(Compilation compilation, CancellationToken cancellationToken)
    {
        _compilation = compilation;
        _cancellationToken = cancellationToken;
    }

    public static IReadOnlyList<HiddenCopy> Find(SemanticModel model, CancellationToken cancellationToken, TextSpan? span = null)
    {
        var finder = new CopyFinder(model.Compilation, cancellationToken);

        foreach (var node in model.SyntaxTree.GetRoot(cancellationToken).DescendantNodes(node => span is not { } within || node.FullSpan.IntersectsWith(within)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (node is not (BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or ArrowExpressionClauseSyntax { Parent: BasePropertyDeclarationSyntax } or CompilationUnitSyntax))
                continue;

            if (span is { } wanted && !node.Span.IntersectsWith(wanted))
                continue;

            if (node is CompilationUnitSyntax unit && !unit.Members.Any(SyntaxKind.GlobalStatement))
                continue;

            finder._method = model.GetDeclaredSymbol(node, cancellationToken) as IMethodSymbol ??
                             (node is ArrowExpressionClauseSyntax ? (model.GetDeclaredSymbol(node.Parent!, cancellationToken) as IPropertySymbol)?.GetMethod : null);
            finder._loops = 0;
            finder.Visit(model.GetOperation(node, cancellationToken));
        }

        return finder._found;
    }

    public override void VisitForEachLoop(IForEachLoopOperation operation)
    {
        Visit(operation.Collection);
        VisitLoopBody(operation.Body);
    }

    public override void VisitForLoop(IForLoopOperation operation)
    {
        foreach (var before in operation.Before)
            Visit(before);

        _loops++;
        Visit(operation.Condition);
        Visit(operation.Body);

        foreach (var bottom in operation.AtLoopBottom)
            Visit(bottom);

        _loops--;
    }

    public override void VisitWhileLoop(IWhileLoopOperation operation)
    {
        _loops++;
        base.VisitWhileLoop(operation);
        _loops--;
    }

    private void VisitLoopBody(IOperation body)
    {
        _loops++;
        Visit(body);
        _loops--;
    }

    public override void VisitInvocation(IInvocationOperation operation)
    {
        CheckReceiver(operation, operation.Instance, operation.TargetMethod);
        base.VisitInvocation(operation);
    }

    public override void VisitPropertyReference(IPropertyReferenceOperation operation)
    {
        var isWritten = operation.Parent is IAssignmentOperation assignment && assignment.Target == operation;

        if (!isWritten && operation.Property.GetMethod is { } getter)
            CheckReceiver(operation, operation.Instance, getter);

        base.VisitPropertyReference(operation);
    }

    private void CheckReceiver(IOperation operation, IOperation? instance, IMethodSymbol member)
    {
        if (instance?.Type is not INamedTypeSymbol { TypeKind: TypeKind.Struct, IsReadOnly: false } type || member.IsReadOnly || member.IsStatic ||
            !SymbolEqualityComparer.Default.Equals(member.ContainingType, type) || !IsReadOnlyLocation(instance))
        {
            return;
        }

        if (ObjectSize.Struct(type) is not (> SmallSize and var bytes))
            return;

        var name = member.AssociatedSymbol?.Name ?? member.Name + "()";
        _found.Add(new(operation.Syntax.Span, bytes, $"{name} isn't readonly", _loops > 0, IsChangeable(member, CanBeReadOnly) ? member : null));
    }

    private bool IsChangeable<TSymbol>(TSymbol symbol, Func<TSymbol, bool> check) where TSymbol : ISymbol
    {
        if (_changeable.TryGetValue(symbol, out var known))
            return known;

        // A member that calls itself is not known to be harmless yet.
        _changeable[symbol] = false;
        return _changeable[symbol] = check(symbol);
    }

    private bool IsReadOnlyLocation(IOperation instance)
    {
        switch (instance)
        {
            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }:
                return _method is { IsReadOnly: true, ContainingType.IsValueType: true };

            case IParameterReferenceOperation { Parameter.RefKind: RefKind.In or RefKind.RefReadOnlyParameter }:
            case ILocalReferenceOperation { Local.RefKind: RefKind.RefReadOnly }:
            case IInvocationOperation { TargetMethod.RefKind: RefKind.RefReadOnly }:
            case IPropertyReferenceOperation { Property.RefKind: RefKind.RefReadOnly }:
                return true;

            case IFieldReferenceOperation { Field: { IsReadOnly: true } field }:
                return !(_method is { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } && _method.IsStatic == field.IsStatic && SymbolEqualityComparer.Default.Equals(_method.ContainingType, field.ContainingType));

            case IFieldReferenceOperation { Instance: { Type.IsValueType: true } inner }:
                return IsReadOnlyLocation(inner);

            default:
                return false;
        }
    }

    public override void VisitArgument(IArgumentOperation operation)
    {
        if (operation is { ArgumentKind: ArgumentKind.Explicit, Parameter: { RefKind: RefKind.None, Type: INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRefLikeType: false } type } parameter } &&
            operation.Value is IFieldReferenceOperation or ILocalReferenceOperation or IParameterReferenceOperation or IArrayElementReferenceOperation &&
            ObjectSize.Struct(type) is >= LargeArgument and var bytes && IsChangeable(parameter, CanBeIn))
        {
            _found.Add(new(operation.Syntax.Span, bytes, $"{parameter.Name} is passed by value", _loops > 0, parameter));
        }

        base.VisitArgument(operation);
    }

    private IOperation? Body(IMethodSymbol method)
    {
        if (!SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, _compilation.Assembly) || method.DeclaringSyntaxReferences is not [var reference])
            return null;

        var node = reference.GetSyntax(_cancellationToken);
        return node.SyntaxTree.Options is CSharpParseOptions { LanguageVersion: >= LanguageVersion.CSharp8 } ? _compilation.GetSemanticModel(node.SyntaxTree).GetOperation(node, _cancellationToken) : null;
    }

    #region readonly members

    private bool CanBeReadOnly(IMethodSymbol method)
    {
        if (method.OriginalDefinition is not { ReturnsByRef: false, IsInitOnly: false, MethodKind: MethodKind.Ordinary or MethodKind.PropertyGet } definition || Body(definition) is not { } body)
            return false;

        return !body.DescendantsAndSelf().Any(operation => operation is IInvalidOperation or IAddressOfOperation ||
                                                           operation is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } self && MayChange(self));
    }

    /// <summary>
    /// Whether this use of a value could write to it.
    /// </summary>
    private bool MayChange(IOperation value)
    {
        while (value.Parent is IFieldReferenceOperation field && field.Instance == value && value.Type is { IsValueType: true })
            value = field;

        switch (value.Parent)
        {
            case IAssignmentOperation assignment:
                return assignment.Target == value || assignment is ISimpleAssignmentOperation { IsRef: true };

            case IIncrementOrDecrementOperation or ITupleOperation { Parent: IDeconstructionAssignmentOperation } or IVariableInitializerOperation { Parent: IVariableDeclaratorOperation { Symbol.RefKind: RefKind.Ref } }:
                return true;

            case IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out }:
                return true;

            case IInvocationOperation call when call.Instance == value && value.Type is { IsReferenceType: false }:
                return !call.TargetMethod.IsReadOnly;

            case IPropertyReferenceOperation property when property.Instance == value && value.Type is { IsReferenceType: false }:
                return property.Property.GetMethod is not { IsReadOnly: true } || property.Parent is IAssignmentOperation target && target.Target == property ||
                       property.Parent is IIncrementOrDecrementOperation;

            case IEventReferenceOperation or IInlineArrayAccessOperation or null:
                return true;

            default:
                return false;
        }
    }

    #endregion

    #region in parameters

    private bool CanBeIn(IParameterSymbol parameter)
    {
        if (parameter.OriginalDefinition is not { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Ordinary, IsAsync: false, IsVirtual: false, IsAbstract: false, IsOverride: false, IsExtern: false, ReturnsByRef: false, ReturnsByRefReadonly: false } method, Type: not ITypeParameterSymbol } definition ||
            method.PartialDefinitionPart is not null || method.PartialImplementationPart is not null || method.IsIterator || ImplementsInterface(method) || definition.IsParams ||
            Body(method) is not { } body)
        {
            return false;
        }

        foreach (var operation in body.DescendantsAndSelf())
        {
            switch (operation)
            {
                case IInvalidOperation or IAddressOfOperation or IAwaitOperation or IAnonymousFunctionOperation or ILocalFunctionOperation or IDynamicInvocationOperation:
                    return false;

                case IParameterReferenceOperation reference when SymbolEqualityComparer.Default.Equals(reference.Parameter, definition) && MayChange(reference):
                    return false;

                // With a reference the method would see changes that the caller's variable gets while it runs.
                case IAssignmentOperation { Target: not (ILocalReferenceOperation { Local.RefKind: RefKind.None } or IDiscardOperation) and var target } when !IsPartOfLocal(target):
                case IIncrementOrDecrementOperation { Target: not ILocalReferenceOperation { Local.RefKind: RefKind.None } and var changed } when !IsPartOfLocal(changed):
                case IInvocationOperation call when !IsHarmless(call.TargetMethod):
                case IObjectCreationOperation { Type.IsValueType: false }:
                    return false;
            }
        }

        return true;
    }

    private static bool IsPartOfLocal(IOperation operation)
    {
        while (operation is IMemberReferenceOperation { Instance: { Type.IsValueType: true } inner })
            operation = inner;

        return operation is ILocalReferenceOperation { Local: { RefKind: RefKind.None, Type.IsValueType: true } } or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver };
    }

    private static bool IsHarmless(IMethodSymbol method)
        => method is { IsReadOnly: true, ContainingType.IsValueType: true } ||
           method.ContainingType is { Name: "Math" or "MathF", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } ||
           method.ContainingNamespace is { Name: "Numerics" or "Intrinsics" };

    private static bool ImplementsInterface(IMethodSymbol method)
        => !method.ExplicitInterfaceImplementations.IsEmpty ||
           method.ContainingType.AllInterfaces.SelectMany(type => type.GetMembers(method.Name)).Any(member => SymbolEqualityComparer.Default.Equals(method.ContainingType.FindImplementationForInterfaceMember(member), method));

    #endregion
}
