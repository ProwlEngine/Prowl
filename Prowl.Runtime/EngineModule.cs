// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Diagnostics.CodeAnalysis;

using Prowl.Graphite;
using Prowl.Runtime.Resources;

namespace Prowl.Runtime;

/// <summary>
/// A feature that plugs into the engine, found through <see cref="EngineModuleAttribute"/>. One that throws is
/// reported and skipped. Called on the main thread.
/// </summary>
public abstract class EngineModule
{
    internal bool _started;

    /// <summary>Before the graphics device is created. In the editor, only when started with --xr and a project it has compiled before.</summary>
    public virtual void ConfigureGraphics(ref GraphicsDeviceOptions options, ref VulkanDeviceOptions vulkan) { }

    /// <summary>Before the first scene loads, with no window in headless runs and builds. Called again after a hot reload.</summary>
    public virtual void Initialize() { }

    /// <summary>Once per frame, after input, before scenes update.</summary>
    public virtual void BeginFrame() { }

    /// <summary>Once per frame, after rendering.</summary>
    public virtual void EndFrame() { }

    /// <summary>As the game closes, while its scenes are still there.</summary>
    public virtual void Closing() { }

    /// <summary>After every scene is gone, and before a hot reload replaces the module's assembly. Release native callbacks here.</summary>
    public virtual void Shutdown() { }

    /// <summary>Makes this module's state for a new scene, or null if it has none.</summary>
    public virtual SceneModule? CreateSceneModule(Scene scene) => null;
}

/// <summary>Names an <see cref="EngineModule"/> in this assembly, which the engine makes when the assembly is registered.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class EngineModuleAttribute(
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type type) : Attribute
{
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
    public Type Type { get; } = type;
}
