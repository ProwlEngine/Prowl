// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

namespace Prowl.Ember.Weavers;

public sealed record WeaveTarget
{
    public required string AssemblyName { get; init; }
    public required string ProjectRoot { get; init; }

    /// <summary>The folder of this assembly's assembly definition, or the project root.</summary>
    public required string UnitFolder { get; init; }

    /// <summary>The package folders that apply to this assembly, in dependency order.</summary>
    public IReadOnlyList<string> PackageFolders { get; init; } = [];

    public IReadOnlyList<string> References { get; init; } = [];
    public IReadOnlyCollection<string> Defines { get; init; } = [];

    /// <summary>The same build properties source generators see as build_property.*.</summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } = new Dictionary<string, string>();

    /// <summary>False for an assembly going into a player build.</summary>
    public bool IsEditor { get; init; }
}
