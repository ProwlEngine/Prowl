// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;

using Prowl.Graphite;
using Prowl.Runtime.Resources;

namespace Prowl.Runtime;

/// <summary>The engine's loaded <see cref="EngineModule"/>s. Ones that depend on others come after them.</summary>
public static class EngineModules
{
    // Copy on write, so a module can be added while they run.
    private static EngineModule[] s_modules = [];
    private static bool s_running;

    static EngineModules() => s_modules = Sort(Find(typeof(EngineModules).Assembly));

    public static IReadOnlyList<EngineModule> All => s_modules;

    /// <summary>The module of this type, or null if it isn't loaded.</summary>
    public static T? Get<T>() where T : EngineModule
    {
        foreach (EngineModule module in s_modules)
            if (module is T found) return found;
        return null;
    }

    /// <summary>Adds a module, unless it is already there.</summary>
    public static void Add<T>() where T : EngineModule, new()
    {
        if (!Has(typeof(T))) AddRange([new T()]);
    }

    /// <summary>Adds the modules an assembly names with <see cref="EngineModuleAttribute"/>, except ones already there.</summary>
    public static void Register(Assembly assembly) => AddRange(Find(assembly));

    internal static int IndexOf(EngineModule module) => Array.IndexOf(s_modules, module);

    private static bool Has(Type type) => Array.Exists(s_modules, module => module.GetType() == type);

    private static List<EngineModule> Find(Assembly assembly)
    {
        List<EngineModule> found = [];
        foreach (EngineModuleAttribute attribute in assembly.GetCustomAttributes<EngineModuleAttribute>())
        {
            if (Has(attribute.Type)) continue;
            try { found.Add((EngineModule)Activator.CreateInstance(attribute.Type)!); }
            catch (Exception ex) { Debug.LogException($"[Modules] Could not create {attribute.Type.Name}", ex); }
        }
        return found;
    }

    private static void AddRange(List<EngineModule> added)
    {
        if (added.Count > 0) s_modules = Sort([.. s_modules, .. added]);
        if (s_running) Start();
        if (added.Count > 0) SyncScenes();
    }

    private static void SyncScenes()
    {
        foreach (Scene scene in Scene.All) scene.SyncModules();
    }

    private static EngineModule[] Sort(List<EngineModule> modules)
    {
        List<EngineModule> pending = [.. modules.OrderBy(module => module.GetType().FullName, StringComparer.Ordinal)];
        Dictionary<EngineModule, HashSet<string?>> references = pending.ToDictionary(module => module, ReferencesOf);
        EngineModule[] sorted = new EngineModule[pending.Count];
        for (int i = 0; i < sorted.Length; i++)
        {
            EngineModule next = pending.Find(module => !pending.Exists(other => references[module].Contains(other.GetType().Assembly.GetName().Name))) ?? pending[0];
            pending.Remove(next);
            sorted[i] = next;
        }
        return sorted;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Only references nothing uses can be trimmed away.")]
    private static HashSet<string?> ReferencesOf(EngineModule module)
    {
        try { return [.. module.GetType().Assembly.GetReferencedAssemblies().Select(name => name.Name)]; }
        catch (PlatformNotSupportedException) { return []; } // Native AOT
    }

    internal static void ConfigureGraphics(ref GraphicsDeviceOptions options, ref VulkanDeviceOptions vulkan)
    {
        foreach (EngineModule module in s_modules)
        {
            try { module.ConfigureGraphics(ref options, ref vulkan); }
            catch (Exception ex) { Report(module, nameof(ConfigureGraphics), ex); }
        }
    }

    internal static void Initialize()
    {
        s_running = true;
        Start();
    }

    private static void Start()
    {
        foreach (EngineModule module in s_modules)
        {
            if (module._started) continue;
            module._started = true;
            try { module.Initialize(); }
            catch (Exception ex) { Report(module, nameof(Initialize), ex); }
        }
    }

    internal static void BeginFrame()
    {
        foreach (EngineModule module in s_modules)
        {
            try { module.BeginFrame(); }
            catch (Exception ex) { ReportOnce(module, nameof(BeginFrame), ex); }
        }
    }

    internal static void EndFrame()
    {
        foreach (EngineModule module in s_modules)
        {
            try { module.EndFrame(); }
            catch (Exception ex) { ReportOnce(module, nameof(EndFrame), ex); }
        }
    }

    internal static void Closing()
    {
        EngineModule[] modules = s_modules;
        for (int i = modules.Length - 1; i >= 0; i--)
        {
            try { modules[i].Closing(); }
            catch (Exception ex) { Report(modules[i], nameof(Closing), ex); }
        }
    }

    internal static void Shutdown()
    {
        s_running = false;
        EngineModule[] modules = s_modules;
        for (int i = modules.Length - 1; i >= 0; i--) Stop(modules[i]);
    }

    /// <summary>Stops an outgoing build's modules, and drops those the hot reload won't carry over to the new one.</summary>
    internal static void StopForReload(ICollection<Assembly> outgoing, Func<Type, bool> carriesOver)
    {
        EngineModule[] modules = s_modules;
        for (int i = modules.Length - 1; i >= 0; i--)
            if (outgoing.Contains(modules[i].GetType().Assembly)) Stop(modules[i]);

        s_modules = Array.FindAll(modules, module => !outgoing.Contains(module.GetType().Assembly) || carriesOver(module.GetType()));
        if (s_modules.Length != modules.Length) SyncScenes();
    }

    private static void Stop(EngineModule module)
    {
        if (!module._started) return;
        module._started = false;
        try { module.Shutdown(); }
        catch (Exception ex) { Report(module, nameof(Shutdown), ex); }
    }

    private static void Report(EngineModule module, string step, Exception ex)
        => Debug.LogException($"[{module.GetType().Name}] {step} threw", ex);

    private static void ReportOnce(EngineModule module, string step, Exception ex)
        => Debug.LogExceptionOnce($"{module.GetType().FullName}.{step}", $"[{module.GetType().Name}] {step} threw", ex);
}
