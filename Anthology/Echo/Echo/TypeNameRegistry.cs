// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;

namespace Prowl.Echo;

/// <summary>
/// Manages compact and full type name resolution for serialization.
/// </summary>
public static class TypeNameRegistry
{
    // Generational so a lookup still running against an unloaded assembly when ClearCache runs can't
    // leave its stale result cached.
    private static readonly GenerationalCache<Type, string> s_compactNames = new();
    private static readonly GenerationalCache<string, Type?> s_compactNameLookup = new();
    private static readonly GenerationalCache<Type, string> s_fullNames = new();
    private static readonly GenerationalCache<string, Type?> s_fullNameLookup = new();

    // Predefined compact names for common types
    private static readonly Dictionary<Type, string> s_predefinedCompactNames = new()
    {
        { typeof(int), "i" },
        { typeof(string), "s" },
        { typeof(bool), "b" },
        { typeof(float), "f" },
        { typeof(double), "d" },
        { typeof(long), "l" },
        { typeof(byte), "y" },
        { typeof(sbyte), "Y" },
        { typeof(short), "h" },
        { typeof(ushort), "H" },
        { typeof(uint), "I" },
        { typeof(ulong), "L" },
        { typeof(decimal), "m" },
        { typeof(char), "c" },
        { typeof(DateTime), "dt" },
        { typeof(Guid), "g" },
    };

    private static readonly Dictionary<string, Type> s_predefinedTypeLookup;

    /// <summary>
    /// Optional override consulted before the normal assembly scan when resolving a type name (both the
    /// compact and full forms are passed through it). Return the resolved <see cref="Type"/>, or null to
    /// fall through to the default resolution.
    /// </summary>
    public static Func<string, Type?>? TypeResolver { get; set; }

    /// <summary>
    /// The assemblies Echo searches when it looks a type up by name, by its former name, or by its short name.
    /// Defaults to every assembly in the domain. A host that reloads code can leave superseded builds loaded under
    /// the same names, and should point this at the live ones so a name never resolves to an outgoing type.
    /// </summary>
    public static Func<IEnumerable<Assembly>> AssemblySource { get; set; } = static () => AppDomain.CurrentDomain.GetAssemblies();

    static TypeNameRegistry()
    {
        s_predefinedTypeLookup = s_predefinedCompactNames.ToDictionary(kvp => kvp.Value, kvp => kvp.Key);
    }

    public static void ClearCache()
    {
        s_compactNames.Clear();
        s_compactNameLookup.Clear();
        s_fullNames.Clear();
        s_fullNameLookup.Clear();
    }

    public static string GetCompactTypeName(Type type)
    {
        return s_compactNames.GetOrAdd(type, t =>
        {
            // Check predefined compact names first
            if (s_predefinedCompactNames.TryGetValue(t, out string? predefined))
                return predefined;

            // For enums, record the namespace-qualified name and assembly so two enums with the same
            // short name in different namespaces/assemblies don't collide on resolve.
            if (t.IsEnum)
                return $"e:{t.FullName}, {t.Assembly.GetName().Name}";

            // For arrays, use special notation
            if (t.IsArray)
            {
                Type elementType = t.GetElementType()!;
                string elementName = GetCompactTypeName(elementType);
                return t.GetArrayRank() == 1 ? $"{elementName}[]" : $"{elementName}[{new string(',', t.GetArrayRank() - 1)}]";
            }

            // For generic types, use compact generic notation
            if (t.IsGenericType)
                return GetCompactGenericTypeName(t);

            // Fallback to simple name
            return t.Name;
        });
    }

    public static Type? ResolveCompactTypeName(string name)
    {
        return s_compactNameLookup.GetOrAdd(name, n =>
        {
            // Check predefined types first
            if (s_predefinedTypeLookup.TryGetValue(n, out Type? predefined))
                return predefined;

            // Handle enum notation
            if (n.StartsWith("e:", StringComparison.Ordinal))
                return ResolveEnumType(n[2..]);

            // Handle array notation
            if (n.Contains("[]") || n.Contains("[,"))
                return ResolveArrayType(n);

            // Handle generic notation
            if (n.Contains('<') && n.Contains('>'))
                return ResolveGenericType(n);

            // Engine-provided override (e.g. current script assemblies), then default resolution.
            Type? overridden = TypeResolver?.Invoke(n);
            if (overridden != null) return overridden;

            return ReflectionUtils.FindTypeByName(n);
        });
    }

    public static string GetFullTypeName(Type type)
    {
        return s_fullNames.GetOrAdd(type, t =>
        {
            // Use assembly qualified name for better resolution
            return t.AssemblyQualifiedName ?? t.FullName ?? t.Name;
        });
    }

    public static Type? ResolveFullTypeName(string name)
    {
        return s_fullNameLookup.GetOrAdd(name, n =>
        {
            try
            {
                // Engine-provided override first, so a live/hot-reloaded assembly wins over a stale
                // copy of the same name that is still loaded.
                Type? overridden = TypeResolver?.Invoke(n);
                if (overridden != null) return overridden;

                // Try direct type resolution first
                var type = Type.GetType(n);
                if (type != null) return type;

                // Fallback to reflection utils
                return ReflectionUtils.FindTypeByName(n);
            }
            catch
            {
                return null;
            }
        });
    }

    private static string GetCompactGenericTypeName(Type type)
    {
        Type definition = type.GetGenericTypeDefinition();
        Type[] args = type.GetGenericArguments();
        IEnumerable<string> argNames = args.Select(GetCompactTypeName);

        string baseName = definition.Name;
        // Remove the `1, `2 etc. from generic type names
        int backtickIndex = baseName.IndexOf('`');
        if (backtickIndex > 0)
            baseName = baseName[..backtickIndex];

        return $"{baseName}<{string.Join(",", argNames)}>";
    }

    private static Type? ResolveEnumType(string enumName)
    {
        // New form is assembly-qualified: resolve it honoring the recorded assembly.
        Type? resolved = ReflectionUtils.FindTypeByName(enumName);
        if (resolved != null && resolved.IsEnum)
            return resolved;

        // Fallback for older data that stored only the enum's short name (or when the qualified lookup
        // landed on a non-enum of the same name): first enum in any assembly with this short name.
        int comma = enumName.IndexOf(',');
        string typeName = comma >= 0 ? enumName[..comma].Trim() : enumName;
        int dot = typeName.LastIndexOf('.');
        string simpleName = dot >= 0 ? typeName[(dot + 1)..] : typeName;

        foreach (Assembly asm in AssemblySource())
        {
            Type?[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                // A partially-loadable assembly must not abort the whole search - fall back to the
                // types that did load, the same way ReflectionUtils.FindTypeByName does.
                types = ex.Types;
            }

            foreach (Type? t in types)
            {
                if (t != null && t.IsEnum && t.Name == simpleName)
                    return t;
            }
        }

        return null;
    }

    private static Type? ResolveArrayType(string arrayName)
    {
        try
        {
            // Parse array notation like "i[]" or "s[,]"
            int bracketIndex = arrayName.IndexOf('[');
            if (bracketIndex == -1) return null;

            string elementTypeName = arrayName[..bracketIndex];
            string rankInfo = arrayName[bracketIndex..];

            Type? elementType = ResolveCompactTypeName(elementTypeName);
            if (elementType == null) return null;

            // Count commas to determine rank
            int rank = rankInfo.Count(c => c == ',') + 1;

            return rank == 1 ? elementType.MakeArrayType() : elementType.MakeArrayType(rank);
        }
        catch
        {
            return null;
        }
    }

    private static Type? ResolveGenericType(string genericName)
    {
        try
        {
            // Parse generic notation like "List<i>" or "Dictionary<s,i>"
            int openIndex = genericName.IndexOf('<');
            int closeIndex = genericName.LastIndexOf('>');

            if (openIndex == -1 || closeIndex == -1) return null;

            string baseName = genericName[..openIndex];
            string argsString = genericName[(openIndex + 1)..closeIndex];

            // Split arguments by comma, but respect nested generics
            List<string> argTypeNames = SplitGenericArguments(argsString);
            Type?[] argTypes = argTypeNames.Select(ResolveCompactTypeName).ToArray();

            if (argTypes.Any(t => t == null)) return null;

            // Find the generic type definition
            Type? genericDefinition = FindGenericTypeDefinition(baseName, argTypes.Length);
            if (genericDefinition == null) return null;

            return genericDefinition.MakeGenericType(argTypes!);
        }
        catch
        {
            return null;
        }
    }

    private static List<string> SplitGenericArguments(string argsString)
    {
        var result = new List<string>();
        var currentArg = new System.Text.StringBuilder();
        int depth = 0;

        for (int i = 0; i < argsString.Length; i++)
        {
            char c = argsString[i];

            if (c == '<')
            {
                depth++;
                currentArg.Append(c);
            }
            else if (c == '>')
            {
                depth--;
                currentArg.Append(c);
            }
            else if (c == ',' && depth == 0)
            {
                // Top-level comma - this separates type arguments
                result.Add(currentArg.ToString().Trim());
                currentArg.Clear();
            }
            else
            {
                currentArg.Append(c);
            }
        }

        // Add the last argument
        if (currentArg.Length > 0)
        {
            result.Add(currentArg.ToString().Trim());
        }

        return result;
    }

    private static Type? FindGenericTypeDefinition(string name, int arity)
    {
        string fullName = $"{name}`{arity}";

        return AssemblySource()
            .SelectMany(a => a.GetTypes())
            .FirstOrDefault(t => t.IsGenericTypeDefinition && t.Name == fullName);
    }
}
