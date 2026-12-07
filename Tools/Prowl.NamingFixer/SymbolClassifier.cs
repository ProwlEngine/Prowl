// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Prowl.NamingFixer;

/// <summary>Works out which naming rule facts apply to a symbol, and whether it is part of a public API.</summary>
internal static class SymbolClassifier
{
    /// <summary>
    /// Gets the naming facts for a symbol, or null when naming rules don't apply to it: compiler generated
    /// symbols, discards, enum members, and names dictated by another declaration (overrides, interface
    /// implementations and their parameters, and positional record parameters).
    /// </summary>
    public static SymbolFacts? Classify(ISymbol symbol)
    {
        if (symbol.IsImplicitlyDeclared || symbol.Name.Length == 0 || symbol.Name.All(c => c == '_'))
            return null;

        NamingKind? kind = symbol switch
        {
            INamedTypeSymbol type => type.TypeKind switch
            {
                TypeKind.Class => NamingKind.Class,
                TypeKind.Struct => NamingKind.Struct,
                TypeKind.Interface => NamingKind.Interface,
                TypeKind.Enum => NamingKind.Enum,
                TypeKind.Delegate => NamingKind.Delegate,
                _ => null,
            },
            IMethodSymbol method => method.MethodKind switch
            {
                MethodKind.Ordinary => NamingKind.Method,
                MethodKind.LocalFunction => NamingKind.LocalFunction,
                _ => null,
            },
            IPropertySymbol property => property.IsIndexer ? null : NamingKind.Property,
            IFieldSymbol field => field.ContainingType.TypeKind == TypeKind.Enum || field.ContainingType.IsTupleType ? null : NamingKind.Field,
            IEventSymbol => NamingKind.Event,
            IParameterSymbol => NamingKind.Parameter,
            ITypeParameterSymbol => NamingKind.TypeParameter,
            ILocalSymbol => NamingKind.Local,
            _ => null,
        };

        if (kind == null || IsNameDictated(symbol))
            return null;

        return new SymbolFacts(kind.Value, GetAccessibility(symbol), GetModifiers(symbol));
    }

    /// <summary>
    /// Checks whether code outside the assembly can see the symbol: it and every containing type are public,
    /// or protected inside a type that can be inherited. Parameters and type parameters follow their owner;
    /// locals, local functions and lambda parameters are never public.
    /// </summary>
    public static bool IsPublicApi(ISymbol symbol)
    {
        switch (symbol)
        {
            case ILocalSymbol:
            case IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction }:
                return false;
            case IParameterSymbol parameter:
                return IsPublicApi(parameter.ContainingSymbol);
            case ITypeParameterSymbol typeParameter:
                return IsPublicApi(typeParameter.ContainingSymbol);
        }

        for (ISymbol? current = symbol; current != null && current is not INamespaceSymbol; current = current.ContainingType)
        {
            switch (current.DeclaredAccessibility)
            {
                case Accessibility.Public:
                    break;
                case Accessibility.Protected:
                case Accessibility.ProtectedOrInternal:
                    if (current.ContainingType is { IsSealed: true } or { TypeKind: TypeKind.Struct })
                        return false;
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    /// <summary>Checks whether IDE1006 is turned off for the symbol with <c>#pragma warning disable</c> or <c>[SuppressMessage]</c>.</summary>
    public static bool IsNamingSuppressed(ISymbol symbol, SyntaxTree tree, int position)
    {
        for (ISymbol? current = symbol; current != null; current = current.ContainingSymbol)
        {
            foreach (AttributeData attribute in current.GetAttributes())
            {
                if (attribute.AttributeClass?.Name == "SuppressMessageAttribute"
                    && attribute.ConstructorArguments.Length >= 2
                    && attribute.ConstructorArguments[1].Value is string check
                    && check.StartsWith("IDE1006", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        bool disabled = false;
        CSharpSyntaxNode root = (CSharpSyntaxNode)tree.GetRoot();
        for (DirectiveTriviaSyntax? directive = root.GetFirstDirective(); directive != null && directive.SpanStart < position; directive = directive.GetNextDirective())
        {
            if (directive is not PragmaWarningDirectiveTriviaSyntax pragma)
                continue;

            bool appliesToNaming = pragma.ErrorCodes.Count == 0
                || pragma.ErrorCodes.Any(code => code.ToString().Equals("IDE1006", StringComparison.OrdinalIgnoreCase));
            if (appliesToNaming)
                disabled = pragma.DisableOrRestoreKeyword.IsKind(SyntaxKind.DisableKeyword);
        }
        return disabled;
    }

    /// <summary>Checks whether a symbol's name is set by another declaration, so it can't be renamed on its own.</summary>
    private static bool IsNameDictated(ISymbol symbol)
    {
        switch (symbol)
        {
            case IMethodSymbol or IPropertySymbol or IEventSymbol:
                return symbol.IsOverride || HasExplicitImplementation(symbol) || ImplementsInterfaceMember(symbol);

            case IParameterSymbol parameter:
                if (parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor
                    && constructor.ContainingType.IsRecord
                    && constructor.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() is TypeDeclarationSyntax))
                    return true;
                return parameter.ContainingSymbol is IMethodSymbol or IPropertySymbol && IsNameDictated(parameter.ContainingSymbol);

            case ITypeParameterSymbol typeParameter:
                return typeParameter.ContainingSymbol is IMethodSymbol method && IsNameDictated(method);

            default:
                return false;
        }
    }

    private static bool HasExplicitImplementation(ISymbol symbol) => symbol switch
    {
        IMethodSymbol method => method.ExplicitInterfaceImplementations.Length > 0,
        IPropertySymbol property => property.ExplicitInterfaceImplementations.Length > 0,
        IEventSymbol @event => @event.ExplicitInterfaceImplementations.Length > 0,
        _ => false,
    };

    /// <summary>Checks whether a member implicitly implements a member of one of its type's interfaces.</summary>
    private static bool ImplementsInterfaceMember(ISymbol member)
    {
        INamedTypeSymbol? type = member.ContainingType;
        if (type == null || type.TypeKind == TypeKind.Interface)
            return false;

        foreach (INamedTypeSymbol @interface in type.AllInterfaces)
        {
            foreach (ISymbol interfaceMember in @interface.GetMembers(member.Name))
            {
                if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(interfaceMember), member))
                    return true;
            }
        }
        return false;
    }

    private static NamingAccessibility GetAccessibility(ISymbol symbol)
    {
        if (symbol is ILocalSymbol or IParameterSymbol or ITypeParameterSymbol or IMethodSymbol { MethodKind: MethodKind.LocalFunction })
            return NamingAccessibility.Local;

        return symbol.DeclaredAccessibility switch
        {
            Accessibility.Public => NamingAccessibility.Public,
            Accessibility.Internal => NamingAccessibility.Internal,
            Accessibility.Private => NamingAccessibility.Private,
            Accessibility.Protected => NamingAccessibility.Protected,
            Accessibility.ProtectedOrInternal => NamingAccessibility.ProtectedInternal,
            Accessibility.ProtectedAndInternal => NamingAccessibility.PrivateProtected,
            _ => NamingAccessibility.Local,
        };
    }

    private static NamingModifiers GetModifiers(ISymbol symbol)
    {
        NamingModifiers modifiers = NamingModifiers.None;
        bool isConst = symbol is IFieldSymbol { IsConst: true } or ILocalSymbol { IsConst: true };

        if (symbol.IsAbstract)
            modifiers |= NamingModifiers.Abstract;
        if (symbol is IMethodSymbol { IsAsync: true })
            modifiers |= NamingModifiers.Async;
        if (isConst)
            modifiers |= NamingModifiers.Const;
        if (symbol is IFieldSymbol { IsReadOnly: true })
            modifiers |= NamingModifiers.ReadOnly;

        // Constants are implicitly static, but the IDE doesn't treat them as matching "static".
        if (symbol.IsStatic && !isConst)
            modifiers |= NamingModifiers.Static;
        return modifiers;
    }
}
