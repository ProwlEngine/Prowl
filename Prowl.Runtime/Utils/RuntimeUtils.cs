// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

using Prowl.Echo;

using Prowl.Ember;

namespace Prowl.Runtime;

[RequiresUnreferencedCode("These methods use reflection and can't be statically analyzed.")]
public static class RuntimeUtils
{
    // Reflection caches: each is a ReloadCache so it clears itself through the hot reload walk (its entries
    // reference old types). Filled manually because they skip caching failures / compute recursively.
    private static readonly ReloadCache<Type, int> s_executionOrderCache = new();
    // Only successful lookups are stored, so a name that isn't resolvable yet stays resolvable once its
    // assembly finishes loading.
    private static readonly ReloadCache<string, Type> s_resolvedTypeCache = new();

    /// <summary>
    /// Where reflection lookups enumerate assemblies. The editor points this at the live script assemblies,
    /// because after a hot reload both builds are loaded under the same simple name and the domain lists them
    /// in load order, so a name would otherwise always resolve to the outgoing build.
    /// </summary>
    public static Func<IEnumerable<Assembly>> AssemblySource { get; set; }
        = static () => AppDomain.CurrentDomain.GetAssemblies();

    public static bool IsWindows() => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
    public static bool IsLinux() => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
    public static bool IsMac() => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

    public static Type? FindType(string qualifiedTypeName)
    {
        Type? t = Type.GetType(qualifiedTypeName);
        if (t != null)
            return t;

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
            return null;
        }

        // Only successful resolutions are cached; a miss may just mean the assembly isn't loaded yet.
        if (resolved != null)
            s_resolvedTypeCache.Set(assemblyQualifiedName, resolved);

        return resolved;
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
            return asm.GetType(typeName, throwOnError: false, ignoreCase);

        // No assembly qualifier on this portion of the name - search every loaded assembly.
        foreach (Assembly candidate in AssemblySource())
        {
            Type? t = candidate.GetType(typeName, throwOnError: false, ignoreCase);
            if (t != null)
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
