using System;
using System.Diagnostics;

namespace Prowl.Graphite;

/// <summary>
/// Interned shader binding or uniform field ID; cheap int wrapper.
/// </summary>
[DebuggerDisplay("{ToString(),nq}")]
public readonly struct PropertyID : IEquatable<PropertyID>, IFormattable
{
    internal readonly int _value;

    internal PropertyID(int value) { _value = value; }

    /// <summary>
    /// True if interned, false if default.
    /// </summary>
    public bool IsValid => _value != 0;

    private static readonly Interner s_interner = new();

    /// <summary>
    /// Gets or mints the ID for name.
    /// </summary>
    public static PropertyID Intern(string name) => new PropertyID(s_interner.Intern(name));

    /// <summary>
    /// Reverse lookup; null if not interned.
    /// </summary>
    public static string? ToString(PropertyID id)
        => s_interner.TryGetKey(id._value, out string? key) ? key : null;

    /// <summary>
    /// String-to-ID conversion via Intern.
    /// </summary>
    public static implicit operator PropertyID(string name) => Intern(name);

    /// <inheritdoc/>
    public bool Equals(PropertyID other)
        => _value == other._value;

    /// <inheritdoc/>
    public override bool Equals(object? obj)
        => obj is PropertyID o && Equals(o);

    /// <inheritdoc/>
    public override int GetHashCode()
        => _value;

    /// <inheritdoc/>
    public static bool operator ==(PropertyID a, PropertyID b)
        => a._value == b._value;

    /// <inheritdoc/>
    public static bool operator !=(PropertyID a, PropertyID b)
        => a._value != b._value;

    /// <summary>
    /// Hot-path safe; use static ToString for the name.
    /// </summary>
    public override string ToString()
        => $"ResourceID({_value})";

    /// <summary>
    /// Implements IFormattable; ignores format/provider.
    /// </summary>
    public string ToString(string? format, IFormatProvider? formatProvider)
        => ToString();
}
