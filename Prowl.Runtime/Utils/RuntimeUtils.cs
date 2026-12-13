// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

using Prowl.Echo;

using Prowl.Ember;

namespace Prowl.Runtime;

[RequiresUnreferencedCode("These methods use reflection and can't be statically analyzed.")]
public static class RuntimeUtils
{
    // Reflection caches: each is a ReloadCache so it clears itself through the hot reload walk (its entries
    // reference old types). Filled manually because they skip caching failures / compute recursively.
    private static readonly ReloadCache<Type, int> s_executionOrderCache = new();
    private static readonly ReloadCache<string, Type> s_resolvedTypeCache = new();

    // Names that failed to resolve, so a name that never will (an asset whose class was deleted, read in a draw
    // loop) costs a lookup here rather than a search of every loaded assembly. A miss may only mean the assembly
    // isn't loaded yet, so this empties whenever any assembly loads, when the assembly source changes, through
    // the hot reload walk, and when the editor makes a new script build live (InvalidateTypeCaches).
    private static readonly ReloadCache<string, bool> s_unresolvedTypeCache = new();

    // Moves on whenever the misses are cleared, so a lookup that was already running when an assembly loaded
    // doesn't record a miss the load may have answered.
    private static int s_unresolvedGeneration;

    // Moves on whenever every cached lookup is dropped, so a lookup that was already running when a new build
    // went live doesn't store the outgoing build's type after the clear.
    private static int s_resolvedGeneration;

    static RuntimeUtils()
    {
        AppDomain.CurrentDomain.AssemblyLoad += static (_, _) => ClearUnresolvedTypes();
    }

    /// <summary>Forgets every name that failed to resolve, so each is looked up again on its next use.</summary>
    private static void ClearUnresolvedTypes()
    {
        Interlocked.Increment(ref s_unresolvedGeneration);
        s_unresolvedTypeCache.Reset();
    }

    /// <summary>
    /// Forgets every cached name lookup, hits and misses both. The editor calls this when a new script build
    /// becomes live: lookups made between the build loading and going live searched the outgoing build, so a hit
    /// may hold an outgoing type and a miss may be a type only the new build has.
    /// </summary>
    internal static void InvalidateTypeCaches()
    {
        Interlocked.Increment(ref s_resolvedGeneration);
        s_resolvedTypeCache.Reset();
        ClearUnresolvedTypes();
    }

    /// <summary>
    /// Where reflection lookups enumerate assemblies. The editor points this at the live script assemblies,
    /// because after a hot reload both builds are loaded under the same simple name and the domain lists them
    /// in load order, so a name would otherwise always resolve to the outgoing build.
    /// </summary>
    public static Func<IEnumerable<Assembly>> AssemblySource
    {
        get => s_assemblySource;
        set
        {
            s_assemblySource = value;
            ClearUnresolvedTypes(); // names it couldn't find may be in the new source
        }
    }

    private static Func<IEnumerable<Assembly>> s_assemblySource = static () => AppDomain.CurrentDomain.GetAssemblies();

    public static Type? FindType(string qualifiedTypeName)
    {
        Type? t = Type.GetType(qualifiedTypeName);
        if (t != null)
            return t;

        // The first comma of a generic or array name sits inside its brackets, so splitting there mangles it and
        // every scan below misses. Bind each part against the live assemblies instead, as ResolveType does.
        int bracket = qualifiedTypeName.IndexOf('[');
        if (bracket >= 0 && bracket < qualifiedTypeName.IndexOf(','))
        {
            try { return Type.GetType(qualifiedTypeName, ResolveLoadedAssembly, ResolveTypeInAssembly, throwOnError: false); }
            catch (Exception ex) when (ex is FileLoadException or BadImageFormatException or ArgumentException or TypeLoadException) { return null; }
        }

        // Strip assembly qualifier to get just the namespace-qualified type name.
        // Assembly-qualified names look like "Namespace.Type, AssemblyName, Version=..."
        // asm.GetType() needs just "Namespace.Type" to search within a specific assembly.
        string typeNameOnly = qualifiedTypeName;
        string? assemblyName = null;
        int commaIdx = qualifiedTypeName.IndexOf(',');
        if (commaIdx >= 0)
        {
            typeNameOnly = qualifiedTypeName.Substring(0, commaIdx).Trim();

            int nextComma = qualifiedTypeName.IndexOf(',', commaIdx + 1);
            assemblyName = (nextComma >= 0
                ? qualifiedTypeName.Substring(commaIdx + 1, nextComma - commaIdx - 1)
                : qualifiedTypeName.Substring(commaIdx + 1)).Trim();
        }

        // Search the assembly the name records before any loose simple-name match, so a short name that
        // also exists in another assembly (a user script "World" vs Jitter2.World) binds to the right one.
        // Assembly matched on simple name only, since a script assembly keeps its name across hot reloads.
        if (!string.IsNullOrEmpty(assemblyName))
        {
            foreach (Assembly asm in AssemblySource())
            {
                if (!string.Equals(asm.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase))
                    continue;

                t = asm.GetType(typeNameOnly)
                    ?? GetLoadableTypes(asm).FirstOrDefault(t => t.Name.Equals(typeNameOnly, StringComparison.OrdinalIgnoreCase));
                if (t != null)
                    return t;
            }

            t = FindMovedType(assemblyName, typeNameOnly, ignoreCase: false);
            if (t != null)
                return t;
        }

        foreach (Assembly asm in AssemblySource())
        {
            t = asm.GetType(qualifiedTypeName);
            if (t != null)
                return t;

            // Try with stripped assembly qualifier
            if (typeNameOnly != qualifiedTypeName)
            {
                t = asm.GetType(typeNameOnly);
                if (t != null)
                    return t;
            }

            // If not found, try to find by name without namespace
            t = GetLoadableTypes(asm).FirstOrDefault(t => t.Name.Equals(typeNameOnly, StringComparison.OrdinalIgnoreCase));
            if (t != null)
                return t;
        }
        return null;
    }

    /// <summary>Returns an assembly's loadable types, tolerating partially-loadable assemblies.</summary>
    public static IEnumerable<Type> GetLoadableTypes(Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null)!; }
        catch { return Array.Empty<Type>(); }
    }

    /// <summary>
    /// Resolves a type from an assembly-qualified name across ALL loaded assembly load contexts,
    /// including the collectible context user scripts are loaded into. <see cref="Type.GetType(string)"/>
    /// can only bind names into the default context by CLR rule, so it returns null for any type
    /// declared in a user assembly - which is why persisted type names (asset entries, and anything
    /// else round-tripped through <see cref="Type.AssemblyQualifiedName"/>) need this instead.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="FindType"/>, this honors the assembly recorded in the name and never falls
    /// back to a loose simple-name match, so it cannot return the wrong type when two assemblies
    /// declare types that share a name. Assemblies are matched on simple name only: a script assembly
    /// keeps its name but gets a fresh version and load context on every hot-reload, so matching full
    /// identity would miss it. Returns null rather than throwing for malformed or unloadable names.
    /// </remarks>
    public static Type? ResolveType(string assemblyQualifiedName)
    {
        if (string.IsNullOrWhiteSpace(assemblyQualifiedName))
            return null;

        if (s_resolvedTypeCache.TryGetValue(assemblyQualifiedName, out Type? cached))
            return cached;
        if (s_unresolvedTypeCache.TryGetValue(assemblyQualifiedName, out _))
            return null;

        int generation = Volatile.Read(ref s_unresolvedGeneration);
        int resolvedGeneration = Volatile.Read(ref s_resolvedGeneration);
        Type? resolved;
        try
        {
            // Fast path: already resolvable in the default context.
            resolved = Type.GetType(assemblyQualifiedName, throwOnError: false);

            // Slow path: bind against every loaded assembly. The resolver overload is applied
            // recursively to generic arguments and array element types, so it also handles names
            // like List<UserType> whose inner assembly qualifier is a collectible-context one.
            resolved ??= Type.GetType(assemblyQualifiedName, ResolveLoadedAssembly, ResolveTypeInAssembly, throwOnError: false);
        }
        catch (Exception ex) when (ex is FileLoadException or BadImageFormatException or ArgumentException or TypeLoadException)
        {
            // A malformed or unloadable name persisted in the asset database must not tear down the
            // caller - these getters run inside editor draw loops. Treat it as simply unresolved.
            RecordUnresolved(assemblyQualifiedName, generation);
            return null;
        }

        // A type renamed since the name was saved answers to its old name through [FormerlySerializedAs].
        resolved ??= ResolveFormerName(assemblyQualifiedName);

        if (resolved != null)
        {
            s_resolvedTypeCache.Set(assemblyQualifiedName, resolved);

            // Cleared since the lookup began: it may have searched the outgoing build, so it must not stay stored.
            if (Volatile.Read(ref s_resolvedGeneration) != resolvedGeneration)
                s_resolvedTypeCache.Reset();
        }
        else
            RecordUnresolved(assemblyQualifiedName, generation);

        return resolved;
    }

    /// <summary>Remembers a name that failed to resolve, unless the misses were cleared while it was being looked up.</summary>
    private static void RecordUnresolved(string assemblyQualifiedName, int generation)
    {
        s_unresolvedTypeCache.Set(assemblyQualifiedName, true);

        // Cleared since the lookup began: what it missed may have just loaded, so it must not stay recorded.
        if (Volatile.Read(ref s_unresolvedGeneration) != generation)
            s_unresolvedTypeCache.Reset();
    }

    /// <summary>
    /// Finds the type that declares <c>[FormerlySerializedAs]</c> with the name's type, in the assembly the name
    /// records. Only plain type names are matched, not generic, array or nested ones, and only inside that
    /// assembly, so a rename can't bind to a type somewhere else.
    /// </summary>
    private static Type? ResolveFormerName(string assemblyQualifiedName)
    {
        int comma = assemblyQualifiedName.IndexOf(',');
        if (comma < 0) return null;

        string typeName = assemblyQualifiedName[..comma].Trim();
        if (typeName.IndexOfAny(['[', '`', '+', '*', '&']) >= 0) return null;

        AssemblyName assemblyName;
        try { assemblyName = new AssemblyName(assemblyQualifiedName[(comma + 1)..].Trim()); }
        catch (Exception ex) when (ex is ArgumentException or FileLoadException) { return null; }

        if (ResolveLoadedAssembly(assemblyName) is not { } assembly) return null;

        int dot = typeName.LastIndexOf('.');
        string shortName = dot >= 0 ? typeName[(dot + 1)..] : typeName;
        foreach (Type candidate in GetLoadableTypes(assembly))
        {
            foreach (FormerlySerializedAsAttribute former in candidate.GetCustomAttributes<FormerlySerializedAsAttribute>(inherit: false))
                if (former.OldName == typeName || former.OldName == shortName)
                    return candidate;
        }
        return null;
    }

    private static Assembly? ResolveLoadedAssembly(AssemblyName name)
    {
        foreach (Assembly asm in AssemblySource())
            if (string.Equals(asm.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase))
                return asm;

        return null;
    }

    private static Type? ResolveTypeInAssembly(Assembly? asm, string typeName, bool ignoreCase)
    {
        if (asm != null)
            return asm.GetType(typeName, throwOnError: false, ignoreCase) ?? FindMovedType(asm.GetName().Name, typeName, ignoreCase);

        // No assembly qualifier on this portion of the name - search every loaded assembly.
        foreach (Assembly candidate in AssemblySource())
        {
            Type? t = candidate.GetType(typeName, throwOnError: false, ignoreCase);
            if (t != null)
                return t;
        }

        return null;
    }

    private static Type? FindMovedType(string? from, string typeName, bool ignoreCase)
    {
        foreach (Assembly candidate in AssemblySource())
        {
            Type? t = candidate.GetType(typeName, throwOnError: false, ignoreCase);
            if (t?.GetCustomAttribute<MovedFromAttribute>()?.Assembly.Equals(from, StringComparison.OrdinalIgnoreCase) == true)
                return t;
        }

        return null;
    }

    public static FieldInfo[] GetSerializableFields(this object target)
    {
        FieldInfo[] fields = [.. GetAllFields(target.GetType())];
        // Only allow Publics or ones with SerializeField
        fields = [.. fields.Where(field => (field.IsPublic || field.GetCustomAttribute<SerializeFieldAttribute>() != null) && field.GetCustomAttribute<SerializeIgnoreAttribute>() == null)];
        // Remove Public NonSerialized fields
        fields = [.. fields.Where(field => !field.IsPublic || field.GetCustomAttribute<NonSerializedAttribute>() == null)];
        return fields;
    }

    public static IEnumerable<FieldInfo> GetAllFields(Type? t)
    {
        if (t == null)
            return [];

        BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                             BindingFlags.Instance | BindingFlags.DeclaredOnly;

        return t.GetFields(flags).Concat(GetAllFields(t.BaseType));
    }

    public static object? GetValue(this MemberInfo member, object? target)
    {
        if (member is PropertyInfo prop)
            return prop.GetValue(target);
        else if (member is FieldInfo field)
            return field.GetValue(target);
        else
            return null;
    }

    public static void SetValue(this MemberInfo member, object? target, object? value)
    {
        if (member is PropertyInfo prop)
            prop.SetValue(target, value);
        else if (member is FieldInfo field)
            field.SetValue(target, value);
    }

    public static List<Type> FindTypesImplementing(Type propertyType, bool ignoreGenerics = false)
    {
        List<Type> types = [];
        foreach (Assembly asm in AssemblySource())
        {
            foreach (Type type in GetLoadableTypes(asm))
            {
                if (!propertyType.IsAssignableFrom(type) || type.IsAbstract || type.IsInterface)
                    continue;

                if (ignoreGenerics && type.IsGenericType)
                    continue;

                types.Add(type);
            }
        }
        return types;
    }

    public static bool HasAttribute<T>(this MemberInfo member) where T : Attribute => member.GetCustomAttributes(typeof(T), true).Length > 0;
    public static IEnumerable<T> GetAttributes<T>(this MemberInfo member) where T : Attribute => member.GetCustomAttributes(typeof(T), true).Cast<T>();

    /// <summary>
    /// The component's [ExecutionOrder], or zero when it has none. The absence of the attribute is cached too:
    /// most types do not carry one, and leaving that uncached meant a reflection lookup every single call.
    /// </summary>
    internal static int GetExecutionOrder(Component a)
    {
        Type type = a.GetType();
        if (s_executionOrderCache.TryGetValue(type, out int order))
            return order;

        order = type.GetCustomAttribute<ExecutionOrderAttribute>()?.Order ?? 0;
        s_executionOrderCache.Set(type, order);
        return order;
    }

    /// <summary>
    /// Whether <paramref name="type"/> overrides the public virtual <paramref name="method"/> declared on
    /// <paramref name="baseType"/>. Used to detect which optional Component callbacks a component implements.
    /// </summary>
    internal static bool OverridesVirtual(Type type, string method, Type baseType)
    {
        MethodInfo? mi = type.GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .FirstOrDefault(m => m.Name == method && m.GetBaseDefinition().DeclaringType == baseType);
        return mi != null && mi.DeclaringType != baseType;
    }
}
