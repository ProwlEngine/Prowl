// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Runtime;

/// <summary>
/// Indicates the order in which the marked component should execute its update methods in the Prowl Game Engine.
/// </summary>
/// <remarks>
/// This attribute can only be applied to classes and cannot be used multiple times on the same class.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public class ExecutionOrderAttribute(int order) : Attribute
{
    public int Order { get; } = order;
}

/// <summary>
/// When applied to a Component, its gameplay methods also run outside play mode, such as in the editor: Start,
/// Update, LateUpdate, FixedUpdate, OnEnable, OnDisable, and the collision, trigger and character callbacks.
/// OnAddedToScene, OnRemovedFromScene, DrawGizmos, DrawGizmosSelected and OnGui always run, and components that draw
/// join their scene's rendering whenever they are enabled.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = true)]
public class ExecuteAlwaysAttribute : Attribute { }
