// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Runtime.Resources;

namespace Prowl.Runtime;

/// <summary>
/// An <see cref="EngineModule"/>'s state in one scene. Its phases run inside the scene's frame, in edit worlds too, and
/// not while the scene is paused. A phase that throws is reported once and the rest of the frame carries on.
/// </summary>
public abstract class SceneModule : IDisposable
{
    internal EngineModule _owner = null!;

    /// <summary>The scene this belongs to. Not set yet in the constructor.</summary>
    public Scene Scene { get; internal set; } = null!;

    /// <summary>Modules with a lower order run first in every phase.</summary>
    public virtual int Order => 0;

    public virtual void BeforeFixedUpdate() { }

    public virtual void AfterFixedUpdate() { }

    /// <summary>After Start, before components' Update.</summary>
    public virtual void BeforeUpdate() { }

    /// <summary>After Update, before LateUpdate.</summary>
    public virtual void BetweenUpdates() { }

    public virtual void AfterLateUpdate() { }

    /// <summary>The scene is gone, its objects already disposed, or the module was unloaded.</summary>
    public virtual void Dispose() { }
}
