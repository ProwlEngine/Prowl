using System;
using System.Diagnostics;

namespace Prowl.Graphite;

/// <summary>
/// Interned render resource name; cheap int wrapper.
/// </summary>
[DebuggerDisplay("{ToString(),nq}")]
public readonly struct RenderResourceID : IEquatable<RenderResourceID>, IFormattable
{
    internal readonly int _value;

    internal RenderResourceID(int value) { _value = value; }

    /// <summary>
    /// True if interned, false if default.
    /// </summary>
    public bool IsValid => _value != 0;

    private static readonly Interner s_interner = new();

    /// <summary>
    /// Gets or mints the ID for a name.
    /// </summary>
    public static RenderResourceID Intern(string name)
        => new RenderResourceID(s_interner.Intern(name));

    /// <summary>
    /// Slow reverse lookup. Null if never interned.
    /// </summary>
    public static string? ToString(RenderResourceID id)
        => s_interner.TryGetKey(id._value, out string? key) ? key : null;

    /// <summary>
    /// String-to-ID conversion via Intern.
    /// </summary>
    public static implicit operator RenderResourceID(string name)
        => Intern(name);

    /// <inheritdoc/>
    public bool Equals(RenderResourceID other)
        => _value == other._value;

    /// <inheritdoc/>
    public override bool Equals(object? obj)
        => obj is RenderResourceID o && Equals(o);

    /// <inheritdoc/>
    public override int GetHashCode()
        => _value;

    /// <inheritdoc/>
    public static bool operator ==(RenderResourceID a, RenderResourceID b)
        => a._value == b._value;

    /// <inheritdoc/>
    public static bool operator !=(RenderResourceID a, RenderResourceID b)
        => a._value != b._value;

    /// <summary>
    /// Hot-path safe; use static ToString for the name.
    /// </summary>
    public override string ToString()
        => $"RenderResourceID({_value})";

    /// <summary>
    /// Implements IFormattable; ignores format/provider.
    /// </summary>
    public string ToString(string? format, IFormatProvider? formatProvider)
        => ToString();
}
