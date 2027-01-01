// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace Prowl.Echo.Formatters;

internal sealed class LinkedListFormat : ISerializationFormat
{
    public bool CanHandle(Type type) => CollectionReferences.CanHandleGenericBase(type, typeof(LinkedList<>));

    public EchoObject Serialize(Type? targetType, object value, SerializationContext context)
    {
        EchoObject? reference = CollectionReferences.TryWriteReference(value, context, out int id);
        if (reference != null) return reference;

        Type elementType = CollectionReferences.GetBaseElementType(targetType!, typeof(LinkedList<>));
        var linkedList = (IEnumerable)value;
        List<EchoObject> tags = [];

        foreach (object? item in linkedList)
        {
            tags.Add(Serializer.Serialize(elementType, item, context));
        }

        return CollectionReferences.WrapListBody(new EchoObject(tags), id);
    }

    [DynamicDependency("Clear", typeof(LinkedList<>))]
    [DynamicDependency("AddLast", typeof(LinkedList<>))]
    public object? Deserialize(EchoObject value, Type targetType, SerializationContext context)
    {
        if (!CollectionReferences.TryReadListOrFallback(value, targetType, context, !targetType.IsGenericType, out object? existing, out List<EchoObject>? items))
            return existing;

        Type elementType = CollectionReferences.GetBaseElementType(targetType, typeof(LinkedList<>));
        object? linkedList = CollectionReferences.TryCreateInstance(targetType, context);
        if (linkedList == null) return null;
        CollectionReferences.Register(value, linkedList, context);
        CollectionReferences.ClearBase(linkedList, targetType, typeof(LinkedList<>));
        CollectionReferences.PopulateBase(linkedList, targetType, typeof(LinkedList<>), nameof(LinkedList<>.AddLast), items, elementType, context);
        return linkedList;
    }
}
