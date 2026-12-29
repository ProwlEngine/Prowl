// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace Prowl.Echo.Formatters;

internal sealed class DictionaryFormat : ISerializationFormat
{
    private static readonly GenerationalCache<Type, Type[]> s_typeArgCache = new();

    public bool CanHandle(Type type) =>
        type.IsAssignableTo(typeof(IDictionary)) &&
        (type.IsGenericType || InheritsEntries(type)) &&
        GetTypeArgs(type).Length >= 2;

    internal static void ClearCache() => s_typeArgCache.Clear();

    // Whether a non-generic type gets its entries from a built-in generic dictionary it extends. A type that may
    // already save them another way is left to the other formats.
    private static bool InheritsEntries(Type type)
    {
        if (CollectionReferences.HasCustomSerialization(type))
            return false;

        Type? root = null;
        for (Type? parent = type.BaseType; parent != null; parent = parent.BaseType)
            if (parent.IsGenericType && parent.IsAssignableTo(typeof(IDictionary)))
                root = parent.GetGenericTypeDefinition();
        return root?.Namespace is "System.Collections.Generic" or "System.Collections.Concurrent";
    }

    // The key type followed by the value type, or nothing for a non-generic type without a single pair, such as a Hashtable.
    private static Type[] GetTypeArgs(Type dictType) => s_typeArgCache.GetOrAdd(dictType, static type =>
    {
        // The interface comes first, since a subclass can have no type parameters of its own, or different ones.
        Type[] maps = Array.FindAll(type.GetInterfaces(), i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>));
        return (maps.Length == 1 ? maps[0] : type).GetGenericArguments();
    });

    // Every key/value is stored inside an entry compound rather than as a top-level compound key. That
    // keeps any key string intact (including "", "$id", "$type") and leaves the outer compound free to
    // carry an $id for reference tracking.
    public EchoObject Serialize(Type? targetType, object value, SerializationContext context)
    {
        EchoObject? reference = CollectionReferences.TryWriteReference(value, context, out int id);
        if (reference != null) return reference;

        var dict = (IDictionary)value;
        Type[] typeArgs = GetTypeArgs(value.GetType());
        Type keyType = typeArgs[0], valueType = typeArgs[1];

        var entries = new List<EchoObject>(dict.Count);
        foreach (DictionaryEntry kvp in dict)
        {
            var entry = EchoObject.NewCompound(2);
            entry.Add("key", Serializer.Serialize(keyType, kvp.Key, context));
            entry.Add("value", Serializer.Serialize(valueType, kvp.Value, context));
            entries.Add(entry);
        }

        var compound = EchoObject.NewCompound();
        compound["entries"] = new EchoObject(entries);

        EchoObject? comparerTag = ComparerSupport.Serialize(dict, keyType, context);
        if (comparerTag != null) compound["$comparer"] = comparerTag;

        return CollectionReferences.WrapCompoundBody(compound, id);
    }

    // For non-generic subclasses, reject legacy plain-object saves that happen to have a list-shaped "entries" field.
    internal static bool TryGetEntries(EchoObject value, bool isGenericTarget, [NotNullWhen(true)] out List<EchoObject>? entries)
    {
        entries = null;
        if (value.TagType != EchoType.Compound || !value.TryGet("entries", out EchoObject? entriesTag) || entriesTag.TagType != EchoType.List)
            return false;
        if (!isGenericTarget && !IsDictionaryEntriesBody(value, entriesTag.List))
            return false;
        entries = entriesTag.List;
        return true;
    }

    private static bool IsDictionaryEntriesBody(EchoObject value, List<EchoObject> entries)
    {
        foreach (string key in value.Tags.Keys)
            if (key is not ("entries" or "$id" or "$type" or "$comparer"))
                return false;
        foreach (EchoObject entry in entries)
            if (entry.TagType != EchoType.Compound || !entry.Contains("key") || !entry.Contains("value"))
                return false;
        return true;
    }

    public object? Deserialize(EchoObject value, Type targetType, SerializationContext context)
    {
        if (CollectionReferences.TryReadReference(value, context, out object? existing))
            return existing;

        TryGetEntries(value, targetType.IsGenericType, out List<EchoObject>? entries);

        // Without entries, the data of a non-generic subclass is its plain fields.
        if (entries == null && !targetType.IsGenericType)
            return CollectionReferences.s_sharedAnyObject.Deserialize(value, targetType, context);

        Type[] typeArgs = GetTypeArgs(targetType);
        Type keyType = typeArgs[0], valueType = typeArgs[1];

        object? comparer = ComparerSupport.Deserialize(value.TagType == EchoType.Compound ? value.Get("$comparer") : null, context);
        IDictionary? dict = (IDictionary?)CollectionReferences.TryCreateCollection(targetType, context, ComparerSupport.CreateCollection, comparer);
        if (dict == null) return null;
        CollectionReferences.Register(value, dict, context);
        if (dict.Count > 0)
            dict.Clear();

        // Current form (and the legacy non-string-key form): an "entries" list of {key,value} compounds.
        if (entries != null)
        {
            foreach (EchoObject entry in entries)
            {
                if (entry.TagType != EchoType.Compound || !entry.TryGet("key", out EchoObject? keyTag) || !entry.TryGet("value", out EchoObject? valueTag))
                    throw new InvalidOperationException("Invalid dictionary entry format");

                object? key = Serializer.Deserialize(keyTag, keyType, context);
                if (key != null)
                    dict[key] = Serializer.Deserialize(valueTag, valueType, context);
            }
            return dict;
        }

        // Legacy string-key form: keys were stored as compound keys. Read them all, skipping only Echo's
        // own metadata (older readers dropped every "$"-prefixed key, losing legitimate user keys).
        foreach (KeyValuePair<string, EchoObject> tag in value.Tags)
        {
            if (tag.Key is "$id" or "$type")
                continue;
            dict[tag.Key] = Serializer.Deserialize(tag.Value, valueType, context);
        }
        return dict;
    }
}
