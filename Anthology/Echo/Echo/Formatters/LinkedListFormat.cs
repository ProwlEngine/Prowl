// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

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
    public object? Deserialize(EchoObject value, Type targetType, SerializationContext context)
    {
        if (!CollectionReferences.TryReadListOrFallback(value, targetType, context, !targetType.IsGenericType, out object? existing, out List<EchoObject>? items))
            return existing;

        Type elementType = CollectionReferences.GetBaseElementType(targetType, typeof(LinkedList<>));
        object? linkedList = CollectionReferences.TryCreateInstance(targetType, context);
        if (linkedList == null) return null;
        CollectionReferences.Register(value, linkedList, context);
        CollectionReferences.ClearBase(linkedList, targetType, typeof(LinkedList<>));

        // Use reflection to get the AddLast method to avoid ambiguity with null values
        MethodInfo addLastMethod = targetType.GetMethod(nameof(LinkedList<>.AddLast), new[] { elementType })
            ?? throw new InvalidOperationException($"AddLast method not found on type: {targetType}");

        foreach (EchoObject tag in items)
        {
            object? item = Serializer.Deserialize(tag, elementType, context);
            addLastMethod.Invoke(linkedList, new[] { item });
        }

        return linkedList;
    }
}
