// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace Prowl.Echo.Formatters;

internal sealed class ListFormat : ISerializationFormat
{
    public bool CanHandle(Type type) => CollectionReferences.CanHandleGenericBase(type, typeof(List<>));

    public EchoObject Serialize(Type? targetType, object value, SerializationContext context)
    {
        EchoObject? reference = CollectionReferences.TryWriteReference(value, context, out int id);
        if (reference != null) return reference;

        Type elementType = CollectionReferences.GetBaseElementType(targetType!, typeof(List<>));
        IList list = value as IList ?? throw new InvalidOperationException("Expected IList type");

        List<EchoObject>? tags = PrimitiveCollections.TryWrite(list, elementType);
        if (tags == null)
        {
            tags = [with(list.Count)];
            for (int i = 0; i < list.Count; i++)
                tags.Add(Serializer.Serialize(elementType, list[i], context));
        }
        return CollectionReferences.WrapListBody(new EchoObject(tags), id);
    }

    [DynamicDependency("Clear", typeof(List<>))]
    public object? Deserialize(EchoObject value, Type targetType, SerializationContext context)
    {
        if (!CollectionReferences.TryReadListOrFallback(value, targetType, context, !targetType.IsGenericType, out object? existing, out List<EchoObject>? items))
            return existing;

        Type elementType = CollectionReferences.GetBaseElementType(targetType, typeof(List<>));
        IList? list = (IList?)CollectionReferences.TryCreateInstance(targetType, context);
        if (list == null) return null;
        CollectionReferences.Register(value, list, context);
        CollectionReferences.ClearBase(list, targetType, typeof(List<>));

        if (!PrimitiveCollections.TryReadList(list, items, elementType, context))
        {
            foreach (EchoObject tag in items)
                list.Add(Serializer.Deserialize(tag, elementType, context));
        }
        return list;
    }
}
