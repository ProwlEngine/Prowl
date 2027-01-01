// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Linq;

using Prowl.Echo;
using Prowl.Editor.GUI;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime;
namespace Prowl.Editor.Inspector;

/// <summary>
/// Inspector for managed and native plugins. Edits the per-platform import settings stored in the
/// plugin's .meta companion (see <see cref="PluginInfo.Keys"/>). Resolved via the marker
/// <see cref="PluginAsset"/> the importer produces.
/// </summary>
[CustomAssetEditor(typeof(PluginAsset))]
public class PluginAssetEditor : ImportSettingsEditor
{
    private enum PluginCpu
    {
        AnyCPU,
        [InspectorName("x64")] x64,
        [InspectorName("ARM64")] arm64
    }

    /// <summary>Which platforms a plugin ships to feeds the build, so a change has to reach the
    /// compiler as well as the asset database.</summary>
    protected override bool ApplyState(AssetEntry entry, EngineObject? asset)
    {
        if (!base.ApplyState(entry, asset)) return false;
        ScriptAssemblyManager.RequestRecompile();
        return true;
    }

    public override void OnGUI(Paper paper, string id, AssetEntry entry, EngineObject? asset)
    {
        if (Project.Current == null) return;

        string absPath = Project.Current.GetAbsolutePath(entry.Path);
        string metaPath = MetaFile.GetMetaPath(absPath);
        if (!File.Exists(metaPath) || !File.Exists(absPath)) return;

        bool isNative = !Path.GetExtension(absPath).Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || !PluginScanner.IsManagedAssembly(absPath);
        bool underEditor = entry.Path.Split('/', '\\').Any(s => s.Equals("Editor", StringComparison.OrdinalIgnoreCase));

        Origami.Header(paper, $"{id}_hdr", $"{EditorIcons.PuzzlePiece}  {(isNative ? "Native" : "Managed")} Plugin").Show();
        Origami.Label(paper, $"{id}_file", $"File: {Path.GetFileName(absPath)}").Show();

        // Read once and kept live per asset by the base, defaults already merged in.
        EchoObject s = Settings(entry);

        paper.Box($"{id}_sp1").Height(6);
        Origami.Header(paper, $"{id}_settings_hdr", $"{EditorIcons.Gear}  Plugin Settings").Underline().Show();

        if (underEditor)
            Origami.Label(paper, $"{id}_eonote", "In an Editor/ folder: always editor-only.").Show();

        EditorGUI.SettingsToggle(paper, $"{id}_eo", "Editor Only", Bool(s, PluginInfo.Keys.EditorOnly) || underEditor,
            v => s[PluginInfo.Keys.EditorOnly] = new EchoObject(v), separator: false,
            tooltip: "Only load this plugin inside the editor and leave it out of player builds.");

        if (!isNative)
        {
            EditorGUI.SettingsToggle(paper, $"{id}_auto", "Auto Referenced", Bool(s, PluginInfo.Keys.AutoReferenced),
                v => s[PluginInfo.Keys.AutoReferenced] = new EchoObject(v), separator: false,
                tooltip: "Let scripts use this plugin automatically without listing it in an assembly definition.");

            EditorGUI.SettingsToggle(paper, $"{id}_aot", "Keep Whole in Native AOT", Bool(s, PluginInfo.Keys.KeepWholeInNativeAot),
                v => s[PluginInfo.Keys.KeepWholeInNativeAot] = new EchoObject(v), separator: false,
                tooltip: "Keep everything in this plugin in Native AOT builds so saved data and components inside it still load. Turn off if an unused part fails the build or adds too much size.");
        }

        paper.Box($"{id}_sp2").Height(6);
        Origami.Header(paper, $"{id}_plat_hdr", "Platforms").Show();

        bool anyPlatform = Bool(s, PluginInfo.Keys.AnyPlatform);
        string anyPlatformTooltip = isNative
            ? "Include this plugin for the platform its file type belongs to (.dll for Windows, .so for Linux, .dylib for macOS)."
            : "Include this plugin in builds for every platform.";
        EditorGUI.SettingsToggle(paper, $"{id}_any", "Any Platform", anyPlatform,
            v => Choose(s, PluginInfo.Keys.AnyPlatform, new EchoObject(v)), separator: false,
            tooltip: anyPlatformTooltip);

        if (!anyPlatform)
        {
            PlatformToggle(paper, $"{id}_win", "Windows", s, PluginInfo.Keys.Windows);
            PlatformToggle(paper, $"{id}_lin", "Linux", s, PluginInfo.Keys.Linux);
            PlatformToggle(paper, $"{id}_mac", "macOS", s, PluginInfo.Keys.MacOS);
        }

        if (isNative)
        {
            PluginCpu cpu = ParseCpu(s.TryGet(PluginInfo.Keys.Cpu, out EchoObject? c) ? c.StringValue : "x64");
            EditorGUI.EnumRow(paper, $"{id}_cpu", "CPU", cpu,
                v => Choose(s, PluginInfo.Keys.Cpu, new EchoObject(v.ToString())),
                tooltip: "CPU architecture this native plugin was built for.");
        }

        paper.Box($"{id}_sp3").Height(8);
        DrawApplyRevertBar(paper, id, entry, asset);
    }

    private static void PlatformToggle(Paper paper, string id, string label, EchoObject s, string key)
        => EditorGUI.SettingsToggle(paper, id, label, Bool(s, key), v => Choose(s, key, new EchoObject(v)),
            separator: false, tooltip: $"Include this plugin in {label} builds.");

    // A platform or CPU set here wins over what a runtimes folder implies, even when it matches the defaults.
    private static void Choose(EchoObject s, string key, EchoObject value)
    {
        s[key] = value;
        s[PluginInfo.Keys.PlatformChosen] = new EchoObject(true);
    }

    private static bool Bool(EchoObject s, string key) => s.TryGet(key, out EchoObject? t) && t.BoolValue;

    private static PluginCpu ParseCpu(string raw) => raw.ToLowerInvariant() switch
    {
        "arm64" => PluginCpu.arm64,
        "anycpu" => PluginCpu.AnyCPU,
        _ => PluginCpu.x64,
    };
}
