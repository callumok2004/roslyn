// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.CodeAnalysis.LanguageServer.Allocations;

/// <summary>
/// Heap sizes in a 64 bit process, measured on .NET 11.
/// </summary>
internal static class ObjectSize
{
    private const int Pointer = 8;
    private const int Header = 16;

    public const int Delegate = 56;

    // Where and Select over elements of up to 8 bytes.
    public const int ListIterator = 72;
    public const int ArrayIterator = 48;

    public const int ListEnumerator = 40;
    public const int ArrayEnumerator = 32;

    private static int Align(int value, int alignment) => (value + alignment - 1) / alignment * alignment;

    public static int? Box(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            type = nullable.TypeArguments[0];

        return ValueSize(type) is var (size, _) ? Header + Align(Math.Max(size, 1), Pointer) : null;
    }

    public static int? Array(ITypeSymbol element, int length)
        => ValueSize(element) is var (size, _) ? Align(Header + Pointer + size * length, Pointer) : null;

    public static int? Closure(IEnumerable<ITypeSymbol> captured, bool capturesThis)
    {
        var fields = capturesThis ? Pointer : 0;

        foreach (var type in captured)
        {
            if (ValueSize(type) is not var (size, _))
                return null;

            fields += size;
        }

        return Header + Align(fields, Pointer);
    }

    public static int? Struct(ITypeSymbol type) => ValueSize(type) is var (size, _) ? size : null;

    public static bool FitsInPointer(ITypeSymbol type) => ValueSize(type) is ( <= Pointer, _);

    private static (int Size, int Alignment)? ValueSize(ITypeSymbol type)
    {
        if (type.IsReferenceType || type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer)
            return (Pointer, Pointer);

        if (type.TypeKind == TypeKind.Enum)
            return ((INamedTypeSymbol)type).EnumUnderlyingType is { } underlying ? ValueSize(underlying) : null;

        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean or SpecialType.System_SByte or SpecialType.System_Byte:
                return (1, 1);
            case SpecialType.System_Char or SpecialType.System_Int16 or SpecialType.System_UInt16:
                return (2, 2);
            case SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Single:
                return (4, 4);
            case SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Double or SpecialType.System_IntPtr or SpecialType.System_UIntPtr or SpecialType.System_DateTime:
                return (8, 8);
            case SpecialType.System_Decimal:
                return (16, 8);
        }

        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Struct } named)
            return null;

        if (named.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true })
        {
            switch (named.Name)
            {
                case "TimeSpan":
                    return (8, 8);
                case "Guid":
                    return (16, 4);
                case "DateTimeOffset":
                    return (16, 8);
                case "DateOnly":
                    return (4, 4);
                case "TimeOnly":
                    return (8, 8);
            }
        }

        // Reference assemblies replace private fields, which hides the real size.
        if (named.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T && !named.IsTupleType &&
            named.ContainingAssembly.GetAttributes().Any(attribute => attribute.AttributeClass?.Name == "ReferenceAssemblyAttribute"))
        {
            return null;
        }

        if (named.GetAttributes().Any(attribute => attribute.AttributeClass?.Name is "StructLayoutAttribute" or "InlineArrayAttribute"))
            return null;

        if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            return ValueSize(named.TypeArguments[0]) is var (value, alignment) ? (value + alignment, alignment) : null;

        // Captured primary constructor parameters are fields that symbols don't show.
        if (!named.IsRecord && named.InstanceConstructors.Any(constructor => constructor.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() is CSharp.Syntax.StructDeclarationSyntax)))
            return null;

        return FieldsSize(named);
    }

    private static (int Size, int Alignment)? FieldsSize(INamedTypeSymbol type)
    {
        var offset = 0;
        var total = 0;
        var largest = 1;
        var hasReferences = false;
        var fields = type.IsTupleType ? type.TupleElements : type.GetMembers().OfType<IFieldSymbol>().Where(field => !field.IsStatic);

        foreach (var field in fields)
        {
            if (field.IsFixedSizeBuffer || field.RefKind != RefKind.None || ValueSize(field.Type) is not var (size, alignment))
                return null;

            hasReferences |= !field.Type.IsUnmanagedType;
            offset = Align(offset, alignment) + size;
            total += size;
            largest = Math.Max(largest, alignment);
        }

        // The runtime reorders the fields of structs that hold references.
        return (Math.Max(1, Align(hasReferences ? total : offset, largest)), largest);
    }
}
