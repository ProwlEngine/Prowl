// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

namespace Prowl.Ember.Weavers;

/// <summary>Rewrites a compiled assembly. Mark the class with <see cref="WeaverAttribute"/> and give it a public parameterless constructor.</summary>
public interface IWeaver
{
    /// <summary>Weave the assembly: through <see cref="WeaveContext.Module"/> in memory, or <see cref="WeaveContext.AssemblyPath"/> as a file.</summary>
    void Execute(WeaveContext context);

    /// <summary>Files this weaver reads besides the assembly, such as its configuration, so a change to one weaves again.</summary>
    IEnumerable<string> Inputs(WeaveTarget target) => [];
}

/// <summary>Marks a class as a weaver the host should find and run.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class WeaverAttribute : Attribute
{
    /// <summary>Weavers run lowest first; ties keep the order the host found them in (package dependency order).</summary>
    public int Order { get; set; }
}
