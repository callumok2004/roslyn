// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CodeAnalysis.Operations;

namespace Microsoft.CodeAnalysis.LanguageServer.Allocations;

/// <summary>
/// Finds heap allocations that the source doesn't spell out. An explicit <c>new</c> is not reported.
/// </summary>
internal sealed class AllocationFinder : OperationWalker
{
    private readonly List<HiddenAllocation> _found = [];
    private readonly CancellationToken _cancellationToken;
    private int _loops;

    private AllocationFinder(CancellationToken cancellationToken)
        => _cancellationToken = cancellationToken;

    public static HiddenAllocation[] Find(SemanticModel model, CancellationToken cancellationToken)
    {
        var finder = new AllocationFinder(cancellationToken);
        var root = model.SyntaxTree.GetRoot(cancellationToken);
        var visited = new HashSet<SyntaxNode>();

        foreach (var node in root.DescendantNodesAndSelf(node => !visited.Contains(node)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (model.GetOperation(node, cancellationToken) is not { Parent: null } operation)
                continue;

            // Top level statements belong to the compilation unit, which also holds the types.
            if (node != root)
                visited.Add(node);

            if (operation is not IAttributeOperation)
                finder.Visit(operation);
        }

        return [.. finder._found];
    }

    private void Report(IOperation operation, string kind, string? detail = null, int? bytes = null)
        => _found.Add(new HiddenAllocation
        {
            Line = operation.Syntax.SyntaxTree.GetLineSpan(operation.Syntax.Span, _cancellationToken).StartLinePosition.Line,
            Kind = kind,
            Detail = detail,
            Bytes = bytes,
            InLoop = _loops > 0,
        });

    private static string Name(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

    private static bool IsString(ITypeSymbol? type) => type?.SpecialType == SpecialType.System_String;

    private static bool IsConcatenation(IOperation? operation)
        => operation is IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } binary && IsString(binary.Type) ||
           operation is ICompoundAssignmentOperation { OperatorKind: BinaryOperatorKind.Add } assignment && IsString(assignment.Type);

    // Exceptions are rare, so what it takes to build one doesn't matter.
    public override void VisitThrow(IThrowOperation operation)
    {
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

    public override void VisitForEachLoop(IForEachLoopOperation operation)
    {
        var collection = operation.Collection;

        while (collection is IConversionOperation { IsImplicit: true } conversion)
            collection = conversion.Operand;

        // What LINQ returns is its own enumerator the first time around.
        var isChain = collection is IInvocationOperation call && IsLinq(call.TargetMethod) && call.TargetMethod.Name != "AsEnumerable";

        if (!operation.IsAsynchronous && !isChain && collection.Type is { TypeKind: TypeKind.Interface } type)
            Report(collection, "enumerator", Name(type));

        Visit(collection);
        _loops++;
        Visit(operation.LoopControlVariable);
        Visit(operation.Body);
        _loops--;
    }

    public override void VisitAnonymousFunction(IAnonymousFunctionOperation operation)
        => VisitFunction(operation.Body);

    public override void VisitLocalFunction(ILocalFunctionOperation operation)
        => VisitFunction(operation.Body);

    // A loop around a function doesn't say how often the function runs.
    private void VisitFunction(IOperation? body)
    {
        var loops = _loops;
        _loops = 0;
        Visit(body);
        _loops = loops;
    }

    public override void VisitDelegateCreation(IDelegateCreationOperation operation)
    {
        if (operation.Target is IAnonymousFunctionOperation function)
            ReportFunction(operation, function);
        else if (operation.Target is IMethodReferenceOperation { Instance: not null, Method.MethodKind: not MethodKind.LocalFunction } method)
            Report(operation, "delegate", method.Method.Name, ObjectSize.Delegate);

        base.VisitDelegateCreation(operation);
    }

    private void ReportFunction(IOperation creation, IAnonymousFunctionOperation function)
    {
        var captured = new List<string>();
        var types = new List<ITypeSymbol>();
        var usesThis = false;

        foreach (var inner in function.Body.Descendants())
        {
            var symbol = inner switch
            {
                ILocalReferenceOperation { Local.IsConst: false } local => (ISymbol)local.Local,
                IParameterReferenceOperation parameter => parameter.Parameter,
                _ => null,
            };

            if (inner is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
            {
                usesThis = true;
            }
            else if (symbol is not null && !IsInside(symbol, function.Symbol) && !captured.Contains(symbol.Name))
            {
                captured.Add(symbol.Name);
                types.Add(inner.Type!);
            }
        }

        // Without captures the compiler creates the delegate once and keeps it.
        if (captured.Count > 0)
            Report(creation, "closure", string.Join(", ", captured), ObjectSize.Delegate + ObjectSize.Closure(types, usesThis));
        else if (usesThis)
            Report(creation, "delegate", "this", ObjectSize.Delegate);
    }

    private static bool IsInside(ISymbol symbol, IMethodSymbol function)
    {
        for (var container = symbol.ContainingSymbol; container is not null; container = container.ContainingSymbol)
        {
            if (SymbolEqualityComparer.Default.Equals(container, function))
                return true;
        }

        return false;
    }

    public override void VisitConversion(IConversionOperation operation)
    {
        // Concatenation calls ToString instead of boxing its operands.
        if (operation.Operand.Type is { IsValueType: true, TypeKind: not TypeKind.TypeParameter } from &&
            operation.Type is { IsReferenceType: true } &&
            operation.OperatorMethod is null &&
            !IsConcatenation(operation.Parent))
        {
            Report(operation, "boxing", Name(from), ObjectSize.Box(from));
        }

        base.VisitConversion(operation);
    }

    public override void VisitInvocation(IInvocationOperation operation)
    {
        // Receivers first, so that chained calls are reported in reading order.
        base.VisitInvocation(operation);

        var method = operation.TargetMethod;

        if (IsLinq(method))
            ReportLinq(operation, method);

        if (operation.Instance?.Type is { IsValueType: true, TypeKind: not TypeKind.TypeParameter } instance &&
            method.ContainingType.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum &&
            method.Name is not ("HasFlag" or "GetHashCode"))
        {
            Report(operation, "boxing", Name(instance), ObjectSize.Box(instance));
        }
    }

    private static bool IsLinq(IMethodSymbol method)
        => method.ContainingType is { Name: "Enumerable", ContainingNamespace: { Name: "Linq", ContainingNamespace.Name: "System" } };

    private static IOperation Unconverted(IOperation operation)
    {
        while (operation is IConversionOperation { IsImplicit: true } conversion)
            operation = conversion.Operand;

        return operation;
    }

    private void ReportLinq(IInvocationOperation operation, IMethodSymbol method)
    {
        if (operation.Arguments is not [{ Value: var first }, ..] || method.Name is "Empty" or "AsEnumerable")
            return;

        var source = Unconverted(first);
        var isArray = source.Type is IArrayTypeSymbol;
        var isList = source.Type is INamedTypeSymbol { Name: "List", ContainingNamespace: { Name: "Generic", ContainingNamespace.Name: "Collections" } };
        var isChain = source is IInvocationOperation inner && IsLinq(inner.TargetMethod);
        var hasArgument = operation.Arguments.Length > 1;

        switch (method.Name)
        {
            // These read lists and arrays directly, and a chain enumerates itself.
            case "Count" or "Any" or "All" or "First" or "FirstOrDefault" or "Last" or "LastOrDefault" or "Single" or "SingleOrDefault" or
                 "ElementAt" or "ElementAtOrDefault" or "Contains" or "Aggregate" or "SequenceEqual":
            case "Sum" or "Min" or "Max" or "Average" when !hasArgument:
                if (!isArray && !isList && !isChain)
                    Report(operation, "enumerator", source.Type is null ? null : Name(source.Type));

                return;

            case "Sum" or "Min" or "Max" or "Average" or "MinBy" or "MaxBy":
                if (!isChain)
                    Report(operation, "enumerator", source.Type is null ? null : Name(source.Type), isList ? ObjectSize.ListEnumerator : isArray ? ObjectSize.ArrayEnumerator : null);

                return;

            case "Where" or "Select" when method.TypeArguments.All(ObjectSize.FitsInPointer):
                Report(operation, "LINQ", method.Name, isList ? ObjectSize.ListIterator : isArray ? ObjectSize.ArrayIterator : null);
                return;

            default:
                Report(operation, "LINQ", method.Name);
                return;
        }
    }

    public override void VisitArgument(IArgumentOperation operation)
    {
        if (operation is { ArgumentKind: ArgumentKind.ParamArray, Value: IArrayCreationOperation { Initializer.ElementValues.Length: > 0 and var length, Type: IArrayTypeSymbol array } })
            Report(operation, "params array", bytes: ObjectSize.Array(array.ElementType, length));

        base.VisitArgument(operation);
    }

    public override void VisitBinaryOperator(IBinaryOperation operation)
    {
        if (IsConcatenation(operation) && !operation.ConstantValue.HasValue && !IsConcatenation(operation.Parent))
            Report(operation, "string");

        base.VisitBinaryOperator(operation);
    }

    public override void VisitCompoundAssignment(ICompoundAssignmentOperation operation)
    {
        if (IsConcatenation(operation))
            Report(operation, "string");

        base.VisitCompoundAssignment(operation);
    }

    public override void VisitInterpolatedString(IInterpolatedStringOperation operation)
    {
        if (IsString(operation.Type) && !operation.ConstantValue.HasValue && operation.Parts.Any(part => part is IInterpolationOperation) &&
            !IsConcatenation(operation.Parent) && operation.Parent is not IInterpolatedStringHandlerCreationOperation)
        {
            Report(operation, "string");
        }

        base.VisitInterpolatedString(operation);
    }
}
