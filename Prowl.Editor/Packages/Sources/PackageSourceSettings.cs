// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Editor.Packages;

/// <summary>Found by the editor's type scan, so an editor script can provide a package source by declaring one.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class PackageSourceAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    public int Order { get; init; } = 100;
}

/// <summary>A source's options as public fields, drawn in the preferences. A source in the list is on; removing it turns it off.</summary>
public abstract class PackageSourceSettings
{
    /// <summary>Called once, when the editor starts.</summary>
    public abstract IPackageSource CreateSource();

    /// <summary>Called after loading and after every change.</summary>
    public virtual void Apply(IPackageSource source) { }
}
