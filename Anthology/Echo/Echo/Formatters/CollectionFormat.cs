// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Prowl.Echo.Formatters;

internal sealed class CollectionFormat : ISerializationFormat
{
    public bool CanHandle(Type type)
    {
        if (!typeof(IEnumerable).IsAssignableFrom(type) || typeof(IDictionary).IsAssignableFrom(type))
            return false;

        Type[] cols = Array.FindAll(type.GetInterfaces(), i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICollection<>));
        if (cols.Length == 0)
            return false;

        if (type.IsGenericType)
            return !CollectionReferences.HasCustomSerialization(type) || CanBuildFromItems(type);

        return cols.Length == 1 && InheritsItems(type);
    }

    private static bool CanBuildFromItems(Type type) =>
        type.GetConstructor(Type.EmptyTypes) != null ||
        FindItemListConstructor(type, typeof(List<>).MakeGenericType(CollectionReferences.GetCollectionElementType(type))) != null;

    // Only built-in mutable collection bases are taken when non-generic, leaving ReadOnlyCollection and user types alone.
    private static bool InheritsItems(Type type)
    {
        if (CollectionReferences.HasCustomSerialization(type))
            return false;

        Type? root = null;
        for (Type? parent = type.BaseType; parent != null; parent = parent.BaseType)
            if (parent.IsGenericType && CollectionReferences.HasGenericInterface(parent, typeof(ICollection<>)))
                root = parent.GetGenericTypeDefinition();
        return root == typeof(Collection<>) || root == typeof(SortedSet<>);
    }

    public EchoObject Serialize(Type? targetType, object value, SerializationContext context)
    {
        EchoObject? reference = CollectionReferences.TryWriteReference(value, context, out int id);
        if (reference != null) return reference;

        Type elementType = CollectionReferences.GetCollectionElementType(targetType!);
        var enumerable = (IEnumerable)value;
        List<EchoObject> tags = [];
        foreach (object? item in enumerable)
            tags.Add(Serializer.Serialize(elementType, item, context));
        return CollectionReferences.WrapListBody(new EchoObject(tags), id);
    }

    [DynamicDependency("Clear", typeof(ICollection<>))]
    [DynamicDependency("Clear", typeof(SortedSet<>))]
    [DynamicDependency("Add", typeof(ICollection<>))]
    public object? Deserialize(EchoObject value, Type targetType, SerializationContext context)
    {
        if (!CollectionReferences.TryReadListOrFallback(value, targetType, context, !targetType.IsGenericType, out object? existing, out List<EchoObject>? itemTags))
            return existing;

        Type elementType = CollectionReferences.GetCollectionElementType(targetType);

        // Accept non-public parameterless ctors only for non-generic subclasses (generic ImmutableList<T> has an internal one whose Add discards items).
        BindingFlags ctorFlags = BindingFlags.Instance | BindingFlags.Public | (targetType.IsGenericType ? BindingFlags.Default : BindingFlags.NonPublic);
        if (targetType.GetConstructor(ctorFlags, null, Type.EmptyTypes, null) != null)
        {
            object? created = CollectionReferences.TryCreateInstance(targetType, context);
            if (created == null) return null;
            CollectionReferences.Register(value, created, context);
            Type? icoll = FindCollectionInterface(targetType, elementType);
            ClearIfNonEmpty(created, targetType, icoll);
            if (itemTags.Count > 0)
            {
                MethodInfo addMethod = icoll?.GetMethod(nameof(ICollection<>.Add), [elementType])
                    ?? throw new InvalidOperationException($"Add method not found on type: {targetType}");
                CollectionReferences.PopulateItems(created, addMethod, itemTags, elementType, context);
            }
            return created;
        }

        // Resolve the list-taking ctor before deserializing items so uncreatable subclasses don't pollute context ids or run item callbacks.
        Type listType = typeof(List<>).MakeGenericType(elementType);
        ConstructorInfo? listCtor = FindItemListConstructor(targetType, listType);
        if (listCtor == null)
            return CollectionReferences.TryCreateCollection(targetType, context,
                static (t, _) => throw new InvalidOperationException($"No usable constructor to build {t} from its items"), (object?)null);

        IList items = Activator.CreateInstance(listType) as IList
            ?? throw new InvalidOperationException($"Failed to create list for {elementType}");
        foreach (EchoObject tag in itemTags)
            items.Add(Serializer.Deserialize(tag, elementType, context));

        object? built = CollectionReferences.TryCreateCollection(targetType, context,
            static (_, state) => state.Ctor.Invoke([state.Items]), (Ctor: listCtor, Items: items));
        if (built == null) return null;
        CollectionReferences.Register(value, built, context);
        return built;
    }

    private static void ClearIfNonEmpty(object collection, Type targetType, Type? icoll)
    {
        bool hasItems = false;
        foreach (object? _ in (IEnumerable)collection) { hasItems = true; break; }
        if (!hasItems)
            return;

        if (collection is IList list)
        {
            list.Clear();
            return;
        }

        MethodInfo clearMethod = icoll?.GetMethod(nameof(ICollection<>.Clear), Type.EmptyTypes)
            ?? throw new InvalidOperationException($"Clear method not found on type: {targetType}");
        clearMethod.Invoke(collection, BindingFlags.DoNotWrapExceptions, null, null, null);
    }

    private static Type? FindCollectionInterface(Type targetType, Type elementType) =>
        Array.Find(targetType.GetInterfaces(),
            i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICollection<>) && i.GetGenericArguments()[0] == elementType);

    private static ConstructorInfo? FindItemListConstructor(Type targetType, Type listType)
    {
        foreach (ConstructorInfo ctor in targetType.GetConstructors())
        {
            ParameterInfo[] ps = ctor.GetParameters();
            if (ps.Length == 1 && ps[0].ParameterType.IsAssignableFrom(listType))
                return ctor;
        }
        return null;
    }
}
