// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace Prowl.Echo.Formatters;

internal sealed class StackFormat : ISerializationFormat
{
    public bool CanHandle(Type type) => CollectionReferences.CanHandleGenericBase(type, typeof(Stack<>));

    public EchoObject Serialize(Type? targetType, object value, SerializationContext context)
    {
        EchoObject? reference = CollectionReferences.TryWriteReference(value, context, out int id);
        if (reference != null) return reference;

        Type elementType = CollectionReferences.GetBaseElementType(targetType!, typeof(Stack<>));
        var stack = (IEnumerable)value;
        List<EchoObject> tags = [];

        // Convert stack to array to preserve order
        object[] array = stack.Cast<object>().ToArray();
        // Serialize in reverse order so we can maintain order when deserializing
        for (int i = array.Length - 1; i >= 0; i--)
        {
            tags.Add(Serializer.Serialize(elementType, array[i], context));
        }

        return CollectionReferences.WrapListBody(new EchoObject(tags), id);
    }

    [DynamicDependency("Clear", typeof(Stack<>))]
    public object? Deserialize(EchoObject value, Type targetType, SerializationContext context)
    {
        // Legacy saves store Stack subclasses as plain objects; Stack<T> does not implement ICollection<T>.
        bool isSubclass = !CollectionReferences.IsExactGeneric(targetType, typeof(Stack<>));
        if (!CollectionReferences.TryReadListOrFallback(value, targetType, context, isSubclass, out object? existing, out List<EchoObject>? items))
            return existing;

        Type elementType = CollectionReferences.GetBaseElementType(targetType, typeof(Stack<>));
        object? created = CollectionReferences.TryCreateInstance(targetType, context, catchErrors: isSubclass);
        if (created == null) return null;
        CollectionReferences.Register(value, created, context);
        CollectionReferences.ClearBase(created, targetType, typeof(Stack<>));
        dynamic stack = created;

        // Process elements in order - they were serialized in reverse,
        // so this will maintain proper order
        foreach (EchoObject tag in items)
        {
            object? item = Serializer.Deserialize(tag, elementType, context);
            stack.Push((dynamic?)item);
        }

        return stack;
    }
}
