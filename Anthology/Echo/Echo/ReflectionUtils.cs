// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Prowl.Echo;

/// <summary>
/// Cached metadata for a serialized field, or a [DataMember] property, that avoids per-call attribute reflection.
/// </summary>
internal readonly struct CachedFieldInfo
{
    private readonly FieldInfo? _field;
    private readonly PropertyInfo? _property;
    // Key this member is (de)serialized under. Equals its name except for a member that shadows a
    // same-named base member, which is qualified so the two don't collide.
    public readonly string SerializedName;
    public readonly Func<object, bool>? SerializeIf;
    public readonly bool HasIgnoreOnNull;
    public readonly string[]? FormerNames;

    public MemberInfo Member => (MemberInfo?)_field ?? _property!;
    public string Name => Member.Name;
    public Type MemberType => _field?.FieldType ?? _property!.PropertyType;
    public bool IsInitOnly => _field?.IsInitOnly ?? false;
    public int MetadataToken => Member.MetadataToken;

    public object? GetValue(object target) => _field != null ? _field.GetValue(target) : _property!.GetValue(target);

    public void SetValue(object target, object? value)
    {
        if (_field != null) _field.SetValue(target, value);
        else _property!.SetValue(target, value);
    }

    public CachedFieldInfo(FieldInfo field, string serializedName, Type ownerType) : this((MemberInfo)field, serializedName, ownerType)
    {
        _field = field;
    }

    public CachedFieldInfo(PropertyInfo property, string serializedName, Type ownerType) : this((MemberInfo)property, serializedName, ownerType)
    {
        _property = property;
    }

    private CachedFieldInfo(MemberInfo member, string serializedName, Type ownerType)
    {
        _field = null;
        _property = null;
        SerializedName = serializedName;

        SerializeIfAttribute? serializeIf = member.GetCustomAttribute<SerializeIfAttribute>();
        SerializeIf = serializeIf == null ? null : BuildSerializeIf(ownerType, serializeIf.ConditionMemberName);

        HasIgnoreOnNull = member.IsDefined(typeof(IgnoreOnNullAttribute), false);

        IEnumerable<FormerlySerializedAsAttribute> formerAttrs = member.GetCustomAttributes<FormerlySerializedAsAttribute>();
        string[]? names = null;
        // Avoid LINQ allocation in the common case (no former names)
        foreach (FormerlySerializedAsAttribute attr in formerAttrs)
        {
            names ??= CollectFormerNames(formerAttrs);
            break;
        }
        FormerNames = names;
    }

    private static Func<object, bool> BuildSerializeIf(Type type, string conditionMemberName)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        Func<object, bool>? read = null;
        PropertyInfo? property = type.GetProperty(conditionMemberName, Flags);
        FieldInfo? field = type.GetField(conditionMemberName, Flags);
        MethodInfo? method = type.GetMethod(conditionMemberName, Flags, null, Type.EmptyTypes, null);
        if (property != null && property.PropertyType == typeof(bool) && property.CanRead)
            read = instance => (bool)property.GetValue(instance)!;
        else if (field != null && field.FieldType == typeof(bool))
            read = instance => (bool)field.GetValue(instance)!;
        else if (method != null && method.ReturnType == typeof(bool))
            read = instance => (bool)method.Invoke(instance, null)!;

        if (read == null)
        {
            return _ =>
            {
                Serializer.Logger.Warning($"SerializeIf condition member '{conditionMemberName}' not found or does not return bool on type '{type.FullName}'");
                return true;
            };
        }

        return instance =>
        {
            try
            {
                return read(instance);
            }
            catch (Exception ex)
            {
                Serializer.Logger.Error($"Failed to evaluate SerializeIf condition '{conditionMemberName}'", ex);
                return true;
            }
        };
    }

    private static string[] CollectFormerNames(IEnumerable<FormerlySerializedAsAttribute> attrs)
    {
        var list = new List<string>();
        foreach (FormerlySerializedAsAttribute attr in attrs)
            list.Add(attr.OldName);
        return list.ToArray();
    }
}

/// <summary>One member Echo writes for an object, under the key it writes it with.</summary>
public readonly struct SerializedMember
{
    private readonly CachedFieldInfo _info;

    internal SerializedMember(CachedFieldInfo info) => _info = info;

    /// <summary>The key the member is written under.</summary>
    public string Key => _info.SerializedName;
    public Type Type => _info.MemberType;
    public MemberInfo Member => _info.Member;
    public object? GetValue(object target) => _info.GetValue(target);
    public void SetValue(object target, object? value) => _info.SetValue(target, value);
}

[RequiresUnreferencedCode("These methods use reflection and can't be statically analyzed.")]
public static class ReflectionUtils
{
    // Cache for type lookups.
    private static readonly GenerationalCache<string, Type?> s_typeCache = new();
    // Cache for serializable fields (with pre-computed attribute data).
    private static readonly GenerationalCache<RuntimeTypeHandle, CachedFieldInfo[]> s_serializableFieldsCache = new();

    internal static void ClearCache()
    {
        s_typeCache.Clear();
        s_serializableFieldsCache.Clear();
    }

    internal static Type? FindTypeByName(string qualifiedTypeName)
    {
        return s_typeCache.GetOrAdd(qualifiedTypeName, typeName =>
        {
            // First try direct type lookup (works for types in the default AssemblyLoadContext)
            Type? t = Type.GetType(typeName);
            if (t != null)
                return t;

            // Strip assembly qualifier to get just the namespace-qualified type name.
            // Assembly-qualified names look like "Namespace.Type, AssemblyName, Version=..."
            // asm.GetType() needs just "Namespace.Type" to search within a specific assembly.
            string typeNameOnly = typeName;
            string? assemblyName = null;
            int commaIdx = typeName.IndexOf(',');
            if (commaIdx >= 0)
            {
                typeNameOnly = typeName.Substring(0, commaIdx).Trim();

                int nextComma = typeName.IndexOf(',', commaIdx + 1);
                assemblyName = (nextComma >= 0
                    ? typeName.Substring(commaIdx + 1, nextComma - commaIdx - 1)
                    : typeName.Substring(commaIdx + 1)).Trim();
            }

            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();

            // Search the assembly the name records before any loose simple-name match, so a short name that
            // also exists in another assembly binds to the right one. Matched on simple name only, since an
            // assembly can keep its name while its version or load context changes.
            if (!string.IsNullOrEmpty(assemblyName))
            {
                foreach (Assembly asm in assemblies)
                {
                    if (!string.Equals(asm.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    t = asm.GetType(typeNameOnly);
                    if (t == null)
                    {
                        Type?[] declared;
                        try { declared = asm.GetTypes(); }
                        catch (ReflectionTypeLoadException ex) { declared = ex.Types; }
                        t = declared.FirstOrDefault(type => type != null && type.Name.Equals(typeNameOnly, StringComparison.OrdinalIgnoreCase));
                    }
                    if (t != null)
                        return t;
                }
            }

            foreach (Assembly asm in assemblies)
            {
                // Try full name lookup (handles non-assembly-qualified names)
                t = asm.GetType(typeName);
                if (t != null)
                    return t;

                // Try with stripped assembly qualifier (finds types in custom AssemblyLoadContexts
                // where the assembly-qualified lookup fails)
                if (typeNameOnly != typeName)
                {
                    t = asm.GetType(typeNameOnly);
                    if (t != null)
                        return t;
                }

                // Try name-only lookup (case insensitive) while ignoring load failures
                Type[] types;
                try
                {
                    types = asm.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    types = ex.Types.Where(type => type != null).Cast<Type>().ToArray();
                }

                t = types.FirstOrDefault(type => type.Name.Equals(typeNameOnly, StringComparison.OrdinalIgnoreCase));
                if (t != null)
                    return t;
            }

            // Former-name fallback: the serialized type may have been renamed. Look for a loaded type
            // carrying [FormerlySerializedAs(oldName)] whose old name matches the (now-missing) requested
            // name - either the old namespace-qualified name or the old short name.
            return FindTypeByFormerName(typeNameOnly);
        });
    }

    private static Type? FindTypeByFormerName(string typeNameOnly)
    {
        string shortName = typeNameOnly;
        int dot = typeNameOnly.LastIndexOf('.');
        if (dot >= 0) shortName = typeNameOnly[(dot + 1)..];

        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(type => type != null).Cast<Type>().ToArray(); }

            foreach (Type type in types)
            {
                foreach (FormerlySerializedAsAttribute attr in type.GetCustomAttributes<FormerlySerializedAsAttribute>(false))
                {
                    if (attr.OldName == typeNameOnly || attr.OldName == shortName)
                        return type;
                }
            }
        }
        return null;
    }

    /// <summary>The members Echo writes for <paramref name="target"/>, in the order it writes them. Empty for an <see cref="ISerializable"/>.</summary>
    public static SerializedMember[] GetSerializedMembers(object target)
    {
        if (target is ISerializable) return [];
        CachedFieldInfo[] fields = target.GetSerializableFields();
        var members = new SerializedMember[fields.Length];
        for (int i = 0; i < fields.Length; i++)
            members[i] = new SerializedMember(fields[i]);
        return members;
    }

    internal static CachedFieldInfo[] GetSerializableFields(this object target)
    {
        Type targetType = target.GetType();
        return s_serializableFieldsCache.GetOrAdd(targetType.TypeHandle, static (_, type) => CollectSerializableFields(type), targetType);
    }

    /// <summary>Collects the members Echo serializes for a type, most derived first, with their cached attribute data.</summary>
    private static CachedFieldInfo[] CollectSerializableFields(Type targetType)
    {
        const BindingFlags Flags = BindingFlags.Public |
                                 BindingFlags.NonPublic |
                                 BindingFlags.Instance |
                                 BindingFlags.DeclaredOnly;

        // Walk up the inheritance hierarchy to collect members from all base types, most derived first.
        List<MemberInfo> members = [];
        Type? currentType = targetType;
        while (currentType != null && currentType != typeof(object))
        {
            foreach (FieldInfo field in currentType.GetFields(Flags))
                if (IsFieldSerializable(field))
                    members.Add(field);

            foreach (PropertyInfo property in currentType.GetProperties(Flags))
                if (IsPropertySerializable(property))
                    members.Add(property);

            currentType = currentType.BaseType;
        }

        // The base most member of a shadowed name keeps the plain name, so adding a shadowing member in
        // a subclass leaves existing data with the member that wrote it. Any other one is qualified by
        // its declaring type so both survive instead of colliding on one key.
        HashSet<string> seenNames = [];
        var fields = new CachedFieldInfo[members.Count];
        for (int i = members.Count - 1; i >= 0; i--)
        {
            MemberInfo member = members[i];
            string serializedName = seenNames.Add(member.Name)
                ? member.Name
                : $"{member.Name}@{member.DeclaringType!.FullName}";
            fields[i] = member is FieldInfo field
                ? new CachedFieldInfo(field, serializedName, targetType)
                : new CachedFieldInfo((PropertyInfo)member, serializedName, targetType);
        }

        return fields;
    }

    // Properties only serialize when opted in with [DataMember], so a type can keep its storage private
    // and still persist under the names it had when those members were plain fields.
    private static bool IsPropertySerializable(PropertyInfo property)
    {
        return property.GetCustomAttribute<System.Runtime.Serialization.DataMemberAttribute>() != null
            && property.CanRead
            && property.CanWrite
            && property.GetIndexParameters().Length == 0;
    }

    private static bool IsFieldSerializable(FieldInfo field)
    {
        // Check if field should be serialized
        bool shouldSerialize = field.IsPublic ||
                               field.GetCustomAttribute<SerializeFieldAttribute>() != null ||
                               field.GetCustomAttribute<System.Runtime.Serialization.DataMemberAttribute>() != null;
        if (!shouldSerialize)
            return false;
        // Check if field should be ignored
        bool shouldIgnore = field.GetCustomAttribute<SerializeIgnoreAttribute>() != null ||
                            field.GetCustomAttribute<NonSerializedAttribute>() != null;
        if (shouldIgnore)
            return false;
        return true;
    }
}
