// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Globalization;
using System.Reflection;

namespace Prowl.Echo.Formatters;

public sealed class AnyObjectFormat : ISerializationFormat
{
    private static readonly GenerationalCache<Type, ConstructorInfo?> s_optionalConstructors = new();

    internal static void ClearCache() => s_optionalConstructors.Clear();

    public bool CanHandle(Type type) => true; // Fallback format for any object

    public EchoObject Serialize(Type? targetType, object value, SerializationContext context)
    {
        Type actualType = value.GetType();
        int? id = null;

        // Handle reference tracking for non-value types
        if (!actualType.IsValueType)
        {
            if (context.ObjectToId.TryGetValue(value, out int existingId))
            {
                var stub = EchoObject.NewCompound(1);
                stub["$id"] = new(existingId);
                return stub;
            }

            id = context.NextId++;
            context.ObjectToId[value] = id.Value;
            context.IdToObject[id.Value] = value;
        }

        // A throw from here on must not escape: this object's $id is already handed out, so dropping its
        // definition would leave every other reference to it pointing at an empty placeholder.
        if (value is ISerializationCallbackReceiver callback)
        {
            try { callback.OnBeforeSerialize(); }
            catch (Exception ex) { context.ReportError(SerializationErrorKind.Callback, $"OnBeforeSerialize threw on {actualType.FullName}", value, ex); }
        }

        CachedFieldInfo[]? fields = value is ISerializable ? null : value.GetSerializableFields();

        // Room for every field plus $id and $type.
        EchoObject compound = fields == null ? EchoObject.NewCompound() : EchoObject.NewCompound(fields.Length + 2);

        // Serialize the object's data
        if (value is ISerializable serializable)
        {
            try { serializable.Serialize(ref compound, context); }
            catch (Exception ex) { context.ReportError(SerializationErrorKind.Custom, $"Serialize threw on {actualType.FullName}, keeping what it wrote", value, ex); }
        }
        else
        {
            foreach (CachedFieldInfo cachedField in fields!)
            {
                try
                {
                    if (!ShouldSerialize(cachedField, value, context))
                        continue;

                    object? propValue = cachedField.GetValue(value);
                    if (propValue == null)
                    {
                        // Use cached IgnoreOnNull flag
                        if (cachedField.HasIgnoreOnNull)
                            continue;
                        compound.AddUnique(cachedField.SerializedName, new(EchoType.Null, null));
                    }
                    else
                    {
                        // Serialize with field type as target to enable polymorphism detection
                        EchoObject tag = Serializer.Serialize(cachedField.MemberType, propValue, context);
                        compound.AddUnique(cachedField.SerializedName, tag);
                    }
                }
                catch (Exception ex)
                {
                    context.ReportError(SerializationErrorKind.Field, $"Failed to serialize field {cachedField.Name}", value, ex);
                    // We don't want to stop the serialization process because of a single field, so we just skip it and continue
                }
            }
        }

        // Add reference ID if needed
        if (id.HasValue)
        {
            // Field names can never be "$id", but an ISerializable may have written one.
            if (fields != null)
                compound.AddUnique("$id", new(id.Value));
            else
                compound["$id"] = new(id.Value);
        }

        // NOTE: Type information is now handled by the centralized Serializer class
        // We don't add $type here - the Serializer will wrap this with type info if needed

        return compound;
    }

    public object? Deserialize(EchoObject value, Type targetType, SerializationContext context)
    {
        // Handle primitive values that might come through (for backward compatibility)
        if (value.TagType != EchoType.Compound)
        {
            return DeserializePrimitiveValue(value, targetType, context);
        }

        // Reference handling for non-value types. A serialized reference is written as only { "$id": N }
        // (optionally $type-wrapped); a definition carries real field data. This lets a reference that
        // arrives BEFORE its definition (a forward reference) be resolved to a placeholder now and
        // back-patched when the definition shows up, so every reference ends up on one populated instance.
        EchoObject? id = null;
        bool hasId = !targetType.IsValueType && value.TryGet("$id", value.Count - 1, out id);
        int idValue = hasId ? id!.IntValue : 0;
        bool carriesBody = HasBody(value);

        object result;

        if (hasId && context.IdToObject.TryGetValue(idValue, out object? existing))
        {
            // We already have an instance for this id - a definition seen earlier, or a placeholder we
            // created from an earlier forward reference.
            if (!carriesBody)
                return existing; // a plain reference use - hand back the shared instance

            // A body for an id we already have: back-patch the placeholder. A second full definition for
            // the same id is malformed data.
            if (!context.FullyDefinedIds.Add(idValue))
                throw new InvalidOperationException(
                    $"Echo: encountered a second definition for $id {idValue}. A reference id may be defined at most once.");

            result = existing; // populate the existing instance in place
        }
        else
        {
            // The target type is now passed in correctly by the centralized system
            // We don't need to extract $type here - it's already been handled
            Type objectType = targetType;

            if (objectType.IsInterface || objectType.IsAbstract)
            {
                context.ReportError(SerializationErrorKind.Instance, $"Cannot deserialize to interface or abstract type: {objectType.FullName}.", null, null);
                return null;
            }

            // Create the object instance
            try
            {
                result = CreateInstance(objectType);
            }
            catch (MissingMethodException ex)
            {
                context.ReportError(SerializationErrorKind.Instance, $"No parameterless constructor found for type: {objectType.FullName}.", null, ex);
                return null;
            }
            catch (Exception ex)
            {
                context.ReportError(SerializationErrorKind.Instance, $"Failed to create instance of type: {objectType.FullName}.", null, ex);
                return null;
            }

            // Register before deserializing fields so cyclic/forward references resolve to this instance.
            if (hasId)
            {
                context.IdToObject[idValue] = result;
                if (carriesBody)
                    context.FullyDefinedIds.Add(idValue);
                else
                    // Forward-reference stub: return an empty placeholder now; its definition (which carries
                    // the body) will populate this same instance when it is reached later.
                    return result;
            }
        }

        DeserializeBody(value, result, context);
        return result;
    }

    private static object CreateInstance(Type type)
    {
        if (s_optionalConstructors.GetOrAdd(type, FindOptionalConstructor) is not { } constructor)
            return Activator.CreateInstance(type, nonPublic: true)!;

        object?[] defaults = Array.ConvertAll(constructor.GetParameters(), p => p.DefaultValue);
        return constructor.Invoke(BindingFlags.DoNotWrapExceptions, null, defaults, null);
    }

    // The public constructor callable without arguments, for a type with no parameterless one.
    private static ConstructorInfo? FindOptionalConstructor(Type type)
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        if (type.IsValueType || type.GetConstructor(Any, null, Type.EmptyTypes, null) != null) return null;
        return Array.Find(type.GetConstructors(), c => Array.TrueForAll(c.GetParameters(), p => p.HasDefaultValue));
    }

    /// <summary>
    /// True when <paramref name="value"/> carries field data (a definition) rather than being a bare
    /// reference stub of only <c>$id</c> (and an optional <c>$type</c> wrapper).
    /// </summary>
    private static bool HasBody(EchoObject value)
    {
        foreach (KeyValuePair<string, EchoObject> tag in value.Tags)
            if (tag.Key != "$id" && tag.Key != "$type")
                return true;
        return false;
    }

    /// <summary>Deserialize a compound's fields into an already-created instance.</summary>
    private static void DeserializeBody(EchoObject value, object result, SerializationContext context)
    {
        if (result is ISerializable serializable)
        {
            try { serializable.Deserialize(value, context); }
            catch (Exception ex) { context.ReportError(SerializationErrorKind.Custom, $"Deserialize threw on {result.GetType().FullName}, keeping what it loaded", result, ex); }
        }
        else
        {
            CachedFieldInfo[] fields = result.GetSerializableFields();
            for (int i = 0; i < fields.Length; i++)
            {
                CachedFieldInfo cachedField = fields[i];
                if (!TryGetFieldValue(value, cachedField, i, out EchoObject? fieldValue))
                    continue;

                try
                {
                    // Let the centralized deserializer handle type resolution for fields
                    object? deserializedValue = Serializer.Deserialize(fieldValue, cachedField.MemberType, context);

                    if (cachedField.IsInitOnly)
                        Serializer.Logger.Warning($"Setting readonly field '{cachedField.Name}' in type '{result.GetType().FullName}'.");

                    cachedField.SetValue(result, deserializedValue);
                }
                catch (Exception ex)
                {
                    context.ReportError(SerializationErrorKind.Field, $"Failed to deserialize field {cachedField.Name}", result, ex);
                    // We don't want to stop the deserialization process because of a single field, so we just skip it and continue
                }
            }
        }

        InvokeAfterDeserialize(result, context);
    }

    private static void InvokeAfterDeserialize(object target, SerializationContext context)
    {
        // The root sees the graph with every deferred back-patch already applied.
        if (context.IsOutermostDeserialize)
            context.RunDeferredActions();

        if (target is ISerializationCallbackReceiver callback)
        {
            try { callback.OnAfterDeserialize(); }
            catch (Exception ex) { context.ReportError(SerializationErrorKind.Callback, $"OnAfterDeserialize threw on {target.GetType().FullName}", target, ex); }
        }
    }

    /// <summary>
    /// Deserialize EchoObject data INTO an existing object instance, overwriting its
    /// serializable fields without creating a new instance. Internal state (non-serialized
    /// fields, caches, GPU resources, etc.) is preserved.
    /// </summary>
    public static void DeserializeInto(EchoObject value, object target, SerializationContext context)
    {
        if (value.TagType != EchoType.Compound) return;

        Type objectType = target.GetType();

        // Anything in the data that points back at its root resolves to the target, not to a new copy.
        if (!objectType.IsValueType && value.TryGet("$id", out EchoObject? id))
        {
            context.IdToObject[id!.IntValue] = target;
            context.FullyDefinedIds.Add(id.IntValue);
        }

        if (target is ISerializable serializable)
        {
            try { serializable.Deserialize(value, context); }
            catch (Exception ex) { context.ReportError(SerializationErrorKind.Custom, $"Deserialize threw on {objectType.FullName}, keeping what it loaded", target, ex); }
        }
        else
        {
            CachedFieldInfo[] fields = target.GetSerializableFields();
            for (int i = 0; i < fields.Length; i++)
            {
                CachedFieldInfo cachedField = fields[i];
                if (!TryGetFieldValue(value, cachedField, i, out EchoObject? fieldValue))
                    continue;

                try
                {
                    object? deserializedValue = Serializer.Deserialize(fieldValue, cachedField.MemberType, context);
                    cachedField.SetValue(target, deserializedValue);
                }
                catch (Exception ex)
                {
                    context.ReportError(SerializationErrorKind.Field, $"Failed to deserialize field {cachedField.Name} into existing instance", target, ex);
                }
            }
        }

        InvokeAfterDeserialize(target, context);
    }

    private static object? DeserializePrimitiveValue(EchoObject value, Type targetType, SerializationContext context)
    {
        // Handle primitive values that might be passed directly
        // This provides backward compatibility and handles edge cases
        try
        {
            return value.TagType switch
            {
                EchoType.Null => null,
                EchoType.Byte => Convert.ChangeType(value.ByteValue, targetType, CultureInfo.InvariantCulture),
                EchoType.SByte => Convert.ChangeType(value.SByteValue, targetType, CultureInfo.InvariantCulture),
                EchoType.Short => Convert.ChangeType(value.ShortValue, targetType, CultureInfo.InvariantCulture),
                EchoType.UShort => Convert.ChangeType(value.UShortValue, targetType, CultureInfo.InvariantCulture),
                EchoType.Int => Convert.ChangeType(value.IntValue, targetType, CultureInfo.InvariantCulture),
                EchoType.UInt => Convert.ChangeType(value.UIntValue, targetType, CultureInfo.InvariantCulture),
                EchoType.Long => Convert.ChangeType(value.LongValue, targetType, CultureInfo.InvariantCulture),
                EchoType.ULong => Convert.ChangeType(value.ULongValue, targetType, CultureInfo.InvariantCulture),
                EchoType.Float => Convert.ChangeType(value.FloatValue, targetType, CultureInfo.InvariantCulture),
                EchoType.Double => Convert.ChangeType(value.DoubleValue, targetType, CultureInfo.InvariantCulture),
                EchoType.Decimal => Convert.ChangeType(value.DecimalValue, targetType, CultureInfo.InvariantCulture),
                EchoType.Bool => Convert.ChangeType(value.BoolValue, targetType, CultureInfo.InvariantCulture),
                EchoType.String => Convert.ChangeType(value.StringValue, targetType, CultureInfo.InvariantCulture),
                EchoType.ByteArray => targetType == typeof(byte[]) ? value.ByteArrayValue :
                                     throw new InvalidCastException($"Cannot convert byte array to {targetType}"),
                _ => throw new NotSupportedException($"Cannot deserialize {value.TagType} as {targetType}")
            };
        }
        catch (Exception ex)
        {
            context.ReportError(SerializationErrorKind.Conversion, $"Failed to deserialize primitive value of type {value.TagType} to {targetType}", null, ex);
            return null;
        }
    }

    /// <summary>Whether a field's SerializeIf condition lets it be written. A condition that throws is reported, and the field is written.</summary>
    private static bool ShouldSerialize(CachedFieldInfo field, object owner, SerializationContext context)
    {
        if (field.SerializeIf == null) return true;
        try { return field.SerializeIf(owner); }
        catch (Exception ex)
        {
            context.ReportError(SerializationErrorKind.Field, $"Failed to evaluate the SerializeIf condition of field {field.Name}", owner, ex);
            return true;
        }
    }

    private static bool TryGetFieldValue(EchoObject compound, CachedFieldInfo cachedField, int fieldIndex, out EchoObject? value)
    {
        string fieldName = cachedField.SerializedName;

        if (compound.TryGet(fieldName, fieldIndex, out value))
            return true;

        // Case-insensitive fallback
        foreach (string key in compound.GetNames())
        {
            if (string.Equals(key, fieldName, StringComparison.OrdinalIgnoreCase))
            {
                value = compound[key];
                return true;
            }
        }

        // Check former names (using cached attribute data)
        if (cachedField.FormerNames != null)
        {
            foreach (string formerName in cachedField.FormerNames)
            {
                if (compound.TryGet(formerName, out value))
                    return true;

                // Case-insensitive check for former names
                foreach (string key in compound.GetNames())
                {
                    if (string.Equals(key, formerName, StringComparison.OrdinalIgnoreCase))
                    {
                        value = compound[key];
                        return true;
                    }
                }
            }
        }

        value = null;
        return false;
    }
}
