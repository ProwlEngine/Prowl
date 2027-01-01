using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using Prowl.Echo;
using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.GUI.Registries;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.Importers;
using Prowl.Editor.Inspector;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Settings;
using Prowl.Editor.Packages;
using Prowl.Editor.Theming;
using Prowl.Editor.Thumbnails;
using Prowl.Editor.Utils;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

namespace Prowl.Editor;

/// <summary> Describes an entry in the asset creation menu, defining the type, display name, file extension, icon, sort order, and optional factory for creating a new instance. </summary>
public struct AssetMenuEntry
{
    public Type Type;
    public string Name;
    public string Extension;
    public string Icon;
    public int Order;
    public Func<object>? Factory;
}

/// <summary> Central registry that discovers and provides access to all editor extensions: custom editors, importers, property editors, scene tools, drop handlers, project settings, file icons, script templates, and asset menu entries. Scans loaded assemblies on initialization. </summary>
public static class EditorRegistries
{
    #region Types

    /// <summary> Describes a registered project settings page, including its type, display name, icon, sort order, whether it is exported to builds, and the singleton instance. </summary>
    public struct SettingsEntry
    {
        public Type Type;
        public string Name;
        public string Icon;
        public int Order;
        public bool ExportToBuild;
        public ProjectSettingsBase Instance;
    }

    /// <summary> Handles a double-click on an asset in the project browser. Returns true if the event was handled. </summary>
    public delegate bool AssetDoubleClickHandler(string relativePath, Guid guid);

    private struct DropHandlerEntry
    {
        public Type AssetType;
        public int Order;
        public ISceneDropHandler Handler;
    }

    #endregion

    #region Data

    private static readonly Dictionary<Type, Type> s_customEditorTypes = [];
    private static readonly Dictionary<Type, CustomEditor> s_customEditorCache = [];
    private static readonly Dictionary<Type, Type> s_propertyEditorTypes = [];
    private static readonly Dictionary<Type, PropertyEditor> s_propertyEditorCache = [];
    private static readonly Dictionary<Type, Type> s_assetEditorTypes = [];
    private static readonly Dictionary<Type, AssetImporterEditor> s_assetEditorCache = [];

    // Keyed by importer type name, matching AssetEntry.ImporterType.
    private static readonly Dictionary<string, Type> s_assetEditorTypesByImporter = [];
    private static readonly Dictionary<string, AssetImporterEditor> s_assetEditorByImporterCache = [];

    private static readonly Dictionary<string, Type> s_importersByExt = [with(StringComparer.OrdinalIgnoreCase)];
    private static readonly Dictionary<string, Type> s_importersByName = [with(StringComparer.OrdinalIgnoreCase)];
    public static IEnumerable<string> RegisteredImporterExtensions => s_importersByExt.Keys;

    private static readonly Dictionary<Type, string> s_componentIcons = [];

    private static readonly Dictionary<Type, IThumbnailGenerator> s_thumbnailGenerators = [];

    private static readonly List<DropHandlerEntry> s_dropHandlers = [];

    private static readonly List<SettingsEntry> s_settingsEntries = [];
    public static IReadOnlyList<SettingsEntry> SettingsEntries => s_settingsEntries;

    private static readonly List<ScriptTemplate> s_scriptTemplates = [];
    public static IReadOnlyList<ScriptTemplate> ScriptTemplates => s_scriptTemplates;

    private static readonly Dictionary<string, string> s_fileIcons = [with(StringComparer.OrdinalIgnoreCase)];
    private static string s_defaultFileIcon = EditorIcons.File;

    private static readonly Dictionary<string, AssetDoubleClickHandler> s_doubleClickHandlers = [with(StringComparer.OrdinalIgnoreCase)];

    private static readonly List<Action<OpenScene>> s_sceneSavedCallbacks = [];
    private static readonly List<Action> s_undoRedoCallbacks = [];

    private static readonly List<MethodInfo> s_initOnLoadMethods = [];

    #endregion

    #region Lifecycle

    private static bool s_initialized;

    /// <summary> Resets all registries to their uninitialized state, rescans all assemblies, and triggers project-opened callbacks. </summary>
    public static void Reinitialize() { ClearAll(); Initialize(); OnProjectOpened(); }

    /// <summary> Clears every registry, unsubscribes all editor callbacks, and resets the build target registry to built-in values. </summary>
    public static void ClearAll()
    {
        s_initialized = false;

        s_customEditorTypes.Clear(); s_customEditorCache.Clear();
        s_propertyEditorTypes.Clear(); s_propertyEditorCache.Clear();
        s_assetEditorTypes.Clear(); s_assetEditorCache.Clear();
        s_assetEditorTypesByImporter.Clear(); s_assetEditorByImporterCache.Clear();

        s_importersByExt.Clear();
        s_customAssetExtensions.Clear();
        s_assetMenuEntries.Clear();
        s_importersByName.Clear();
        EditorAssetBackend.ClearImporterCache();

        s_componentIcons.Clear();
        s_thumbnailGenerators.Clear();

        SceneToolManager.Clear();
        s_dropHandlers.Clear(); GUI.SceneView.SceneDrop.ClearPlan();
        ContextMenus.Clear();
        EditorSlots.Clear();

        s_settingsEntries.Clear();
        Build.TargetRegistry.Shared.ResetToBuiltIns();

        MenuItemAttribute.Clear();
        CliCommands.Clear();
        s_scriptTemplates.Clear();

        s_fileIcons.Clear();
        s_defaultFileIcon = EditorIcons.File;
        s_doubleClickHandlers.Clear();

        foreach (Action<OpenScene> del in s_sceneSavedCallbacks) EditorSceneManager.SceneSaved -= del;
        s_sceneSavedCallbacks.Clear();
        foreach (Action del in s_undoRedoCallbacks) Undo.UndoRedoPerformed -= del;
        s_undoRedoCallbacks.Clear();

        s_initOnLoadMethods.Clear();
        EditorApplication.ClearHooks();
        ScriptEditors.Clear();
        PackageLocales.Instance.Clear();
        ShortcutManager.ClearRegistrations();
    }

    /// <summary> Scans all loaded assemblies for editor extensions (custom editors, importers, scene tools, project settings, file icons, script templates, etc.) and populates the registries. Safe to call multiple times; subsequent calls are no-ops. </summary>
    public static void Initialize()
    {
        if (s_initialized) return;
        s_initialized = true;

        PackageLocales.Instance.Refresh();
        RegisterBuiltInFileIcons();

        Preferences.BeginScan();
        var loaded = new HashSet<Guid>();
        foreach (Assembly assembly in EditorUtils.GetEngineAssemblies())
        {
            Module module = assembly.ManifestModule;
            Guid mvid = assembly.IsDynamic ? Guid.Empty : module.ModuleVersionId;
            loaded.Add(mvid);
            if (s_scans.TryGetValue(mvid, out List<ScanRecord>? known) && Resolve(module, known) is { } resolved)
            {
                foreach ((Type type, MethodInfo[] methods) in resolved)
                    ScanType(type, methods);
                continue;
            }

            List<ScanRecord>? found = mvid == Guid.Empty ? null : [];
            foreach (Type type in RuntimeUtils.GetLoadableTypes(assembly))
            {
                (bool matched, MethodInfo[] methods) = ScanType(type, null);
                if (type.Module != module)
                    found = null;
                else if (matched || methods.Length > 0)
                    found?.Add(new ScanRecord(type.MetadataToken, [.. methods.Select(m => m.MetadataToken)]));
            }
            if (found != null)
                s_scans[mvid] = found;
        }
        // A script build replaced by a reload never loads again.
        foreach (Guid gone in s_scans.Keys.Where(k => !loaded.Contains(k)).ToList())
            s_scans.Remove(gone);
        Preferences.EndScan();
        // Sources an editor script provides are known only now, so the saved settings are applied again.
        PackagePreferences.ApplyCurrent();

        // Anything creatable from the Assets menu has to be readable again. Extensions with their own
        // importer keep it; the rest would otherwise fall through to DefaultImporter, which tracks the
        // file and produces no asset, leaving a custom asset that can be made but never loaded.
        foreach (string ext in s_customAssetExtensions)
            if (!s_importersByExt.ContainsKey(ext))
                s_importersByExt[ext] = typeof(Importers.CustomAssetImporter);
        s_importersByName[nameof(Importers.CustomAssetImporter)] = typeof(Importers.CustomAssetImporter);

        // The fallback for every extension without an importer. Registered by name, as it claims no extension, so what
        // it declares (such as using no .meta) can be read like any other importer's.
        s_importersByName[nameof(Importers.DefaultImporter)] = typeof(Importers.DefaultImporter);

        s_scriptTemplates.Sort((a, b) =>
        {
            int c = a.Order.CompareTo(b.Order);
            return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        s_dropHandlers.Sort((a, b) => a.Order.CompareTo(b.Order));
        s_settingsEntries.Sort((a, b) => a.Order.CompareTo(b.Order));

        foreach (Action<OpenScene> del in s_sceneSavedCallbacks) EditorSceneManager.SceneSaved += del;
        foreach (Action del in s_undoRedoCallbacks) Undo.UndoRedoPerformed += del;

        foreach (MethodInfo m in s_initOnLoadMethods)
        {
            try { m.Invoke(null, null); }
            catch (Exception ex) { Debug.LogError($"[InitializeOnLoad] {m.DeclaringType?.Name}.{m.Name}: {ex.InnerException?.Message ?? ex.Message}"); }
        }
    }

    #endregion

    #region Scanners

    /// <summary>The metadata tokens of a type a scanner matched, or that has attributed static methods, and of those methods.</summary>
    private readonly record struct ScanRecord(int Type, int[] Methods);

    // By module version id, so the same build of an assembly is rescanned without reflection, even after a reload
    // loads it again. Tokens, not types, so an unloaded script context isn't kept alive.
    private static readonly Dictionary<Guid, List<ScanRecord>> s_scans = [];

    private static List<(Type Type, MethodInfo[] Methods)>? Resolve(Module module, List<ScanRecord> records)
    {
        try { return [.. records.Select(r => (module.ResolveType(r.Type), r.Methods.Select(m => (MethodInfo)module.ResolveMethod(m)!).ToArray()))]; }
        catch (Exception) { return null; }
    }

    /// <summary>Runs every scanner over a type, and over <paramref name="methods"/> or, when null, its static methods.</summary>
    private static (bool Matched, MethodInfo[] Methods) ScanType(Type type, MethodInfo[]? methods)
    {
        bool matched = false;
        try
        {
            // Not short-circuited: a type may be several kinds of extension at once.
            matched = ScanCustomEditor(type) | ScanPropertyEditor(type) | ScanAssetEditor(type) | ScanImporter(type)
                | ScanComponentIcon(type) | ScanThumbnailGenerator(type) | ScanSceneTool(type) | ScanSceneDropHandler(type)
                | EditorSlots.Scan(type) | ScanProjectSettings(type) | Preferences.Scan(type) | ScanAssetMenuEntry(type)
                | ScanBuildTargetProvider(type) | PackageSources.RegisterScanned(type);

            // Every method scanner needs an attribute, and most methods have none.
            methods ??= [.. type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(m => m.IsDefined(typeof(Attribute), false))];
            foreach (MethodInfo method in methods)
            {
                MenuItemAttribute.Scan(method);
                CliCommands.Scan(method);
                ScanScriptTemplate(method);
                ScanFileIconMethod(method);
                ScanDoubleClickHandler(method);
                ScriptEditors.Scan(method);
                ScanEditorCallback(method);
                ScanInitializeOnLoad(method);
                ContextMenus.Scan(method);
            }
        }
        catch (Exception ex)
        {
            // A single type/method with unresolvable reflection metadata (e.g. an attribute referencing
            // a mismatched assembly version) must not abort scanning every other type. Kept, to warn again.
            Debug.LogWarning($"EditorRegistries: skipped scanning '{type.FullName}': {ex.Message}");
            return (true, methods ?? []);
        }
        return (matched, methods);
    }

    private static bool ScanCustomEditor(Type type)
    {
        if (!typeof(CustomEditor).IsAssignableFrom(type) || type.IsAbstract) return false;
        Type? target = type.GetCustomAttribute<CustomEditorAttribute>()?.TargetType;
        if (target != null) s_customEditorTypes[target] = type;
        return true;
    }

    private static bool ScanPropertyEditor(Type type)
    {
        if (!typeof(PropertyEditor).IsAssignableFrom(type) || type.IsAbstract) return false;
        Type? target = type.GetCustomAttribute<CustomPropertyEditorAttribute>()?.TargetType;
        if (target != null) s_propertyEditorTypes[target] = type;
        return true;
    }

    private static bool ScanAssetEditor(Type type)
    {
        if (!typeof(AssetImporterEditor).IsAssignableFrom(type) || type.IsAbstract) return false;
        Type? target = type.GetCustomAttribute<CustomAssetEditorAttribute>()?.TargetType;
        if (target == null) return true;

        // An editor may target an importer rather than an asset type, for formats whose main asset is
        // a shared type: a model imports into a PrefabAsset like any prefab, but still needs its own
        // import settings, which the PrefabAsset editor knows nothing about.
        if (typeof(AssetImporter).IsAssignableFrom(target))
            s_assetEditorTypesByImporter[target.Name] = type;
        else
            s_assetEditorTypes[target] = type;
        return true;
    }

    private static bool ScanImporter(Type type)
    {
        if (!typeof(AssetImporter).IsAssignableFrom(type) || type.IsAbstract) return false;
        ImporterForAttribute? attr = type.GetCustomAttribute<ImporterForAttribute>();
        if (attr == null) return true;
        s_importersByName[type.Name] = type;
        foreach (string ext in attr.Extensions)
            s_importersByExt[NormalizeExt(ext)] = type;
        return true;
    }

    private static bool ScanComponentIcon(Type type)
    {
        ComponentIconAttribute? attr = type.GetCustomAttribute<ComponentIconAttribute>(inherit: false);
        if (attr == null) return false;
        if (!string.IsNullOrEmpty(attr.Icon))
            s_componentIcons[type] = attr.Icon;
        return true;
    }

    private static bool ScanThumbnailGenerator(Type type)
    {
        if (type.IsAbstract || !typeof(IThumbnailGenerator).IsAssignableFrom(type)) return false;
        CustomThumbnailGeneratorAttribute? attr = type.GetCustomAttribute<CustomThumbnailGeneratorAttribute>();
        if (attr == null) return true;
        try { s_thumbnailGenerators[attr.TargetType] = (IThumbnailGenerator)Activator.CreateInstance(type)!; }
        catch { }
        return true;
    }

    private static bool ScanSceneTool(Type type)
    {
        if (type.IsAbstract || !typeof(SceneTool).IsAssignableFrom(type)) return false;

        GlobalSceneToolAttribute? global = type.GetCustomAttribute<GlobalSceneToolAttribute>();
        ComponentSceneToolAttribute? scoped = type.GetCustomAttribute<ComponentSceneToolAttribute>();
        if (global == null && scoped == null) return true;

        try
        {
            var tool = (SceneTool)Activator.CreateInstance(type)!;
            SceneToolManager.Register(new SceneToolEntry
            {
                Tool = tool,
                ComponentType = scoped?.ComponentType,
                Group = global?.Group,
            });
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[SceneTool] Failed to construct '{type.FullName}': {ex.Message}");
        }
        return true;
    }

    private static bool ScanSceneDropHandler(Type type)
    {
        if (type.IsAbstract || !typeof(ISceneDropHandler).IsAssignableFrom(type)) return false;
        SceneDropHandlerAttribute? attr = type.GetCustomAttribute<SceneDropHandlerAttribute>();
        if (attr == null) return true;
        try
        {
            s_dropHandlers.Add(new DropHandlerEntry
            {
                AssetType = attr.TargetType,
                Order = attr.Order,
                Handler = (ISceneDropHandler)Activator.CreateInstance(type)!,
            });
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogError($"[Editor] Drop handler '{type.Name}' could not be created: {ex.Message}");
        }
        return true;
    }

    private static bool ScanProjectSettings(Type type)
    {
        if (type.IsAbstract || !typeof(ProjectSettingsBase).IsAssignableFrom(type)) return false;
        ProjectSettingsAttribute? attr = type.GetCustomAttribute<ProjectSettingsAttribute>();
        if (attr == null) return true;
        try
        {
            s_settingsEntries.Add(new SettingsEntry
            {
                Type = type,
                Name = attr.Name,
                Icon = attr.Icon,
                Order = attr.Order,
                ExportToBuild = attr.ExportToBuild,
                Instance = (ProjectSettingsBase)Activator.CreateInstance(type)!,
            });
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogError($"[Editor] Project settings '{type.Name}' could not be created: {ex.Message}");
        }
        return true;
    }

    /// <summary>
    /// Adds the targets of any <see cref="Build.IBuildTargetProvider"/> to the shared registry.
    /// </summary>
    /// <remarks>
    /// The hook is only worth having if something calls it. Without this scan a platform shipped from a
    /// private assembly implements the interface and its targets never reach the registry.
    /// </remarks>
    private static bool ScanBuildTargetProvider(Type type)
    {
        if (type.IsAbstract || type.IsInterface || !typeof(Build.IBuildTargetProvider).IsAssignableFrom(type)) return false;

        try
        {
            Build.TargetRegistry.Shared.RegisterFrom((Build.IBuildTargetProvider)Activator.CreateInstance(type)!);
        }
        catch (Exception e)
        {
            Runtime.Debug.LogWarning($"[Build] Target provider '{type.Name}' was skipped: {e.Message}");
        }
        return true;
    }

    /// <summary>Extensions claimed by a create-asset menu entry, resolved to an importer after the scan.</summary>
    private static readonly HashSet<string> s_customAssetExtensions = [];

    private static readonly List<AssetMenuEntry> s_assetMenuEntries = [];

    /// <summary> Every asset type that can be created from the Assets/Create menu. </summary>
    public static IReadOnlyList<AssetMenuEntry> AssetMenuEntries => s_assetMenuEntries;

    /// <summary>Types whose "Create" menu entry needs more than a blank instance.</summary>
    private static readonly Dictionary<Type, Func<object>> s_assetFactories = new()
    {
        [typeof(Runtime.Resources.SceneAsset)] = GUI.SceneView.EditorSceneManager.CreateDefaultContent,
    };

    private static bool ScanAssetMenuEntry(Type type)
    {
        if (type.IsAbstract || !typeof(EngineObject).IsAssignableFrom(type)) return false;
        CreateAssetMenuAttribute? attr = type.GetCustomAttribute<CreateAssetMenuAttribute>();
        if (attr == null) return false;
        var entry = new AssetMenuEntry
        {
            Type = type,
            Name = attr.Name,
            Extension = attr.Extension,
            Icon = attr.Icon,
            Order = attr.Order,
            Factory = s_assetFactories.GetValueOrDefault(type),
        };
        if (!string.IsNullOrEmpty(attr.Extension))
            s_customAssetExtensions.Add(NormalizeExt(attr.Extension));
        s_assetMenuEntries.Add(entry);
        MenuItemAttribute.Register("Assets/Create/" + attr.Name, () => AssetCreateMenu.BeginCreateAsset(entry, AssetCreateMenu.GetCurrentFolder()), attr.Order, attr.Icon);
        return true;
    }

    private static void ScanScriptTemplate(MethodInfo method)
    {
        ScriptTemplateAttribute? attr = method.GetCustomAttribute<ScriptTemplateAttribute>();
        if (attr == null) return;
        if (method.ReturnType != typeof(string) || method.GetParameters() is not { Length: 1 } p || p[0].ParameterType != typeof(string))
        {
            Debug.LogWarning($"EditorRegistries: {method.DeclaringType?.Name}.{method.Name} must be 'string Generate(string className)'");
            return;
        }
        try
        {
            var del = (Func<string, string>)Delegate.CreateDelegate(typeof(Func<string, string>), method);
            s_scriptTemplates.Add(new ScriptTemplate(attr.Name, attr.Description, attr.Icon, attr.Order, del));
        }
        catch (Exception ex) { Debug.LogWarning($"EditorRegistries: failed to bind script template {method.Name}: {ex.Message}"); }
    }

    private static void ScanFileIconMethod(MethodInfo method)
    {
        foreach (FileIconAttribute attr in method.GetCustomAttributes<FileIconAttribute>())
        {
            if (method.ReturnType != typeof(string) || method.GetParameters().Length != 0) continue;
            try
            {
                string? icon = (string?)method.Invoke(null, null);
                if (string.IsNullOrEmpty(icon)) continue;
                foreach (string ext in attr.Extensions) RegisterFileIcon(ext, icon!);
            }
            catch (Exception ex) { Debug.LogWarning($"EditorRegistries: FileIcon method {method.Name} threw: {ex.Message}"); }
        }

        if (method.GetCustomAttribute<FileIconProviderAttribute>() != null
            && method.ReturnType == typeof(void) && method.GetParameters().Length == 0)
        {
            try { method.Invoke(null, null); }
            catch (Exception ex) { Debug.LogWarning($"EditorRegistries: FileIconProvider {method.Name} threw: {ex.Message}"); }
        }
    }

    private static void ScanDoubleClickHandler(MethodInfo method)
    {
        foreach (AssetDoubleClickHandlerAttribute attr in method.GetCustomAttributes<AssetDoubleClickHandlerAttribute>())
        {
            if (method.ReturnType != typeof(bool)) continue;
            ParameterInfo[] pars = method.GetParameters();
            if (pars.Length != 2 || pars[0].ParameterType != typeof(string) || pars[1].ParameterType != typeof(Guid)) continue;
            try
            {
                var del = (AssetDoubleClickHandler)Delegate.CreateDelegate(typeof(AssetDoubleClickHandler), method);
                foreach (string ext in attr.Extensions) RegisterDoubleClickHandler(ext, del);
            }
            catch (Exception ex) { Debug.LogWarning($"EditorRegistries: failed to bind double-click handler {method.Name}: {ex.Message}"); }
        }
    }

    private static void ScanEditorCallback(MethodInfo method)
    {
        if (method.ReturnType != typeof(void) || method.GetParameters().Length != 0) return;
        if (method.GetCustomAttribute<OnSceneSavedAttribute>() != null)
        {
            var del = (Action)Delegate.CreateDelegate(typeof(Action), method);
            s_sceneSavedCallbacks.Add(_ => del());
        }
        if (method.GetCustomAttribute<OnUndoRedoAttribute>() != null)
        {
            var del = (Action)Delegate.CreateDelegate(typeof(Action), method);
            s_undoRedoCallbacks.Add(del);
        }
    }

    private static void ScanInitializeOnLoad(MethodInfo method)
    {
        if (method.GetCustomAttribute<InitializeOnLoadAttribute>() == null) return;
        if (method.GetParameters().Length != 0) return;
        s_initOnLoadMethods.Add(method);
    }

    #endregion

    #region Lookups

    public static CustomEditor? GetCustomEditor(Type type) => LookupEditor(type, s_customEditorTypes, s_customEditorCache);
    public static PropertyEditor? GetPropertyEditor(Type type) => LookupEditor(type, s_propertyEditorTypes, s_propertyEditorCache, checkInterfaces: true);
    public static AssetImporterEditor? GetAssetEditor(Type type) => LookupEditor(type, s_assetEditorTypes, s_assetEditorCache);

    /// <summary>
    /// Creates a registered editor or importer, containing anything its constructor throws. These are
    /// user types reached while drawing the inspector or importing a file, so letting one escape would
    /// take the editor down over a single bad custom editor.
    /// </summary>
    private static bool TryCreate<T>(Type type, out T? instance) where T : class
    {
        instance = null;
        try
        {
            instance = Activator.CreateInstance(type) as T;
            if (instance is not null) return true;

            Runtime.Debug.LogError($"[Editor] '{type.Name}' is not a {typeof(T).Name}, so it was ignored.");
            return false;
        }
        catch (Exception ex)
        {
            Exception cause = ex is TargetInvocationException { InnerException: not null } wrapped
                ? wrapped.InnerException!
                : ex;

            Runtime.Debug.LogError($"[Editor] '{type.Name}' threw while being created, so it was " +
                                   $"ignored. {cause.GetType().Name}: {cause.Message}");
            return false;
        }
    }

    /// <summary>
    /// The editor for an asset, preferring one registered for its importer over one registered for
    /// its type. Several formats can import to the same asset type while needing different settings.
    /// </summary>
    public static AssetImporterEditor? GetAssetEditor(AssetEntry entry)
    {
        if (!string.IsNullOrEmpty(entry.ImporterType))
        {
            if (s_assetEditorByImporterCache.TryGetValue(entry.ImporterType, out AssetImporterEditor? cached)) return cached;

            if (s_assetEditorTypesByImporter.TryGetValue(entry.ImporterType, out Type? editorType))
            {
                if (TryCreate(editorType, out AssetImporterEditor? editor))
                    return s_assetEditorByImporterCache[entry.ImporterType] = editor!;

                return null;
            }
        }

        return GetAssetEditor(entry.MainAssetType);
    }

    private static T? LookupEditor<T>(Type targetType, Dictionary<Type, Type> types, Dictionary<Type, T> cache, bool checkInterfaces = false) where T : class
    {
        if (cache.TryGetValue(targetType, out T? cached)) return cached;
        for (Type? t = targetType; t != null; t = t.BaseType)
        {
            if (!types.TryGetValue(t, out Type? editorType)) continue;
            return TryCreate(editorType, out T? made) ? cache[targetType] = made! : null;
        }
        if (checkInterfaces)
            foreach (Type iface in targetType.GetInterfaces())
                if (types.TryGetValue(iface, out Type? editorType))
                    return TryCreate(editorType, out T? made) ? cache[targetType] = made! : null;
        return null;
    }

    public static AssetImporter? GetImporter(string extension)
    {
        if (s_importersByExt.TryGetValue(NormalizeExt(extension), out Type? type))
            return TryCreate(type, out AssetImporter? importer) ? importer : null;
        return null;
    }

    public static string GetImporterTypeName(string extension)
        => s_importersByExt.TryGetValue(NormalizeExt(extension), out Type? type) ? type.Name : "DefaultImporter";

    /// <summary>
    /// Whether files with the extension get a <c>.meta</c> file, as their importer declares with
    /// <see cref="AssetImporter.UsesMetaFile"/>. An importer that cannot be created counts as one that uses one.
    /// </summary>
    /// <param name="extension">The file extension, with or without its leading dot.</param>
    /// <returns><c>true</c> if a file with the extension gets a <c>.meta</c> file; otherwise <c>false</c>.</returns>
    public static bool UsesMetaFile(string extension)
        => CreateImporterByName(GetImporterTypeName(extension))?.UsesMetaFile ?? true;

    public static AssetImporter? CreateImporterByName(string typeName)
    {
        if (s_importersByName.TryGetValue(typeName, out Type? type))
            return TryCreate(type, out AssetImporter? importer) ? importer : null;
        return null;
    }

    private static string NormalizeExt(string ext)
        => ext.StartsWith('.') ? ext.ToLowerInvariant() : "." + ext.ToLowerInvariant();

    public static string GetComponentIcon(Component component) => GetComponentIcon(component.GetType());

    public static string GetComponentIcon(Type componentType)
    {
        for (Type? cur = componentType; cur != null && cur != typeof(object); cur = cur.BaseType)
            if (s_componentIcons.TryGetValue(cur, out string? icon)) return icon;
        return EditorIcons.PuzzlePiece;
    }

    public static IThumbnailGenerator? GetThumbnailGenerator(Type type)
    {
        if (s_thumbnailGenerators.TryGetValue(type, out IThumbnailGenerator? gen)) return gen;
        for (Type? t = type.BaseType; t != null && t != typeof(object); t = t.BaseType)
            if (s_thumbnailGenerators.TryGetValue(t, out gen)) return gen;
        return null;
    }

    /// <summary>
    /// The handler registered closest to <paramref name="assetType"/> in its inheritance chain.
    /// Specificity decides, not registration order, so an asset type that derives from another
    /// (Model from PrefabAsset) is not captured by the handler for its base just because that one was
    /// registered with a lower Order. Order still breaks ties between equally specific handlers.
    /// </summary>
    public static ISceneDropHandler? FindSceneDropHandler(Type? assetType) => FindSceneDropHandlers(assetType).FirstOrDefault();

    /// <summary>Every handler that takes <paramref name="assetType"/>, the closest first, then by Order.</summary>
    internal static IEnumerable<ISceneDropHandler> FindSceneDropHandlers(Type? assetType)
        => assetType == null ? [] : s_dropHandlers.Where(e => e.AssetType.IsAssignableFrom(assetType))
            .OrderBy(e => InheritanceDistance(assetType, e.AssetType)).Select(e => e.Handler);

    /// <summary>Steps from a type up to an ancestor. Interfaces rank below every class match.</summary>
    private static int InheritanceDistance(Type type, Type ancestor)
    {
        int steps = 0;
        for (Type? t = type; t != null; t = t.BaseType, steps++)
            if (t == ancestor) return steps;

        return ancestor.IsInterface ? int.MaxValue - 1 : int.MaxValue;
    }

    #endregion

    #region Settings

    /// <summary> Returns the registered settings instance of the specified type. If the registry has not been initialized, triggers initialization. Falls back to a transient default with a warning if the type is not registered. </summary>
    public static T GetSettings<T>() where T : ProjectSettingsBase
    {
        foreach (SettingsEntry entry in s_settingsEntries)
            if (entry.Instance is T t) return t;

        if (!s_initialized)
        {
            Initialize();
            foreach (SettingsEntry entry in s_settingsEntries)
                if (entry.Instance is T t) return t;
        }

        Debug.LogWarning($"Settings type {typeof(T).Name} not registered; returning a transient default.");
        return Activator.CreateInstance<T>();
    }

    /// <summary> Saves all registered project settings entries to YAML files in the project settings directory. </summary>
    public static void SaveSettings()
    {
        Project? project = Project.Current;
        if (project == null) return;
        Directory.CreateDirectory(project.ProjectSettingsPath);
        foreach (SettingsEntry entry in s_settingsEntries) SaveSettings(entry);
    }

    /// <summary> Saves the registered settings entry of the given type, if there is one. </summary>
    internal static void SaveSettings(Type type)
    {
        foreach (SettingsEntry entry in s_settingsEntries)
            if (entry.Type == type) { SaveSettings(entry); return; }
    }

    /// <summary> Saves a single settings entry to a YAML file named after the entry in the project settings directory. </summary>
    public static void SaveSettings(SettingsEntry entry)
    {
        Project? project = Project.Current;
        if (project == null) return;
        string path = Path.Combine(project.ProjectSettingsPath, $"{entry.Name}.yaml");
        try
        {
            EchoObject echo = Prowl.Echo.Serializer.Serialize(entry.Instance, TypeMode.Auto);
            string yaml = echo.WriteToYaml();
            if (File.Exists(path) && File.ReadAllText(path) == yaml) return;
            Packages.PackageJson.WriteAtomic(path, yaml);
        }
        catch (Exception ex) { Debug.LogError($"Failed to save settings '{entry.Name}': {ex.Message}"); }
    }

    /// <summary> Resets all settings entries to their defaults and loads saved values from disk. Called when a project is opened. </summary>
    public static void OnProjectOpened()
    {
        Preferences.OnProjectOpened();
        foreach (SettingsEntry entry in s_settingsEntries)
            entry.Instance.ResetToDefaults();
        LoadSettings();
    }

    private static void LoadSettings()
    {
        Project? project = Project.Current;
        if (project == null) return;
        foreach (SettingsEntry entry in s_settingsEntries)
        {
            string yamlPath = Path.Combine(project.ProjectSettingsPath, $"{entry.Name}.yaml");
            bool loaded = false;
            if (File.Exists(yamlPath))
            {
                try
                {
                    var serialized = EchoObject.ReadFromYaml(File.ReadAllText(yamlPath));
                    var data = (ProjectSettingsBase?)Prowl.Echo.Serializer.Deserialize(serialized, entry.Type);
                    if (data != null)
                    {
                        CopySettingsFields(data, entry.Instance);
                        loaded = true;
                    }
                }
                catch (Exception ex) { Debug.LogError($"Failed to load settings '{entry.Name}': {ex.Message}"); }
                if (!loaded) Utils.EditorUtils.KeepUnreadable(yamlPath);
            }
            if (!loaded) entry.Instance.ResetToDefaults();
            entry.Instance.Apply();
        }
    }

    internal static void CopySettingsFields(object source, object target)
    {
        Type type = source.GetType();
        foreach (FieldInfo field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
            field.SetValue(target, field.GetValue(source));
        foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            if (prop.CanRead && prop.CanWrite)
                prop.SetValue(target, prop.GetValue(source));
    }

    #endregion

    #region File Icons

    public static string GetFileIcon(string fileName) => GetFileIconForExtension(Path.GetExtension(fileName ?? ""));

    public static string GetFileIconForExtension(string extension)
        => !string.IsNullOrEmpty(extension) && s_fileIcons.TryGetValue(extension, out string? icon) ? icon : s_defaultFileIcon;

    public static void RegisterFileIcon(string extension, string icon)
    {
        if (string.IsNullOrEmpty(extension) || string.IsNullOrEmpty(icon)) return;
        s_fileIcons[extension] = icon;
    }

    public static void RegisterFileIcons(string icon, params string[] extensions)
    {
        foreach (string ext in extensions) RegisterFileIcon(ext, icon);
    }

    private static void RegisterBuiltInFileIcons()
    {
        RegisterFileIcons(EditorIcons.FileCode, ".cs", ".js", ".ts", ".py", ".lua");
        RegisterFileIcons(EditorIcons.WandMagicSparkles, ".shader", ".compute", ".glsl", ".hlsl", ".shadergraph");
        RegisterFileIcons(EditorIcons.FileImage,
            ".png", ".apng",
            ".jpg", ".jpeg", ".jpe", ".jfif",
            ".bmp", ".dib",
            ".gif",
            ".tga", ".icb", ".vda", ".vst",
            ".tif", ".tiff",
            ".webp",
            ".psd", ".psb",
            ".dds",
            ".exr",
            ".hdr", ".pic", ".rgbe",
            ".ico", ".cur",
            ".pnm", ".pbm", ".pgm", ".ppm", ".pam",
            ".dng", ".cr2", ".cr3", ".nef", ".nrw", ".arw", ".orf", ".rw2", ".raf", ".pef", ".srw");
        RegisterFileIcons(EditorIcons.FileVideo, ".mp4", ".avi", ".mkv", ".mov");
        RegisterFileIcons(EditorIcons.VectorSquare, ".fbx", ".obj", ".gltf", ".glb", ".dae", ".mesh");
        RegisterFileIcons(EditorIcons.Cubes, ".scene", ".prefab");
        RegisterFileIcons(EditorIcons.Palette, ".mat", ".material");
        RegisterFileIcons(EditorIcons.Gamepad, ".inputactions");
        RegisterFileIcons(EditorIcons.FilePdf, ".pdf");
        RegisterFileIcons(EditorIcons.FileLines, ".txt", ".md", ".log", ".json", ".xml", ".yaml", ".yml");
        RegisterFileIcons(EditorIcons.FileZipper, ".zip", ".rar", ".7z", ".tar", ".gz", ".prowlpackage");
        RegisterFileIcons(EditorIcons.Gear, ".exe", ".dll", ".so");
    }

    #endregion

    #region Double-Click

    public static void RegisterDoubleClickHandler(string extension, AssetDoubleClickHandler handler)
    {
        if (string.IsNullOrEmpty(extension) || handler == null) return;
        s_doubleClickHandlers[extension] = handler;
    }

    public static bool DispatchDoubleClick(string relativePath, Guid guid)
    {
        string ext = Path.GetExtension(relativePath ?? "").ToLowerInvariant();
        if (s_doubleClickHandlers.TryGetValue(ext, out AssetDoubleClickHandler? handler))
        {
            try { return handler(relativePath!, guid); }
            catch (Exception ex) { Debug.LogError($"EditorRegistries: double-click handler for {ext} threw: {ex.Message}"); }
        }
        return false;
    }

    /// <summary>Whether an asset that is not a <c>.prefab</c> opens through its own double click handler, as a model does.</summary>
    public static bool OpensOnItsOwn(Guid guid)
    {
        string ext = Path.GetExtension(EditorAssetBackend.Instance?.GetEntry(guid)?.Path ?? "").ToLowerInvariant();
        return ext != ".prefab" && s_doubleClickHandlers.ContainsKey(ext);
    }

    #endregion
}
