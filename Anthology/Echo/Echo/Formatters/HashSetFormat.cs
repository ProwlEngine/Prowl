// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace Prowl.Echo.Formatters;

internal sealed class HashSetFormat : ISerializationFormat
{
    public bool CanHandle(Type type) => CollectionReferences.CanHandleGenericBase(type, typeof(HashSet<>));

    public EchoObject Serialize(Type? targetType, object value, SerializationContext context)
    {
        EchoObject? reference = CollectionReferences.TryWriteReference(value, context, out int id);
        if (reference != null) return reference;

        Type elementType = CollectionReferences.GetBaseElementType(targetType!, typeof(HashSet<>));

        var hashSet = (IEnumerable)value;
        List<EchoObject> tags = [];
        foreach (object? item in hashSet)
            tags.Add(Serializer.Serialize(elementType, item, context));

        EchoObject body = CollectionReferences.WrapListBody(new EchoObject(tags), id);
        EchoObject? comparerTag = ComparerSupport.Serialize(value, elementType, context);
        if (comparerTag != null) body["$comparer"] = comparerTag;
        return body;
    }

    [DynamicDependency("Clear", typeof(HashSet<>))]
    public object? Deserialize(EchoObject value, Type targetType, SerializationContext context)
    {
        if (!CollectionReferences.TryReadListOrFallback(value, targetType, context, !targetType.IsGenericType, out object? existing, out List<EchoObject>? items))
            return existing;

        Type elementType = CollectionReferences.GetBaseElementType(targetType, typeof(HashSet<>));
        EchoObject? comparerTag = value.TagType == EchoType.Compound ? value.Get("$comparer") : null;
        object? comparer = ComparerSupport.Deserialize(comparerTag, context);
        object? created = CollectionReferences.TryCreateCollection(targetType, context, ComparerSupport.CreateCollection, comparer);
        if (created == null) return null;
        CollectionReferences.Register(value, created, context);
        CollectionReferences.ClearBase(created, targetType, typeof(HashSet<>));
        dynamic hashSet = created;

        foreach (EchoObject tag in items)
        {
            object? item = Serializer.Deserialize(tag, elementType, context);
            hashSet.Add((dynamic?)item);
        }
        return hashSet;
    }
}
