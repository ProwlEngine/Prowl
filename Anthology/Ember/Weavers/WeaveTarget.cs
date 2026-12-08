// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

namespace Prowl.Ember.Weavers;

/// <summary>The assembly being woven and the project it belongs to.</summary>
public sealed record WeaveTarget
{
    /// <summary>The assembly's name, without extension.</summary>
    public required string AssemblyName { get; init; }

    /// <summary>The project's root folder.</summary>
    public required string ProjectRoot { get; init; }

    /// <summary>The folder that defines this assembly (its assembly definition's folder), or the project root.</summary>
    public required string UnitFolder { get; init; }

    /// <summary>The installed package folders that apply to this assembly, in dependency order.</summary>
    public IReadOnlyList<string> PackageFolders { get; init; } = [];

    /// <summary>The paths of every assembly this one was compiled against.</summary>
    public IReadOnlyList<string> References { get; init; } = [];

    /// <summary>The preprocessor symbols it was compiled with.</summary>
    public IReadOnlyCollection<string> Defines { get; init; } = [];

    /// <summary>Build properties, the same ones source generators see as build_property.*.</summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } = new Dictionary<string, string>();

    /// <summary>True for an assembly the editor loads, false for one going into a player build.</summary>
    public bool IsEditor { get; init; }
}
