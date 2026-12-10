using System.Collections.Generic;

namespace Prowl.Graphite.ShaderDef;


/// <summary>
/// Who picks the value of a variant axis.
/// </summary>
public enum VariantScope : byte
{
    /// <summary>
    /// Set per material.
    /// </summary>
    Material,

    /// <summary>
    /// Set by the renderer, a world or a view, never by a material.
    /// </summary>
    Global,
}


/// <summary>
/// A variant axis declared by a shader.
/// </summary>
public readonly struct VariantSpace
{
    /// <summary>
    /// Toggle values, off first so key 0 has every toggle off.
    /// </summary>
    public static readonly IReadOnlyList<string> ToggleValues = ["false", "true"];

    /// <summary>
    /// Axis name in source.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Possible values, the first being the default.
    /// </summary>
    public IReadOnlyList<string> Values { get; }

    /// <summary>
    /// True for an on or off axis with <see cref="ToggleValues"/>.
    /// </summary>
    public bool IsToggle { get; }

    /// <summary>
    /// Who picks the value.
    /// </summary>
    public VariantScope Scope { get; }

    /// <summary>
    /// True for an axis compiled once as a specialization constant, its value fixed as each pipeline is built, rather than
    /// a define compiling a variant per value. A toggle reads as a const bool, an axis of values as a const int matching
    /// one of its NAME_VALUE consts.
    /// </summary>
    public bool IsConstant { get; }

    /// <summary>
    /// Makes an axis with named values.
    /// </summary>
    public VariantSpace(string name, IReadOnlyList<string> values, VariantScope scope = VariantScope.Material, bool constant = false)
    {
        Name = name;
        Values = values;
        Scope = scope;
        IsConstant = constant;
    }

    private VariantSpace(string name, VariantScope scope, bool isToggle, bool constant)
    {
        Name = name;
        Values = ToggleValues;
        Scope = scope;
        IsToggle = isToggle;
        IsConstant = constant;
    }

    /// <summary>
    /// Makes an on or off axis.
    /// </summary>
    public static VariantSpace Toggle(string name, VariantScope scope = VariantScope.Material, bool constant = false) => new(name, scope, true, constant);

    /// <summary>The specialization constant id of the pass's constant axis at an index among its constant axes, past the ids globals take.</summary>
    public static uint ConstantId(int index) => 1024u + (uint)index;

    /// <summary>The specialization constant id saying a program is specialized, so its material constant axes read their constants rather than the material record.</summary>
    public const uint SpecializedId = 1023;
}
