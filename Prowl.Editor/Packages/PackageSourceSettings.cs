// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Runtime;

namespace Prowl.Editor.Packages;

/// <summary>
/// Marks a <see cref="PackageSourceSettings"/> class as a package source the user can add in the Packages preferences.
/// The class is found by the editor's type scan, so an editor script can provide a source by declaring one.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class PackageSourceAttribute(string name) : Attribute
{
    /// <summary>What the preferences call the source.</summary>
    public string Name { get; } = name;

    /// <summary>Lists sources in this order; lower comes first.</summary>
    public int Order { get; init; } = 100;
}

/// <summary>
/// A package source as the user has it set up: whether it is on, and its own options as public fields, which the
/// preferences draw under the source. Subclasses carry <see cref="PackageSourceAttribute"/> and make the source.
/// </summary>
public abstract class PackageSourceSettings
{
    [HideInInspector] public bool Enabled = true;

    /// <summary>The source these settings are for. Called once, when the editor starts.</summary>
    public abstract IPackageSource CreateSource();

    /// <summary>Gives the live source this user's options. Called after loading and after every change.</summary>
    public virtual void Apply(IPackageSource source) { }
}
