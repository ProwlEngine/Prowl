// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Prowl.Echo.Formatters;

// Preserves a dictionary/set comparer across a round trip. Without it a collection built with a custom
// comparer (e.g. StringComparer.OrdinalIgnoreCase) comes back with the default comparer.
internal static class ComparerSupport
{
    // A tag describing the collection's comparer, or null when it has none or the element type's default (nothing to store).
    // Native AOT only keeps the Comparer getters because of the dependencies declared here.
    [DynamicDependency("Comparer", typeof(Dictionary<,>))]
    [DynamicDependency("Comparer", typeof(HashSet<>))]
    [DynamicDependency("Comparer", typeof(SortedDictionary<,>))]
    [DynamicDependency("Comparer", typeof(SortedList<,>))]
    [DynamicDependency("Comparer", typeof(ConcurrentDictionary<,>))]
#if NET9_0_OR_GREATER
    [DynamicDependency("Comparer", typeof(OrderedDictionary<,>))]
#endif
    public static EchoObject? Serialize(object collection, Type elementType, SerializationContext ctx)
    {
        object? comparer;
        try
        {
            comparer = collection.GetType().GetProperty("Comparer")?.GetValue(collection);
            if (comparer == null || IsDefault(comparer, elementType))
                return null;
        }
        catch (Exception ex)
        {
            // Only the comparer is lost, not the entries.
            ctx.ReportError(SerializationErrorKind.Field, $"Failed to read the comparer of {collection.GetType()}, keeping its entries without it", collection, ex);
            return null;
        }

        string? known = KnownName(comparer);
        if (known != null)
            return new EchoObject("string:" + known);

        // Best effort for custom comparers: reconstructs if the type is serializable.
        return Serializer.Serialize(typeof(object), comparer, ctx);
    }

    public static object? Deserialize(EchoObject? tag, SerializationContext ctx)
    {
        if (tag == null || tag.TagType == EchoType.Null)
            return null;

        if (tag.TagType == EchoType.String && tag.StringValue.StartsWith("string:", StringComparison.Ordinal))
            return FromName(tag.StringValue["string:".Length..]);

        try { return Serializer.Deserialize<object>(tag, ctx); }
        catch { return null; }
    }

    // Creates the collection through its comparer-taking constructor when a comparer is present.
    public static object CreateCollection(Type targetType, object? comparer)
    {
        if (comparer != null)
        {
            foreach (ConstructorInfo ctor in targetType.GetConstructors())
            {
                ParameterInfo[] ps = ctor.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType.IsInstanceOfType(comparer))
                    return ctor.Invoke(new[] { comparer });
            }
        }
        return Activator.CreateInstance(targetType, nonPublic: true)
            ?? throw new InvalidOperationException($"Failed to create instance of type: {targetType}");
    }

    // Only looks up a default the comparer could be, since Native AOT may have no code for the other one.
    private static bool IsDefault(object comparer, Type elementType)
        => (comparer is IEqualityComparer && ReferenceEquals(comparer, DefaultOf(typeof(EqualityComparer<>), elementType)))
        || (comparer is IComparer && ReferenceEquals(comparer, DefaultOf(typeof(Comparer<>), elementType)));

    [DynamicDependency("Default", typeof(EqualityComparer<>))]
    [DynamicDependency("Default", typeof(Comparer<>))]
    private static object? DefaultOf(Type comparerType, Type elementType)
        => comparerType.MakeGenericType(elementType).GetProperty("Default")!.GetValue(null);

    private static string? KnownName(object comparer)
    {
        if (ReferenceEquals(comparer, StringComparer.Ordinal)) return "Ordinal";
        if (ReferenceEquals(comparer, StringComparer.OrdinalIgnoreCase)) return "OrdinalIgnoreCase";
        if (ReferenceEquals(comparer, StringComparer.InvariantCulture)) return "InvariantCulture";
        if (ReferenceEquals(comparer, StringComparer.InvariantCultureIgnoreCase)) return "InvariantCultureIgnoreCase";
        if (ReferenceEquals(comparer, StringComparer.CurrentCulture)) return "CurrentCulture";
        if (ReferenceEquals(comparer, StringComparer.CurrentCultureIgnoreCase)) return "CurrentCultureIgnoreCase";
        return null;
    }

    private static StringComparer? FromName(string name) => name switch
    {
        "Ordinal" => StringComparer.Ordinal,
        "OrdinalIgnoreCase" => StringComparer.OrdinalIgnoreCase,
        "InvariantCulture" => StringComparer.InvariantCulture,
        "InvariantCultureIgnoreCase" => StringComparer.InvariantCultureIgnoreCase,
        "CurrentCulture" => StringComparer.CurrentCulture,
        "CurrentCultureIgnoreCase" => StringComparer.CurrentCultureIgnoreCase,
        _ => null
    };
}
