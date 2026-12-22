// This file is part of the Prowl Game Engine
// Ported from s&box's hotload code (https://github.com/Facepunch/sbox-public, engine/Sandbox.Hotload), used under its MIT license.
// Copyright (c) 2025 Facepunch Studios Ltd. See THIRD-PARTY-NOTICES.md in the project root.

using System;
using System.Collections.Generic;
using System.Reflection;

namespace Prowl.Ember;

public enum TypeResolutionKind
{
    /// <summary>The type carries over as itself.</summary>
    Unchanged,

    /// <summary>The type has a counterpart in a replacement assembly. <c>Target</c> is it.</summary>
    Substituted,

    /// <summary>The type no longer exists. References to its instances become null.</summary>
    Removed,
}

public readonly record struct TypeResolution(TypeResolutionKind Kind, Type? Target)
{
    public bool IsUnchanged => Kind == TypeResolutionKind.Unchanged;
    public bool IsSubstituted => Kind == TypeResolutionKind.Substituted;
    public bool IsRemoved => Kind == TypeResolutionKind.Removed;

    internal static TypeResolution Unchanged(Type type) => new(TypeResolutionKind.Unchanged, type);
    internal static TypeResolution Substituted(Type type) => new(TypeResolutionKind.Substituted, type);
    internal static readonly TypeResolution s_removed = new(TypeResolutionKind.Removed, null);
}

/// <summary>
/// What a previous side type becomes after the reload. The tri state answer is deliberate: a null target on
/// its own cannot distinguish "deleted" from "we failed to match it", and callers need to tell those apart.
/// </summary>
public sealed class TypeMap
{
    private const BindingFlags AnyNested = BindingFlags.Public | BindingFlags.NonPublic;

    private readonly AssemblyMap _assemblies;
    private readonly SyntheticIndexes _indexes;
    private readonly ReportBuilder _report;
    private readonly Func<Type, Assembly, Type?>? _renamedTypes;
    private readonly Dictionary<Type, TypeResolution> _cache = [];
    private readonly HashSet<Type> _resolving = [];

    private MemberMap _members = null!;

    internal TypeMap(AssemblyMap assemblies, SyntheticIndexes indexes, ReportBuilder report,
        Func<Type, Assembly, Type?>? renamedTypes = null)
    {
        _assemblies = assemblies;
        _indexes = indexes;
        _report = report;
        _renamedTypes = renamedTypes;
    }

    internal void UseMembers(MemberMap members) => _members = members;

    public bool IsSubstituted(Type type) => Resolve(type).IsSubstituted;

    /// <summary>The resolved type, or null when it was removed. Prefer <see cref="Resolve"/> where it matters.</summary>
    public Type? Target(Type type) => Resolve(type).Target;

    public TypeResolution Resolve(Type type)
    {
        if (_cache.TryGetValue(type, out TypeResolution cached)) return cached;

        // A type whose resolution depends on its own resolution. Answering "unchanged" would be silently wrong
        // for a replaced type, so the answer is only assumed where it cannot be wrong, and reported otherwise.
        if (!_resolving.Add(type)) return ReenteredResolution(type);

        try
        {
            TypeResolution resolution = ResolveUncached(type);
            _cache[type] = resolution;
            return resolution;
        }
        finally
        {
            _resolving.Remove(type);
        }
    }

    private TypeResolution ReenteredResolution(Type type)
    {
        if (!_assemblies.IsSubstituted(type.Assembly))
            return TypeResolution.Unchanged(type);

        _report.Report(ReloadCode.ResolutionCycle, ReloadSeverity.Error,
            "Resolving this type requires resolving itself, so it cannot be matched. Treated as removed.",
            type.FullName ?? type.Name);

        return TypeResolution.s_removed;
    }

    private TypeResolution ResolveUncached(Type type)
    {
        if (type.IsArray) return ResolveArray(type);
        if (type.IsByRef) return ResolveWrapped(type, static t => t.MakeByRefType());
        if (type.IsPointer) return ResolveWrapped(type, static t => t.MakePointerType());
        if (type.IsConstructedGenericType) return ResolveConstructedGeneric(type);

        AssemblyResolution assembly = _assemblies.Resolve(type.Assembly);

        return assembly.Kind switch
        {
            AssemblyResolutionKind.Removed => Removed(type),
            AssemblyResolutionKind.Substituted => Substitute(type, assembly.Target!),
            _ => Validate(type) ? TypeResolution.Unchanged(type) : TypeResolution.s_removed,
        };
    }

    private TypeResolution Removed(Type type)
    {
        _report.Report(ReloadCode.TypeRemoved, ReloadSeverity.Info,
            "Type no longer exists. References to its instances become null.", type.FullName ?? type.Name);
        return TypeResolution.s_removed;
    }

    private TypeResolution ResolveArray(Type type)
    {
        TypeResolution element = Resolve(type.GetElementType()!);
        if (element.IsRemoved) return TypeResolution.s_removed;
        if (element.IsUnchanged) return TypeResolution.Unchanged(type);

        int rank = type.GetArrayRank();
        return TypeResolution.Substituted(rank == 1 ? element.Target!.MakeArrayType() : element.Target!.MakeArrayType(rank));
    }

    private TypeResolution ResolveWrapped(Type type, Func<Type, Type> wrap)
    {
        TypeResolution element = Resolve(type.GetElementType()!);
        if (element.IsRemoved) return TypeResolution.s_removed;
        return element.IsUnchanged ? TypeResolution.Unchanged(type) : TypeResolution.Substituted(wrap(element.Target!));
    }

    private TypeResolution ResolveConstructedGeneric(Type type)
    {
        TypeResolution definition = Resolve(type.GetGenericTypeDefinition());
        if (definition.IsRemoved) return TypeResolution.s_removed;

        Type[] arguments = type.GetGenericArguments();
        bool changed = definition.IsSubstituted;

        for (int i = 0; i < arguments.Length; i++)
        {
            TypeResolution argument = Resolve(arguments[i]);
            if (argument.IsRemoved) return TypeResolution.s_removed;

            changed |= argument.IsSubstituted;
            arguments[i] = argument.Target!;
        }

        return changed
            ? TypeResolution.Substituted(definition.Target!.MakeGenericType(arguments))
            : TypeResolution.Unchanged(type);
    }

    private TypeResolution Substitute(Type type, Assembly target)
    {
        if (SyntheticName.TryParse(type.Name, out SyntheticName name))
            return SubstituteSynthetic(type, target, name);

        if (type.FullName == null)
            return SubstituteUnnamed(type);

        Type? candidate = target.GetType(type.FullName) ?? FindRenamed(type, target);
        if (candidate == null) return Removed(type);

        return Validate(candidate) ? TypeResolution.Substituted(candidate) : TypeResolution.s_removed;
    }

    /// <summary>
    /// The type a vanished name became: a nested type keeps its own name inside a renamed declaring type, and
    /// anything else is left to the <see cref="ReloadOptions.RenamedTypes"/> resolver.
    /// </summary>
    private Type? FindRenamed(Type type, Assembly target)
    {
        // A declaring type kept under its name already had its nested types looked up by full name, so only a
        // renamed one can hold this type under its own name.
        if (type.DeclaringType != null
            && Resolve(type.DeclaringType).Target is { } newDeclaring
            && newDeclaring.FullName != type.DeclaringType.FullName
            && newDeclaring.GetNestedType(type.Name, AnyNested) is { } nested)
            return nested;

        if (_renamedTypes == null) return null;

        Type? renamed;
        try
        {
            renamed = _renamedTypes(type, target);
        }
        catch (Exception ex)
        {
            _report.Report(ReloadCode.RenamedTypesThrew, ReloadSeverity.Warning,
                $"The renamed type resolver threw ({ex.GetType().Name}: {ex.Message}), so the type is treated as removed.",
                type.FullName ?? type.Name);
            return null;
        }

        if (renamed == null) return null;
        if (renamed.Assembly != target)
        {
            _report.Report(ReloadCode.TypeSubstitutionRejected, ReloadSeverity.Warning,
                $"The renamed type resolver returned {renamed.FullName}, which is not in the replacement assembly {target.GetName().Name}.",
                type.FullName ?? type.Name);
            return null;
        }

        // A type the previous build already had under this name is that type's successor, not a rename of this
        // one. Taking it would merge two unrelated types' instances into one.
        if (renamed.FullName != null && type.Assembly.GetType(renamed.FullName) != null)
        {
            _report.Report(ReloadCode.TypeSubstitutionRejected, ReloadSeverity.Warning,
                $"The renamed type resolver returned {renamed.FullName}, which the previous build already had under that name.",
                type.FullName ?? type.Name);
            return null;
        }

        _report.Report(ReloadCode.TypeRenamed, ReloadSeverity.Info,
            $"Renamed to {renamed.FullName}.", type.FullName ?? type.Name);
        return renamed;
    }

    private TypeResolution SubstituteSynthetic(Type type, Assembly target, in SyntheticName name)
    {
        return name.Kind switch
        {
            SyntheticKind.LambdaDisplayClass or SyntheticKind.StateMachine => SubstituteNested(type, name),
            SyntheticKind.AnonymousType => SubstituteAnonymous(type, target),
            SyntheticKind.ReadOnlyList or SyntheticKind.InlineArray => type.FullName is { } fullName && target.GetType(fullName) is { } found
                                ? TypeResolution.Substituted(found)
                                : TypeResolution.s_removed,
            _ => TypeResolution.s_removed,// Other synthetic kinds are not structurally matched, so they cannot be carried over.
        };
    }

    // A display class or state machine is matched by the ordinal of the method it was declared inside, which
    // is stable across an edit in a way its own name is not.
    private TypeResolution SubstituteNested(Type type, in SyntheticName name)
    {
        Type? declaring = type.DeclaringType;
        if (declaring == null) return TypeResolution.s_removed;

        TypeResolution newDeclaring = Resolve(declaring);
        if (newDeclaring.Target is not { } target) return TypeResolution.s_removed;

        if (name.Ordinal < 0 && name.SubOrdinal < 0)
        {
            Type? byName = target.GetNestedType(type.Name, AnyNested);
            return byName == null ? TypeResolution.s_removed : TypeResolution.Substituted(byName);
        }

        SyntheticIndex previousIndex = _indexes.For(declaring.Assembly);
        MethodBase? scope = previousIndex.FindScopeMethod(declaring, null, name.Ordinal);

        if (scope == null)
        {
            _report.Report(ReloadCode.ScopeMethodUnmatched, ReloadSeverity.Warning,
                $"No method with lambda scope ordinal {name.Ordinal} was found, so its {name.Kind} cannot be matched.",
                declaring.FullName);
            return TypeResolution.s_removed;
        }

        if (_members.ResolveMethod(scope) is not { } newScope) return TypeResolution.s_removed;

        SyntheticIndex currentIndex = _indexes.For(target.Assembly);
        var key = new SyntheticTypeKey(
            target.FullName ?? target.Name, name.Kind, name.Suffix,
            currentIndex.ScopeOrdinalOf(newScope), name.SubOrdinal);

        if (currentIndex.TryGetType(key, out Type? matched))
            return TypeResolution.Substituted(matched);

        _report.Report(ReloadCode.SyntheticTypeUnmatched, ReloadSeverity.Warning,
            $"No counterpart for this {name.Kind}. Anything it held is dropped.", type.FullName ?? type.Name);
        return TypeResolution.s_removed;
    }

    private TypeResolution SubstituteAnonymous(Type type, Assembly target)
    {
        if (!type.IsGenericTypeDefinition) return TypeResolution.Unchanged(type);

        string[]? properties = AnonymousPropertyNames(type);
        if (properties == null) return TypeResolution.s_removed;

        Type? matched = _indexes.For(target).FindAnonymous(properties);
        if (matched != null) return TypeResolution.Substituted(matched);

        _report.Report(ReloadCode.AnonymousTypeUnmatched, ReloadSeverity.Warning,
            $"No anonymous type with properties {{ {string.Join(", ", properties)} }} exists after the reload.", null);
        return TypeResolution.s_removed;
    }

    private static string[]? AnonymousPropertyNames(Type type)
    {
        Type[] parameters = type.GetGenericArguments();
        if (parameters.Length == 0) return null;

        string[] names = new string[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            string name = parameters[i].Name;
            const string Suffix = ">j__TPar";
            if (name.Length <= Suffix.Length + 1 || name[0] != '<' || !name.EndsWith(Suffix, StringComparison.Ordinal))
                return null;

            names[i] = name[1..^Suffix.Length];
        }
        return names;
    }

    // Generic parameters and some nested types have no full name, so they are located through their owner.
    private TypeResolution SubstituteUnnamed(Type type)
    {
        if (type.DeclaringType == null) return TypeResolution.s_removed;

        if (type.IsGenericMethodParameter)
        {
            MethodBase? method = _members.ResolveMethod(type.DeclaringMethod!);
            Type[]? arguments = method?.GetGenericArguments();
            return arguments != null && type.GenericParameterPosition < arguments.Length
                ? TypeResolution.Substituted(arguments[type.GenericParameterPosition])
                : TypeResolution.s_removed;
        }

        TypeResolution declaring = Resolve(type.DeclaringType);
        if (declaring.Target is not { } target) return TypeResolution.s_removed;

        if (type.IsGenericTypeParameter)
        {
            Type[] arguments = target.GetGenericArguments();
            return type.GenericParameterPosition < arguments.Length
                ? TypeResolution.Substituted(arguments[type.GenericParameterPosition])
                : TypeResolution.s_removed;
        }

        Type? nested = target.GetNestedType(type.Name, AnyNested);
        return nested == null ? TypeResolution.s_removed : TypeResolution.Substituted(nested);
    }

    /// <summary>
    /// A candidate is only usable if it does not itself inherit from, or implement, something defined in an
    /// assembly this reload is replacing. That happens when assembly B references A and only A was swapped.
    /// </summary>
    private bool Validate(Type candidate)
    {
        foreach (Type contract in candidate.GetInterfaces())
            if (_assemblies.IsSubstituted(contract.Assembly))
                return RejectSubstitution(candidate, contract.Assembly);

        for (Type? baseType = candidate; baseType != null; baseType = baseType.BaseType)
            if (_assemblies.IsSubstituted(baseType.Assembly))
                return RejectSubstitution(candidate, baseType.Assembly);

        return true;
    }

    private bool RejectSubstitution(Type candidate, Assembly offending)
    {
        _report.Report(ReloadCode.TypeSubstitutionRejected, ReloadSeverity.Warning,
            $"Cannot be used without referencing {offending.GetName().Name}, which this reload replaces. Treated as removed.",
            candidate.FullName ?? candidate.Name);
        return false;
    }
}
