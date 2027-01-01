using System;

using Prowl.Echo;

namespace Prowl.Editor.Importers;

/// <summary>
/// Attribute to register an importer for specific file extensions.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public class ImporterForAttribute : Attribute
{
    public string[] Extensions { get; }
    public ImporterForAttribute(params string[] extensions) => Extensions = extensions;
}

/// <summary>
/// Base class for all asset importers. Each importer handles specific file types
/// and converts raw files into runtime EngineObjects via the ImportContext.
/// </summary>
public abstract class AssetImporter
{
    /// <summary>Version number for cache invalidation. Bump when import logic changes.</summary>
    public abstract int Version { get; }

    /// <summary>
    /// Import a raw asset file. Push results into ctx via SetMainAsset/AddSubAsset.
    /// </summary>
    /// <returns>True if import succeeded.</returns>
    public abstract bool Import(ImportContext ctx);

    /// <summary>
    /// Returns default settings for this importer type. Override to provide defaults.
    /// </summary>
    public virtual EchoObject? DefaultSettings() => null;

    /// <summary>Brings settings read from an older <c>.meta</c> up to date, before defaults are merged in.</summary>
    public virtual void UpgradeSettings(EchoObject settings) { }

    /// <summary>
    /// When true, files handled by this importer are not real runtime assets and are excluded from
    /// build packaging (e.g. scripts, plugins, assembly definitions). Plugins are still shipped, but
    /// through the dedicated plugin pipeline rather than the asset manifest.
    /// </summary>
    public virtual bool IsEditorOnlyAsset => false;

    /// <summary>
    /// Whether files this importer handles get a <c>.meta</c> file, to keep their GUID and import settings. A file
    /// without one always imports with the default settings, and is tracked under a GUID derived from its path (or, in
    /// a package, the one installing the package gives it), which every machine works out the same. That GUID follows
    /// renames the editor sees, but not one made while it is closed or arriving through version control, which breaks
    /// references to the file. So false suits an importer without per-file settings whose files are found by path or
    /// rarely move, such as one claiming a common extension like <c>.json</c>, where a <c>.meta</c> beside every file
    /// would be clutter. Changing this keeps every file's GUID: a file that gets a <c>.meta</c> later gets the one it is
    /// tracked under, and a <c>.meta</c> that already exists is always used.
    /// </summary>
    public virtual bool UsesMetaFile => true;

    /// <summary>
    /// How the source file holds the asset when it is the asset itself written by Echo, which is what lets an edit
    /// made in memory be saved back to it. None for a file imported from any other format.
    /// </summary>
    public virtual EchoSource Source => EchoSource.None;
}

public enum EchoSource { None, Text, Binary }
