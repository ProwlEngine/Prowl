// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Prowl.Echo.Formatters;

// Reference tracking and shared subclass helpers for collections, mirroring AnyObjectFormat. Without reference
// tracking a collection shared by two fields deserializes into two copies, and a self-referential collection
// recurses forever on serialize. Uses the same id maps on SerializationContext, so collection and object
// references share one id space.
internal static class CollectionReferences
{
    private static readonly GenerationalCache<Type, Type> s_elementTypeCache = new();
    internal static readonly AnyObjectFormat s_sharedAnyObject = new();

    internal static void ClearCache() => s_elementTypeCache.Clear();

    // Types that may already save their entries another way are left to the other formats.
    internal static bool HasCustomSerialization(Type type) =>
        type.IsAssignableTo(typeof(ISerializable)) ||
        type.IsAssignableTo(typeof(ISerializationCallbackReceiver)) ||
        type.IsDefined(typeof(FixedEchoStructureAttribute), true);

    internal static bool HasGenericInterface(Type type, Type openInterface)
    {
        foreach (Type iface in type.GetInterfaces())
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == openInterface)
                return true;
        return false;
    }

    private static bool HasMultipleCollectionInterfaces(Type type)
    {
        int count = 0;
        foreach (Type iface in type.GetInterfaces())
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(ICollection<>) && ++count > 1)
                return true;
        return false;
    }

    internal static bool IsExactGeneric(Type type, Type openBase) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == openBase;

    internal static Type? FindGenericBase(Type type, Type openBase)
    {
        for (Type? parent = type.BaseType; parent != null; parent = parent.BaseType)
            if (parent.IsGenericType && parent.GetGenericTypeDefinition() == openBase)
                return parent;
        return null;
    }

    internal static bool CanHandleGenericBase(Type type, Type openBase) =>
        IsExactGeneric(type, openBase) ||
        (!HasCustomSerialization(type) &&
         (type.IsGenericType ? type.GetConstructor(Type.EmptyTypes) != null : !HasMultipleCollectionInterfaces(type)) &&
         FindGenericBase(type, openBase) != null);

    private static Type ResolveBase(Type targetType, Type openBase) =>
        IsExactGeneric(targetType, openBase)
            ? targetType
            : FindGenericBase(targetType, openBase)
              ?? throw new InvalidOperationException($"{targetType} does not derive from {openBase}");

    internal static Type GetBaseElementType(Type type, Type openBase) =>
        s_elementTypeCache.GetOrAdd(type, static (t, b) => ResolveBase(t, b).GetGenericArguments()[0], openBase);

    // Uses the ICollection<T> interface first so generic subclasses with extra or reordered type parameters resolve correctly.
    internal static Type GetCollectionElementType(Type type) =>
        s_elementTypeCache.GetOrAdd(type, static t =>
        {
            Type[] cols = Array.FindAll(t.GetInterfaces(), i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICollection<>));
            return (cols.Length == 1 ? cols[0] : t).GetGenericArguments()[0];
        });

    internal static object? TryCreateInstance(Type targetType, SerializationContext context, bool catchErrors = false)
        => TryCreateCollection(targetType, context, static (t, _) => Activator.CreateInstance(t, nonPublic: true), (object?)null, catchErrors);

    internal static object? TryCreateCollection<TArg>(Type targetType, SerializationContext context, Func<Type, TArg, object?> create, TArg arg, bool catchErrors = false)
    {
        try
        {
            return create(targetType, arg) ?? throw new InvalidOperationException($"Failed to create instance of type: {targetType}");
        }
        catch (Exception ex) when (catchErrors || !targetType.IsGenericType)
        {
            // Reads as null like any other object that can't be created, so a collection holding it keeps the rest.
            context.ReportError(SerializationErrorKind.Instance, $"Failed to create instance of type: {targetType}", null, ex);
            return null;
        }
    }

    // Resolves Clear on the built-in base type so a subclass hiding Clear with `new` cannot skip clearing constructor defaults.
    internal static void ClearBase(object instance, Type targetType, Type openBase)
    {
        if (IsExactGeneric(targetType, openBase))
            return;
        Type baseType = ResolveBase(targetType, openBase);
        MethodInfo clearMethod = baseType.GetMethod("Clear", Type.EmptyTypes)
            ?? throw new InvalidOperationException($"Clear method not found on type: {baseType}");
        clearMethod.Invoke(instance, BindingFlags.DoNotWrapExceptions, null, null, null);
    }

    // Populates a built-in generic collection via its base insertion method so non-public element types
    // and shadowed subclass methods work without dynamic dispatch.
    internal static void PopulateBase(object instance, Type targetType, Type openBase, string methodName, List<EchoObject> items, Type elementType, SerializationContext context)
    {
        if (items.Count == 0)
            return;
        Type baseType = ResolveBase(targetType, openBase);
        MethodInfo addMethod = baseType.GetMethod(methodName, [elementType])
            ?? throw new InvalidOperationException($"{methodName} method not found on type: {baseType}");
        PopulateItems(instance, addMethod, items, elementType, context);
    }

    internal static void PopulateItems(object instance, MethodInfo addMethod, List<EchoObject> items, Type elementType, SerializationContext context)
    {
        // MethodInfo.Invoke silently coerces null to default(T) for value types.
        bool rejectNull = elementType.IsValueType && Nullable.GetUnderlyingType(elementType) is null;
        object?[] arg = new object?[1];
        foreach (EchoObject tag in items)
        {
            object? item = Serializer.Deserialize(tag, elementType, context);
            if (item is null && rejectNull)
                throw new InvalidOperationException($"Cannot add null to collection of non-nullable value type: {elementType}");
            arg[0] = item;
            addMethod.Invoke(instance, BindingFlags.DoNotWrapExceptions, null, arg, null);
        }
    }

    internal static bool IsLegacyObjectForDeserializeInto(ISerializationFormat format, Type targetType, EchoObject data)
    {
        if (data.TagType != EchoType.Compound || !HasBody(data))
            return false;
        if (format is DictionaryFormat)
            return !targetType.IsGenericType && !DictionaryFormat.TryGetEntries(data, isGenericTarget: false, out _);
        if (format is QueueFormat)
            return !IsExactGeneric(targetType, typeof(Queue<>)) && !TryGetListItems(data, out _);
        if (format is StackFormat)
            return !IsExactGeneric(targetType, typeof(Stack<>)) && !TryGetListItems(data, out _);
        if (format is ListFormat or HashSetFormat or LinkedListFormat or CollectionFormat)
            return !targetType.IsGenericType && !TryGetListItems(data, out _);
        return false;
    }

    // Serialize: returns the { "$id": N } stub if the value was already written, otherwise registers a
    // fresh id (out) and returns null so the caller serializes the body.
    public static EchoObject? TryWriteReference(object value, SerializationContext ctx, out int id)
    {
        if (ctx.ObjectToId.TryGetValue(value, out id))
        {
            var stub = EchoObject.NewCompound(1);
            stub["$id"] = new EchoObject(EchoType.Int, id);
            return stub;
        }
        id = ctx.NextId++;
        ctx.ObjectToId[value] = id;
        ctx.IdToObject[id] = value;
        return null;
    }

    // Wraps a bare-list body so it can carry an id: { "$id": N, "$values": [...] }.
    public static EchoObject WrapListBody(EchoObject listBody, int id)
    {
        var compound = EchoObject.NewCompound(2);
        compound["$id"] = new EchoObject(EchoType.Int, id);
        compound["$values"] = listBody;
        return compound;
    }

    // Adds an id to a collection whose body is already a compound (arrays, etc.).
    public static EchoObject WrapCompoundBody(EchoObject compoundBody, int id)
    {
        compoundBody["$id"] = new EchoObject(EchoType.Int, id);
        return compoundBody;
    }

    // Deserialize: true if `value` is a bare { "$id": N } reference to an already-created instance.
    public static bool TryReadReference(EchoObject value, SerializationContext ctx, out object? existing)
    {
        existing = null;
        if (value.TagType != EchoType.Compound || !value.TryGet("$id", out EchoObject? idTag))
            return false;
        if (HasBody(value))
            return false;
        return ctx.IdToObject.TryGetValue(idTag.IntValue, out existing);
    }

    // Registers a freshly-created collection under its id before its elements are filled, so a reference
    // to it from inside itself resolves to this same instance.
    public static void Register(EchoObject value, object instance, SerializationContext ctx)
    {
        if (value.TagType == EchoType.Compound && value.TryGet("$id", out EchoObject? idTag))
        {
            ctx.IdToObject[idTag.IntValue] = instance;
            ctx.FullyDefinedIds.Add(idTag.IntValue);
        }
    }

    // Resolves a shared reference, extracts list items (new "$values" wrapper or legacy bare list), or falls
    // back to plain-object deserialization for old saves when allowed. Returns false when `result` is ready.
    public static bool TryReadListOrFallback(EchoObject value, Type targetType, SerializationContext context,
        bool allowPlainObjectFallback, out object? result, [NotNullWhen(true)] out List<EchoObject>? items)
    {
        if (TryReadReference(value, context, out result))
        {
            items = null;
            return false;
        }
        if (TryGetListItems(value, out items))
            return true;
        if (allowPlainObjectFallback)
        {
            result = s_sharedAnyObject.Deserialize(value, targetType, context);
            return false;
        }
        throw new InvalidOperationException($"Expected list data for collection type: {targetType}");
    }

    // Element tags for a list-like collection: the new form nests them under "$values", the old
    // pre-wrapper form is a bare list tag. Returns false when the data is neither (e.g., an old plain-object save).
    public static bool TryGetListItems(EchoObject value, [NotNullWhen(true)] out List<EchoObject>? items)
    {
        if (value.TagType == EchoType.Compound && value.TryGet("$values", out EchoObject? vals) && vals.TagType == EchoType.List)
        {
            items = vals.List;
            return true;
        }
        if (value.TagType == EchoType.List)
        {
            items = value.List;
            return true;
        }
        items = null;
        return false;
    }

    private static bool HasBody(EchoObject compound)
    {
        foreach (KeyValuePair<string, EchoObject> tag in compound.Tags)
            if (tag.Key != "$id" && tag.Key != "$type")
                return true;
        return false;
    }
}
