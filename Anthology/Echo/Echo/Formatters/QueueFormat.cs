// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace Prowl.Echo.Formatters;

internal sealed class QueueFormat : ISerializationFormat
{
    public bool CanHandle(Type type) => CollectionReferences.CanHandleGenericBase(type, typeof(Queue<>));

    public EchoObject Serialize(Type? targetType, object value, SerializationContext context)
    {
        EchoObject? reference = CollectionReferences.TryWriteReference(value, context, out int id);
        if (reference != null) return reference;

        Type elementType = CollectionReferences.GetBaseElementType(targetType!, typeof(Queue<>));
        IEnumerable queue = value as IEnumerable ?? throw new InvalidOperationException("Expected Queue type");

        List<EchoObject> tags = [];
        foreach (object? item in queue)
            tags.Add(Serializer.Serialize(elementType, item, context));

        return CollectionReferences.WrapListBody(new EchoObject(tags), id);
    }

    [DynamicDependency("Clear", typeof(Queue<>))]
    public object? Deserialize(EchoObject value, Type targetType, SerializationContext context)
    {
        // Legacy saves store Queue subclasses as plain objects; Queue<T> does not implement ICollection<T>.
        bool isSubclass = !CollectionReferences.IsExactGeneric(targetType, typeof(Queue<>));
        if (!CollectionReferences.TryReadListOrFallback(value, targetType, context, isSubclass, out object? existing, out List<EchoObject>? items))
            return existing;

        Type elementType = CollectionReferences.GetBaseElementType(targetType, typeof(Queue<>));

        object? created = CollectionReferences.TryCreateInstance(targetType, context, catchErrors: isSubclass);
        if (created == null) return null;
        CollectionReferences.Register(value, created, context);
        CollectionReferences.ClearBase(created, targetType, typeof(Queue<>));
        dynamic queue = created;

        foreach (EchoObject tag in items)
        {
            object? item = Serializer.Deserialize(tag, elementType, context);
            queue.Enqueue((dynamic?)item);
        }

        return queue;
    }
}
