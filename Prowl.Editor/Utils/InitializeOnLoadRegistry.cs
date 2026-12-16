using System;

namespace Prowl.Editor.Core;

/// <summary>
/// Marks a static method with no parameters to run each time the editor scans its registries: when the editor starts,
/// when a project opens and after every script reload. Use it to register shortcuts, panel factories and event hooks.
/// </summary>
/// <remarks>
/// While a project opens, the method runs before the project's asset database exists, so
/// <see cref="EditorAssetBackend.Instance"/> may be null then. Look it up when it is needed rather than once here.
/// Because the method runs again after every reload, detach any event handler before attaching it.
/// </remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public class InitializeOnLoadAttribute : Attribute { }
