// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Prowl.NamingFixer;

/// <summary>
/// Facts gathered once from the whole solution before renaming: the identifiers that appear in string
/// literals (likely reflection or serialization keys), and the types System.Text.Json serializes.
/// </summary>
internal sealed class SerializationGuards
{
    private const string JsonSerializerType = "System.Text.Json.JsonSerializer";
    private const string JsonSerializableAttribute = "System.Text.Json.Serialization.JsonSerializableAttribute";

    /// <summary>Words in a reflection-style method name, such as GetField or InvokeMember.</summary>
    private static readonly string[] s_reflectionWords = ["Field", "Property", "Member", "Method", "Event", "Type", "Invoke"];

    /// <summary>Words in an attribute parameter name that mean it takes a member name, such as conditionMemberName.</summary>
    private static readonly string[] s_memberParameterWords = ["member", "field", "property", "method", "event", "callback", "handler", "condition"];

    private readonly Dictionary<string, List<(Document Document, int Position)>> _stringLiterals;
    private readonly Dictionary<string, Location?> _reflectionUses = new(StringComparer.Ordinal);
    private readonly HashSet<string> _nameofNames;
    private readonly HashSet<string> _jsonTypeIds;

    private SerializationGuards(Dictionary<string, List<(Document, int)>> stringLiterals, HashSet<string> nameofNames, HashSet<string> jsonTypeIds)
    {
        _stringLiterals = stringLiterals;
        _nameofNames = nameofNames;
        _jsonTypeIds = jsonTypeIds;
    }

    /// <summary>Scans the given documents for identifier-like string literals, nameof() arguments and System.Text.Json usage.</summary>
    public static async Task<SerializationGuards> BuildAsync(IEnumerable<Document> documents, CancellationToken cancellationToken)
    {
        Dictionary<string, List<(Document, int)>> literals = new(StringComparer.Ordinal);
        HashSet<string> nameofNames = new(StringComparer.Ordinal);
        Dictionary<string, ITypeSymbol> jsonRoots = new(StringComparer.Ordinal);

        foreach (Document document in documents)
        {
            SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken);
            if (root == null)
                continue;

            bool mentionsJson = false;
            foreach (SyntaxToken token in root.DescendantTokens())
            {
                if (token.IsKind(SyntaxKind.StringLiteralToken) || token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken) || token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken))
                {
                    if (!IsMemberNameContext(token))
                        continue;

                    // "Namespace.Type" and "Type.Member" strings name their last segment.
                    string value = token.ValueText;
                    string lastSegment = value[(value.LastIndexOf('.') + 1)..];
                    if (SyntaxFacts.IsValidIdentifier(value))
                        AddLiteral(literals, value, document, token.SpanStart);
                    if (lastSegment != value && SyntaxFacts.IsValidIdentifier(lastSegment))
                        AddLiteral(literals, lastSegment, document, token.SpanStart);
                }
                else if (token.IsKind(SyntaxKind.IdentifierToken))
                {
                    if (token.ValueText is "JsonSerializer" or "JsonSerializable" or "JsonSerializableAttribute")
                        mentionsJson = true;
                    else if (token.ValueText == "nameof" && token.Parent?.Parent is InvocationExpressionSyntax { ArgumentList.Arguments: [{ } argument] })
                        nameofNames.Add(argument.Expression.GetLastToken().ValueText);
                }
            }

            if (mentionsJson)
                await CollectJsonRootsAsync(document, root, jsonRoots, cancellationToken);
        }

        return new SerializationGuards(literals, nameofNames, ExpandJsonTypes(jsonRoots.Values));
    }

    private static void AddLiteral(Dictionary<string, List<(Document, int)>> literals, string value, Document document, int position)
    {
        if (!literals.TryGetValue(value, out List<(Document, int)>? list))
            literals[value] = list = [];
        list.Add((document, position));
    }

    /// <summary>
    /// A quick syntax-only filter for string literals that might name a member or type: attribute arguments,
    /// and arguments to calls whose name mentions a field, property, member, method, event or type.
    /// <see cref="FindReflectionUseAsync"/> confirms them with the semantic model.
    /// </summary>
    private static bool IsMemberNameContext(SyntaxToken token)
    {
        if (token.Parent is not LiteralExpressionSyntax literal)
            return false;

        switch (literal.Parent)
        {
            case AttributeArgumentSyntax:
                return true;
            case ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax invocation } }:
                string name = invocation.Expression switch
                {
                    MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
                    SimpleNameSyntax simple => simple.Identifier.ValueText,
                    _ => "",
                };
                return s_reflectionWords.Any(word => name.Contains(word, StringComparison.Ordinal));
            default:
                return false;
        }
    }

    /// <summary>
    /// Finds a string literal with the text <paramref name="name"/> that is probably used to look a member or
    /// type up by name: an argument to a System.Reflection or System.Type call, to a reflection-style method
    /// outside the System namespaces, or to an attribute parameter whose name mentions a member (such as
    /// <c>[SerializeIf("Member")]</c>). Returns null when there is none.
    /// </summary>
    public async Task<Location?> FindReflectionUseAsync(string name, CancellationToken cancellationToken)
    {
        if (_reflectionUses.TryGetValue(name, out Location? cached))
            return cached;

        Location? found = null;
        foreach ((Document document, int position) in _stringLiterals.GetValueOrDefault(name) ?? [])
        {
            if (await IsReflectionUseAsync(document, position, cancellationToken))
            {
                SyntaxTree tree = (await document.GetSyntaxTreeAsync(cancellationToken))!;
                found = Location.Create(tree, (await tree.GetRootAsync(cancellationToken)).FindToken(position).Span);
                break;
            }
        }
        _reflectionUses[name] = found;
        return found;
    }

    /// <summary>Uses the semantic model to decide whether the string literal at a position names a member or type.</summary>
    private static async Task<bool> IsReflectionUseAsync(Document document, int position, CancellationToken cancellationToken)
    {
        SyntaxNode root = (await document.GetSyntaxRootAsync(cancellationToken))!;
        SemanticModel model = (await document.GetSemanticModelAsync(cancellationToken))!;
        if (root.FindToken(position).Parent is not LiteralExpressionSyntax literal)
            return false;

        switch (literal.Parent)
        {
            case AttributeArgumentSyntax { Parent: AttributeArgumentListSyntax { Parent: AttributeSyntax attribute } } argument:
            {
                string? parameterName = argument.NameEquals?.Name.Identifier.ValueText ?? argument.NameColon?.Name.Identifier.ValueText;
                if (parameterName == null && model.GetSymbolInfo(attribute, cancellationToken).Symbol is IMethodSymbol constructor)
                {
                    int index = attribute.ArgumentList!.Arguments.IndexOf(argument);
                    parameterName = index < constructor.Parameters.Length ? constructor.Parameters[index].Name : constructor.Parameters.LastOrDefault()?.Name;
                }
                return parameterName == null || s_memberParameterWords.Any(word => parameterName.Contains(word, StringComparison.OrdinalIgnoreCase));
            }

            case ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax invocation } }:
            {
                SymbolInfo info = model.GetSymbolInfo(invocation, cancellationToken);
                if ((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is not IMethodSymbol method)
                    return true;

                string typeName = method.ContainingType.ToDisplayString();
                string namespaceName = method.ContainingType.ContainingNamespace.ToDisplayString();
                if (namespaceName == "System" || namespaceName.StartsWith("System.", StringComparison.Ordinal) || namespaceName.StartsWith("Microsoft.", StringComparison.Ordinal))
                {
                    return namespaceName.StartsWith("System.Reflection", StringComparison.Ordinal)
                        || typeName is "System.Type" or "System.Activator" or "System.Delegate" or "System.Linq.Expressions.Expression";
                }
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>Checks whether any nameof() in the solution names something called <paramref name="name"/>.</summary>
    public bool IsUsedInNameof(string name) => _nameofNames.Contains(name);

    /// <summary>Checks whether System.Text.Json reads and writes this member under its own name.</summary>
    public bool IsJsonKeyed(ISymbol member)
    {
        if (member is not (IPropertySymbol or IFieldSymbol) || member.IsStatic || member.DeclaredAccessibility != Accessibility.Public)
            return false;
        if (member.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonPropertyNameAttribute"))
            return false;

        string? typeId = member.ContainingType.OriginalDefinition.GetDocumentationCommentId();
        return typeId != null && _jsonTypeIds.Contains(typeId);
    }

    /// <summary>Records the types passed to JsonSerializer calls and listed in [JsonSerializable] attributes.</summary>
    private static async Task CollectJsonRootsAsync(Document document, SyntaxNode root, Dictionary<string, ITypeSymbol> roots, CancellationToken cancellationToken)
    {
        SemanticModel? model = await document.GetSemanticModelAsync(cancellationToken);
        if (model == null)
            return;

        foreach (InvocationExpressionSyntax invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol method
                || method.ContainingType?.ToDisplayString() != JsonSerializerType)
                continue;

            foreach (ITypeSymbol typeArgument in method.TypeArguments)
                AddRoot(roots, typeArgument);
            foreach (ArgumentSyntax argument in invocation.ArgumentList.Arguments)
            {
                if (argument.Expression is TypeOfExpressionSyntax typeOf)
                    AddRoot(roots, model.GetTypeInfo(typeOf.Type, cancellationToken).Type);
                else if (method.TypeArguments.Length == 0 && argument == invocation.ArgumentList.Arguments[0] && method.Name.StartsWith("Serialize", StringComparison.Ordinal))
                    AddRoot(roots, model.GetTypeInfo(argument.Expression, cancellationToken).Type);
            }
        }

        foreach (AttributeSyntax attribute in root.DescendantNodes().OfType<AttributeSyntax>())
        {
            if (model.GetTypeInfo(attribute, cancellationToken).Type?.ToDisplayString() != JsonSerializableAttribute)
                continue;
            foreach (AttributeArgumentSyntax argument in attribute.ArgumentList?.Arguments ?? [])
            {
                if (argument.Expression is TypeOfExpressionSyntax typeOf)
                    AddRoot(roots, model.GetTypeInfo(typeOf.Type, cancellationToken).Type);
            }
        }
    }

    private static void AddRoot(Dictionary<string, ITypeSymbol> roots, ITypeSymbol? type)
    {
        string? id = type?.OriginalDefinition.GetDocumentationCommentId();
        if (type != null && id != null)
            roots.TryAdd(id + "|" + type.ToDisplayString(), type);
    }

    /// <summary>Adds every source type reachable through the public members of the root types.</summary>
    private static HashSet<string> ExpandJsonTypes(IEnumerable<ITypeSymbol> roots)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        Queue<ITypeSymbol> pending = new(roots);
        while (pending.Count > 0)
        {
            ITypeSymbol type = pending.Dequeue();
            switch (type)
            {
                case IArrayTypeSymbol array:
                    pending.Enqueue(array.ElementType);
                    continue;
                case INamedTypeSymbol named:
                    foreach (ITypeSymbol argument in named.TypeArguments)
                        pending.Enqueue(argument);
                    break;
                default:
                    continue;
            }

            if (!type.Locations.Any(location => location.IsInSource))
                continue;
            string? id = type.OriginalDefinition.GetDocumentationCommentId();
            if (id == null || !ids.Add(id))
                continue;

            foreach (ISymbol member in type.GetMembers())
            {
                if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public)
                    continue;
                if (member is IPropertySymbol property)
                    pending.Enqueue(property.Type);
                else if (member is IFieldSymbol field)
                    pending.Enqueue(field.Type);
            }
            if (type.BaseType != null)
                pending.Enqueue(type.BaseType);
        }
        return ids;
    }
}

/// <summary>What the Echo serializer saves, and how it finds renamed members and types again.</summary>
internal static class EchoSerialization
{
    /// <summary>The attribute that lets Echo load data saved under an old member or type name.</summary>
    public const string FormerlySerializedAsType = "Prowl.Echo.FormerlySerializedAsAttribute";

    /// <summary>The namespace of the Echo attributes.</summary>
    public const string Namespace = "Prowl.Echo";

    /// <summary>
    /// Checks whether Echo saves a field or property under its name: public instance fields, fields with
    /// [SerializeField] or [DataMember], and [DataMember] properties with a getter and a setter, minus
    /// [SerializeIgnore] and [NonSerialized], in types that don't write their own data with ISerializable.
    /// </summary>
    public static bool IsSavedByName(ISymbol member)
    {
        if (member.IsStatic || member.ContainingType is not { } type || !CanBeSaved(type) || ImplementsCustomSerialization(type))
            return false;

        switch (member)
        {
            case IFieldSymbol field:
                if (field.IsConst || field.IsImplicitlyDeclared)
                    return false;
                bool included = field.DeclaredAccessibility == Accessibility.Public
                    || HasAttribute(field, "Prowl.Echo.SerializeFieldAttribute")
                    || HasAttribute(field, "System.Runtime.Serialization.DataMemberAttribute");
                bool excluded = HasAttribute(field, "Prowl.Echo.SerializeIgnoreAttribute")
                    || HasAttribute(field, "System.NonSerializedAttribute");
                return included && !excluded;

            case IPropertySymbol property:
                return HasAttribute(property, "System.Runtime.Serialization.DataMemberAttribute")
                    && property.GetMethod != null
                    && property.SetMethod != null
                    && !property.IsIndexer;

            default:
                return false;
        }
    }

    /// <summary>Checks whether Echo can create and save instances of a type, so saved data may name it.</summary>
    public static bool CanBeSaved(INamedTypeSymbol type)
        => type.TypeKind == TypeKind.Struct || (type.TypeKind == TypeKind.Class && !type.IsStatic && !type.IsAbstract);

    /// <summary>Checks whether a type implements Echo's ISerializable and so chooses its own keys.</summary>
    public static bool ImplementsCustomSerialization(INamedTypeSymbol type)
        => type.AllInterfaces.Any(@interface => @interface.ToDisplayString() == "Prowl.Echo.ISerializable");

    /// <summary>
    /// Gets the names to list in [FormerlySerializedAs] on a renamed type. Echo compares them with both the
    /// short name it writes in compact mode and the last segment of the full name, which for a nested type
    /// is <c>Outer+Inner</c>.
    /// </summary>
    public static IReadOnlyList<string> FormerTypeNames(INamedTypeSymbol type)
    {
        if (type.ContainingType == null)
            return [type.Name];

        string nested = type.Name;
        for (INamedTypeSymbol? outer = type.ContainingType; outer != null; outer = outer.ContainingType)
            nested = outer.MetadataName + "+" + nested;
        return [nested, type.Name];
    }

    private static bool HasAttribute(ISymbol symbol, string fullName)
        => symbol.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == fullName);
}
