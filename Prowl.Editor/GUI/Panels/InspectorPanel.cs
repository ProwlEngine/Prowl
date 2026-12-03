using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;

using Prowl.Echo;
using Prowl.Editor.Core;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.Importers;
using Prowl.Editor.Inspector;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;
using Prowl.Vector.Geometry;

using Color = System.Drawing.Color;
namespace Prowl.Editor.GUI.Panels;

public class InspectorPanel : DockPanel
{
    [MenuItem("Window/General/Inspector", priority: 3)]
    static void Open() => EditorApplication.Instance?.OpenPanel<InspectorPanel>();

    public override string Title => Loc.Get("panel.inspector");
    public override string Icon => EditorIcons.Sliders;
    private bool _subscribed;
    private Rect _viewportRect;
    private readonly GameObjectInspector.ComponentLayout _componentLayout = new();

    public override bool SerializeState(System.Text.Json.Nodes.JsonObject state)
    {
        // Selection is global, so the Inspector is the natural owner of its persistence.
        // Only GameObjects round-trip here arbitrary objects (assets, etc.) would need
        // their own addressing scheme and currently aren't stable enough to restore.
        var arr = new System.Text.Json.Nodes.JsonArray();
        foreach (GameObject go in Selection.GetSelected<GameObject>())
            arr.Add(go.Identifier.ToString());
        if (arr.Count == 0) return false;
        state["selection"] = arr;
        return true;
    }

    public override void RestoreState(System.Text.Json.Nodes.JsonObject state)
    {
        if (state["selection"] is not System.Text.Json.Nodes.JsonArray arr) return;

        Scene scene = EditorSceneManager.EditedWorld;
        if (scene.IsNotValid()) return;

        bool first = true;
        foreach (JsonNode? node in arr)
        {
            string? guidStr = node?.GetValue<string>();
            if (!Guid.TryParse(guidStr, out Guid guid)) continue;
            GameObject? go = scene.FindObject<GameObject>(guid);
            if (go.IsNotValid()) continue;

            if (first) { Selection.Select(go); first = false; }
            else Selection.AddToSelection(go);
        }
    }

    private static bool IsFolderSelection(object? obj)
        => obj is ContentItem ci && ci.IsFolder;

    public override void OnClosed()
    {
        if (_subscribed)
        {
            EditorApplication.PlayModeRequested -= OnPlayModeRequested;
            _subscribed = false;
        }
    }

    // The asset editor drawn last frame, so navigating away can offer to apply what it holds. Kept as a
    // triple because Apply and Revert need the same entry and asset the editor was drawn against.
    private AssetImporterEditor? _openEditor;
    private AssetEntry? _openEntry;
    private EngineObject? _openAsset;

    // The asset editor drawn this frame, which gets to draw over the inspector after the scroll view.
    private AssetImporterEditor? _overlayEditor;

    // What the inspector was showing, and whether the unapplied-changes prompt is up. While it is, the
    // selection change is held: the inspector keeps drawing the asset the prompt is about, so the choice
    // is made against what is on screen rather than behind a dialog for something already gone.
    private object? _openInspectable;
    private bool _promptOpen;

    /// <summary>The asset GUID <paramref name="active"/> inspects, or empty when it is not an asset.</summary>
    private static Guid InspectedAssetGuid(object? active)
    {
        if (active is not ContentItem item || item.IsFolder) return Guid.Empty;
        if (item.Guid != Guid.Empty) return item.Guid;
        return EditorAssetBackend.Instance?.GetEntry(item.RelativePath)?.Guid ?? Guid.Empty;
    }

    /// <summary>
    /// Raises the Apply/Revert prompt when the inspector moves off an asset whose editor still holds
    /// unwritten changes. Whether anything is pending is measured by diffing the editor's state against
    /// what was last written, so this cannot fire on an asset that was merely looked at.
    /// </summary>
    /// <summary>True when the prompt was raised, meaning the caller must keep showing the old asset.</summary>
    private bool PromptIfLeavingUnappliedEdits(Guid nowInspecting)
    {
        if (_openEditor == null || _openEntry == null) return false;
        if (_openEntry.Guid == nowInspecting) return false; // still on it

        AssetImporterEditor editor = _openEditor;
        AssetEntry entry = _openEntry;
        EngineObject? asset = _openAsset;
        _openEditor = null; _openEntry = null; _openAsset = null;

        if (!editor.HasPendingChanges(entry, asset)) return false;

        // Navigating away has already happened by the time this is asked, so dismissing it has to
        // mean something: it reverts, the same as the button does.
        RaiseUnappliedPrompt(editor, entry, asset, onResolved: null, cancellable: false);
        return true;
    }

    /// <summary>
    /// Raises the Apply/Revert choice for an editor holding unwritten changes.
    /// </summary>
    /// <param name="onResolved">Run once the user has chosen, for a caller that is waiting on the answer.</param>
    /// <param name="cancellable">
    /// Offers a way out that leaves the changes exactly as they are. For a prompt that is holding
    /// something up rather than reacting to something that has already happened, since backing out of
    /// pressing play should not be the same as throwing away what is in the inspector.
    /// </param>
    private void RaiseUnappliedPrompt(AssetImporterEditor editor, AssetEntry entry, EngineObject? asset,
        Action? onResolved, bool cancellable)
    {
        _promptOpen = true;

        string name = Path.GetFileName(entry.Path);
        DialogModal dialog = Origami.Dialog(Loc.Get("dialog.unapplied_settings"),
            p => Origami.Label(p, "insp_unapplied_msg", Loc.Get("dialog.unapplied_settings_body", new { name })).Show());

        dialog.CloseOnEscape = true;
        dialog.CloseOnBackdrop = false;

        dialog.OnDismissed = _ =>
        {
            _promptOpen = false;

            // Escaping a prompt that is holding something up means "not now", so it leaves both the
            // changes and whatever was waiting alone.
            if (!cancellable)
                editor.RevertPendingChanges(entry, asset);
        };

        dialog.Button(Loc.Get("dialog.apply"),
                () =>
                {
                    _promptOpen = false;
                    editor.ApplyPendingChanges(entry, asset);
                    Modal.Pop();
                    onResolved?.Invoke();
                }, OrigamiVariant.Primary)
            .Button(Loc.Get("dialog.revert"),
                () =>
                {
                    _promptOpen = false;
                    editor.RevertPendingChanges(entry, asset);
                    Modal.Pop();
                    onResolved?.Invoke();
                });

        if (cancellable)
            dialog.Button(Loc.Get("common.cancel"), () => { _promptOpen = false; Modal.Pop(); });
    }

    /// <summary>
    /// Holds a play mode transition while the inspector has edits nobody has decided about.
    /// </summary>
    /// <remarks>
    /// Both sides of a play session drop every loaded asset instance, so that a session starts from
    /// what is on disk and cannot leave anything behind. Unwritten inspector edits live in those
    /// instances, so without this they would go with them, and the only sign would be an inspector
    /// that quietly reads differently afterwards.
    /// </remarks>
    private void OnPlayModeRequested(PlayModeRequest request)
    {
        if (_promptOpen)
        {
            request.Defer("a choice about unapplied changes");
            return;
        }

        if (_openEditor == null || _openEntry == null) return;
        if (!_openEditor.HasPendingChanges(_openEntry, _openAsset)) return;

        AssetImporterEditor editor = _openEditor;
        AssetEntry entry = _openEntry;
        EngineObject? asset = _openAsset;
        bool entering = request.Entering;

        request.Defer($"unapplied changes to '{Path.GetFileName(entry.Path)}'");

        // Asking again rather than resuming a held transition: the answer runs every handler afresh,
        // so a second panel with something outstanding gets its turn instead of being skipped.
        RaiseUnappliedPrompt(editor, entry, asset,
            onResolved: () =>
            {
                if (entering) EditorApplication.RequestPlayMode();
                else EditorApplication.RequestExitPlayMode();
            },
            cancellable: true);
    }

    public override void OnGUI(Paper paper, float width, float height)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        if (!_subscribed)
        {
            EditorApplication.PlayModeRequested += OnPlayModeRequested;
            _subscribed = true;
        }

        _overlayEditor = null;
        paper.Box("insp_drop_viewport")
            .PositionType(PositionType.SelfDirected).Position(0, 0).Size(width, height)
            .IsNotInteractable()
            .OnPostLayout((_, rect) => _viewportRect = rect);

        Origami.ScrollView(paper, "insp_scroll", width, height).Padding(0, 0, 0, 0).Body(() =>
        {
            // Determine what to inspect: current selection, unless it's a folder
            object? active = Selection.ActiveObject;
            if (active == null || (active is EngineObject disposable && disposable.IsDisposed))
            {
                DrawEmpty(paper, font);
                return;
            }

            // Leaving an asset whose import settings were edited but not applied: offer to write them or
            // put them back. The selection change is queued while the prompt is up - the inspector keeps
            // drawing the asset in question so the choice is made against what is actually on screen.
            if (_promptOpen)
            {
                if (_openInspectable != null) active = _openInspectable;
            }
            else if (PromptIfLeavingUnappliedEdits(InspectedAssetGuid(active)))
            {
                active = _openInspectable ?? active;
            }
            else
            {
                _openInspectable = active;
            }

            // Draw based on type GameObject has its own header
            if (active is GameObject gameObject)
            {
                var gos = Selection.GetSelected<GameObject>().ToList();
                if (gos.Count > 1)
                    GameObjectInspector.DrawMulti(paper, font, gos);
                else
                    GameObjectInspector.Draw(paper, font, gameObject, _viewportRect, _componentLayout);
            }
            else
            {
                if (active is ContentItem contentItem)
                {
                    DrawAssetHeader(paper, font, contentItem);
                    EditorGUI.Divider(paper, "insp_sep_header");
                    paper.Box("insp_sep_gap").Height(Origami.Current.Metrics.PaddingLarge).IsNotInteractable();
                    DrawAssetInspector(paper, font, contentItem);
                }
                else
                {
                    // In place of a header, the gap the theme puts between sections.
                    paper.Box("insp_top").Height(Origami.Current.Metrics.SpacingLarge).IsNotInteractable();

                    if (active is ConsoleLogSelection logEntry)
                        DrawConsoleLogInspector(paper, font, logEntry);
                    else if (active is EngineObject engineObj)
                        DrawEngineObjectInspector(paper, font, engineObj);
                    else
                        DrawGenericInspector(paper, font, active);
                }
            }

            // Multi-selection summary (GameObjects already get a full multi-object inspector above)
            if (Selection.Count > 1 && active is not GameObject)
            {
                Origami.Header(paper, "insp_h_multi", Loc.Get("inspector.selection")).Underline().Show();
                Origami.Label(paper, "insp_multi_count", $"{Selection.Count} {Loc.Get("inspector.objects_selected")}").Show();

                for (int i = 0; i < Selection.Count && i < 20; i++)
                {
                    object obj = Selection.Selected[i];
                    string name = obj switch
                    {
                        ContentItem ci => $"{(ci.IsFolder ? EditorIcons.Folder : GetExtensionIcon(Path.GetExtension(ci.Name).ToLowerInvariant()))} {ci.Name}",
                        EngineObject eo => $"{EditorIcons.Cube} {eo.Name}",
                        _ => obj.ToString() ?? Loc.Get("inspector.unknown")
                    };
                    Origami.Label(paper, $"insp_sel_{i}", name).Show();
                }

                if (Selection.Count > 20)
                    Origami.Label(paper, "insp_more", Loc.Get("inspector.and_more", new { count = Selection.Count - 20 })).Show();
            }

            paper.Box("insp_bottom_pad").Height(20);
        });

        // Drag a script (.cs) from the Project panel onto the inspector to add it as a component.
        DrawScriptComponentDropZone(paper, font, width, height);

        try { _overlayEditor?.OnPanelOverlay(paper, "insp_asset_overlay", width, height); }
        catch (Exception ex)
        {
            Runtime.Debug.LogError($"[Inspector] Asset editor overlay threw and was skipped: {ex.Message}");
        }
    }

    /// <summary>
    /// While GameObjects are selected and `.cs` script assets are being dragged:
    /// single-object selections highlight the inspector border while <see cref="GameObjectInspector"/>
    /// shows the unified component insertion line; multi-object selections show a full-panel drop overlay.
    /// Component types are resolved and validated on drop so hover frames stay cheap.
    /// </summary>
    private void DrawScriptComponentDropZone(Paper paper, Scribe.FontFile font, float width, float height)
    {
        if (!DragDrop.IsDragging && !DragDrop.IsDropFrame) return;
        if (DragDrop.Payload is not AssetDragPayload payload) return;
        if (!ScriptComponentResolver.IsScriptAsset(payload) || ModelEditingMode.IsEditing) return;
        if (Selection.ActiveObject is not GameObject) return;

        var gos = Selection.GetSelected<GameObject>().Where(g => g.IsValid()).ToList();
        if (gos.Count == 0) return;

        if (gos.Count == 1)
        {
            // GameObjectInspector takes the drop itself so the script lands in the slot under the pointer;
            // here we only frame the panel while the pointer is over it.
            if (DragDrop.IsDragging && _viewportRect.Size.X > 0 && _viewportRect.Size.Y > 0 && _viewportRect.Contains(paper.PointerPos))
            {
                paper.Box("insp_script_drop_border")
                    .PositionType(PositionType.SelfDirected).Position(0, 0).Size(width, height)
                    .Layer(Layer.Overlay)
                    .IsNotInteractable()
                    .BackgroundColor(Color.FromArgb(14, EditorTheme.Purple400))
                    .BorderColor(EditorTheme.Purple400).BorderWidth(2).Rounded(Origami.Current.Metrics.ContainerRounding);
            }
            return;
        }

        using (paper.Box("insp_script_drop")
            .PositionType(PositionType.SelfDirected).Position(0, 0).Size(width, height)
            .Layer(Layer.Overlay)
            .BackgroundColor(Color.FromArgb(38, EditorTheme.Purple400))
            .BorderColor(EditorTheme.Purple400).BorderWidth(2).Rounded(Origami.Current.Metrics.ContainerRounding)
            .Enter())
        {
            paper.Box("insp_script_drop_lbl")
                .Width(UnitValue.Stretch()).Height(UnitValue.Stretch()).IsNotInteractable()
                .Text($"{EditorIcons.Plus}  {Loc.Get("inspector.add_component")}: {payload.DisplayName}", font)
                .TextColor(EditorTheme.Purple400)
                .FontSize(EditorTheme.FontSize).Alignment(TextAlignment.MiddleCenter);

            // Complete the drop: resolve and add valid components once on release.
            if (paper.IsParentHovered && !DragDrop.IsDragging)
            {
                IReadOnlyList<Type> componentTypes = ScriptComponentResolver.ResolveAddableComponentTypes(payload, gos);
                if (componentTypes.Count > 0)
                    GameObjectInspector.AddComponentsWithUndo(gos, componentTypes);
                DragDrop.EndDrag();
            }
        }
    }

    private static void DrawEmpty(Paper paper, Scribe.FontFile font)
    {
        paper.Box("insp_empty").Height(80)
            .Text(Loc.Get("inspector.nothing_selected"), font)
            .TextColor(EditorTheme.Ink300)
            .FontSize(EditorTheme.FontSize)
            .Alignment(TextAlignment.MiddleCenter);

        paper.Box("insp_hint").Height(30)
            .Text(Loc.Get("inspector.nothing_selected_hint"), font)
            .TextColor(EditorTheme.Ink300)
            .FontSize(EditorTheme.FontSizeSmall)
            .Alignment(TextAlignment.MiddleCenter);
    }

    private static void DrawAssetHeader(Paper paper, Scribe.FontFile font, ContentItem ci)
    {
        string icon = ci.IsFolder ? EditorIcons.Folder : GetExtensionIcon(Path.GetExtension(ci.Name).ToLowerInvariant());
        string name = ci.Name;
        string typeName = ci.IsFolder ? Loc.Get("inspector.folder") : ci.TypeLabel;

        OrigamiMetrics m = Origami.Current.Metrics;
        using (paper.Row("insp_header")
            .Height(56).Padding(m.PaddingLarge, m.PaddingLarge, 0, 0).Gap(10)
            .Enter())
        {
            // Large icon
            paper.Box("insp_h_icon")
                .Width(36).Height(36).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne)
                .BackgroundColor(EditorTheme.Hover)
                .Rounded(EditorTheme.Roundness)
                .Text(icon, font)
                .TextColor(EditorTheme.Purple400)
                .FontSize(18f)
                .Alignment(TextAlignment.MiddleCenter);

            using (paper.Column("insp_h_info").Height(UnitValue.Auto).Gap(2)
                .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
            {
                paper.Box("insp_h_name")
                    .Height(22)
                    .Text(name, font)
                    .TextColor(EditorTheme.Ink500)
                    .FontSize(EditorTheme.FontSize)
                    .Alignment(TextAlignment.MiddleLeft);

                paper.Box("insp_h_type")
                    .Height(18)
                    .Text(typeName, font)
                    .TextColor(EditorTheme.Ink400)
                    .FontSize(EditorTheme.FontSizeSmall)
                    .Alignment(TextAlignment.MiddleLeft);
            }
        }
    }

    private void DrawAssetInspector(Paper paper, Scribe.FontFile font, ContentItem item)
    {
        if (item.IsFolder)
        {
            DrawFolderInfo(paper, font, item);
            return;
        }

        EditorAssetBackend? db = EditorAssetBackend.Instance;
        if (db == null) return;

        // Sub-asset: show read-only view with Extract button
        if (item.IsSubAsset)
        {
            DrawSubAssetInspector(paper, font, item, db);
            return;
        }

        AssetEntry? entry = db.GetEntry(item.RelativePath);

        // A file in a locked package is shown as it is; its settings and fields can't change until the package is unlocked.
        bool locked = AssetWriteGuard.IsReadOnly(item.RelativePath, out string lockReason);
        if (locked) DrawLockedPackageNote(paper, item.RelativePath, lockReason);
        // Unlocked, a GitHub package takes edits, but they stay on this computer; said quietly where the editing happens.
        else if (Packages.PackageManager.Instance?.FindContaining(item.RelativePath) is { Source: Packages.PackageSource.GitHub, IsLocked: false } unlocked)
            DrawLocalEditsNote(paper, unlocked);

        // Check for custom asset editor
        if (entry?.MainAssetType != null)
        {
            AssetImporterEditor? assetEditor = EditorRegistries.GetAssetEditor(entry);
            if (assetEditor != null)
            {
                Asset? asset = Runtime.AssetDatabase.Get(item.Guid != Guid.Empty ? item.Guid : entry.Guid);

                // Remembered so moving off this asset can still reach its editor to apply or revert.
                _openEditor = assetEditor;
                _openEntry = entry;
                _openAsset = asset;

                _overlayEditor = assetEditor;
                if (locked) Origami.BeginReadOnly();
                try { assetEditor.OnGUI(paper, "insp_asset_editor", entry, asset); }
                catch (Exception ex)
                {
                    Runtime.Debug.LogError($"[Inspector] Asset editor for {entry.MainAssetType.Name} threw and was skipped: {ex.Message}");
                }
                finally { if (locked) Origami.EndReadOnly(); }
                return;
            }
        }

        // No editor is registered for this type, so show what the asset actually holds before its
        // file metadata. Without this a custom EngineObject asset shows only its path and guid, and
        // every field on it needs a hand-written editor before it can be seen or edited at all.
        DrawAssetFieldsFallback(paper, item, entry);

        // Generic asset info
        Origami.Header(paper, "insp_h_asset", Loc.Get("inspector.asset_info")).Show();

        Origami.Label(paper, "insp_path", $"{Loc.Get("inspector.path")}: {item.RelativePath}").Show();

        if (entry != null)
        {
            Origami.Label(paper, "insp_guid", $"{Loc.Get("inspector.guid")}: {entry.Guid}").Show();
            Origami.Label(paper, "insp_importer", $"{Loc.Get("inspector.importer")}: {entry.ImporterType}").Show();

            if (entry.MainAssetType != null)
                Origami.Label(paper, "insp_maintype", $"{Loc.Get("inspector.type")}: {entry.MainAssetType.Name}").Show();

            // Last modified
            DateTime lastMod = new DateTime(entry.LastModifiedTicks, DateTimeKind.Utc).ToLocalTime();
            Origami.Label(paper, "insp_lastmod", $"{Loc.Get("inspector.modified")}: {lastMod:yyyy-MM-dd HH:mm:ss}").Show();

            // Dependencies
            if (entry.Dependencies.Length > 0)
            {
                Origami.Separator(paper, "insp_sep_deps").Show();
                Origami.Header(paper, "insp_h_deps", $"{Loc.Get("inspector.dependencies")} ({entry.Dependencies.Length})").Show();
                for (int i = 0; i < entry.Dependencies.Length && i < 20; i++)
                {
                    Guid depGuid = entry.Dependencies[i];
                    DrawAssetLink(paper, font, $"insp_dep_{i}", depGuid, db);
                }
            }

            // Dependents (who references this asset)
            IReadOnlySet<Guid> dependents = db.Dependencies.GetDependents(entry.Guid);
            if (dependents.Count > 0)
            {
                Origami.Separator(paper, "insp_sep_refs").Show();
                Origami.Header(paper, "insp_h_refs", $"{Loc.Get("inspector.used_by")} ({dependents.Count})").Show();
                int count = 0;
                foreach (Guid depGuid in dependents)
                {
                    if (count >= 20) break;
                    DrawAssetLink(paper, font, $"insp_ref_{count}", depGuid, db);
                    count++;
                }
            }
        }

        // Import Settings
        if (entry != null && Project.Current != null)
        {
            string absPath = Project.Current.GetAbsolutePath(entry.Path);
            string metaPath = MetaFile.GetMetaPath(absPath);

            if (File.Exists(metaPath))
            {
                AssetImporter? importer = EditorRegistries.CreateImporterByName(entry.ImporterType);

                if (importer != null)
                {
                    Guid guid = entry.Guid;
                    EchoObject? settings = ImportSettingsEditor.Pending(guid);
                    if (settings != null && settings.TagType == Echo.EchoType.Compound)
                    {
                        Origami.Header(paper, "insp_h_settings", $"{EditorIcons.Gear}  {Loc.Get("inspector.import_settings")}").Underline().Show();
                        if (locked) Origami.BeginReadOnly();
                        try
                        {

                        foreach (KeyValuePair<string, EchoObject> kvp in settings.Tags.ToList())
                        {
                            string key = kvp.Key;
                            EchoObject val = kvp.Value;

                            switch (val.TagType)
                            {
                                case Echo.EchoType.Bool:
                                    Origami.Checkbox(paper, $"insp_set_{key}", val.BoolValue,
                                            v => SetImportSetting(guid, key, new EchoObject(v)))
                                        .LabelRight(PropertyGridUtils.NicifyName(key)).Show();
                                    break;

                                case Echo.EchoType.Int:
                                    EditorGUI.Row(paper, $"insp_set_{key}", PropertyGridUtils.NicifyName(key), () =>
                                        Origami.NumericField<int>(paper, $"insp_set_{key}_v", val.IntValue,
                                            v => SetImportSetting(guid, key, new EchoObject(v))).Show());
                                    break;

                                case Echo.EchoType.Float:
                                    EditorGUI.Row(paper, $"insp_set_{key}", PropertyGridUtils.NicifyName(key), () =>
                                        Origami.NumericField<float>(paper, $"insp_set_{key}_v", val.FloatValue,
                                            v => SetImportSetting(guid, key, new EchoObject(v))).Show());
                                    break;

                                case Echo.EchoType.String:
                                    EditorGUI.Row(paper, $"insp_set_{key}", PropertyGridUtils.NicifyName(key), () =>
                                        Origami.TextField(paper, $"insp_set_{key}_v", val.StringValue,
                                            v => SetImportSetting(guid, key, new EchoObject(v))).CommitOnEnter().Show());
                                    break;
                            }
                        }

                        // Save & Reimport button
                        paper.Box("insp_set_sp").Height(4);
                        Origami.Button(paper, "insp_set_save", $"{EditorIcons.FloppyDisk}  {Loc.Get("inspector.save_and_reimport")}",
                            () => SaveImportSettings(db, guid, metaPath)).Width(150).Show();
                        }
                        finally { if (locked) Origami.EndReadOnly(); }
                    }
                }
            }
        }

        // Reimport button
        Origami.Separator(paper, "insp_sep_actions").Show();
        if (entry != null)
        {
            Origami.Button(paper, "insp_reimport", $"{EditorIcons.ArrowsRotate}  {Loc.Get("inspector.reimport")}", () => db.Reimport(entry.Guid)).Show();
        }
    }

    internal static void SetImportSetting(Guid guid, string key, EchoObject value)
    {
        Undo.RegisterImporterUndo(guid, "Change Import Settings");
        if (ImportSettingsEditor.Pending(guid) is EchoObject settings) settings[key] = value;
    }

    private static void DrawLocalEditsNote(Paper paper, Packages.InstalledPackage package)
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        using (paper.Row("insp_pkg_local").Height(UnitValue.Auto).MinHeight(m.RowHeight)
            .Margin(m.PaddingLarge, m.PaddingLarge, m.Spacing, m.Spacing)
            .Padding(m.Padding, m.Padding, m.SpacingSmall, m.SpacingSmall).Gap(m.Padding)
            .Rounded(m.SmallRounding).BackgroundColor(EditorTheme.Neutral300).Enter())
        {
            paper.Box("insp_pkg_local_i").Width(14).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                .Text(EditorIcons.LockOpen, EditorTheme.DefaultFont!).TextColor(PackageManagerPanel.UnlockedGitHubColor)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);
            paper.Box("insp_pkg_local_t").Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                .Text(Loc.Get("inspector.local_edits_note", new { name = package.Title }), EditorTheme.DefaultFont!).TextColor(EditorTheme.Ink400)
                .FontSize(EditorTheme.FontSizeSmall).Wrap(Scribe.TextWrapMode.Wrap).Alignment(TextAlignment.MiddleLeft);
            Origami.IconButton(paper, "insp_pkg_local_open", EditorIcons.Cubes, () => PackageManagerPanel.Reveal(package.Name))
                .Small().Ghost().Tooltip(Loc.Get("project.open_in_package_manager")).Show();
        }
    }

    // The banner above a protected package file: why nothing can be edited, and the one step that changes that. A
    // file protected for another reason than its package's lock (the package files can't be read, say) gives that reason.
    private static void DrawLockedPackageNote(Paper paper, string relativePath, string reason)
    {
        Packages.PackageManager? manager = Packages.PackageManager.Instance;
        Packages.InstalledPackage? package = manager?.FindContaining(relativePath);
        // Protected while package changes are paused or blocked, the reason is that, not the package's own lock.
        Packages.PackageBlock block = manager?.Block ?? Packages.PackageBlock.None;
        bool stopped = PackageManagerPanel.ChangesStopped(block);
        string text = package is { IsLocked: true } && !stopped ? Loc.Get("inspector.locked_package_note", new { name = package.Title }) : reason;
        OrigamiMetrics m = Origami.Current.Metrics;
        using (paper.Row("insp_pkg_locked").Height(UnitValue.Auto).MinHeight(m.RowHeight)
            .Margin(m.PaddingLarge, m.PaddingLarge, m.Spacing, m.Spacing)
            .Padding(m.Padding, m.Padding, m.SpacingSmall, m.SpacingSmall).Gap(m.Padding)
            .Rounded(m.SmallRounding).BackgroundColor(EditorTheme.Neutral300).Enter())
        {
            paper.Box("insp_pkg_locked_i").Width(14).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                .Text(stopped ? PackageManagerPanel.BlockIcon(block) : EditorIcons.Lock, EditorTheme.DefaultFont!)
                .TextColor(stopped ? PackageManagerPanel.BlockColor(block) : EditorTheme.Ink400)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);
            paper.Box("insp_pkg_locked_t").Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable()
                .Text(text, EditorTheme.DefaultFont!).TextColor(EditorTheme.Ink400)
                .FontSize(EditorTheme.FontSizeSmall).Wrap(Scribe.TextWrapMode.Wrap).Alignment(TextAlignment.MiddleLeft);
            if (package != null)
            {
                if (package.IsLocked)
                {
                    // Any change to the package, or package changes being blocked, holds the button; only the unlock
                    // itself says it is unlocking.
                    string? blocked = PackageManagerPanel.LockChangeBlocked(package);
                    bool unlocking = ProjectPanel.IsUnlocking(package);
                    Origami.Button(paper, "insp_pkg_locked_unlock", ProjectPanel.UnlockButtonLabel(package), () => ProjectPanel.UnlockPackage(package))
                        .Small().Outline().LeadingIcon(EditorIcons.LockOpen).Disabled(blocked != null).Loading(unlocking)
                        .Tooltip(blocked != null && !unlocking ? blocked : "").Show();
                }
                Origami.IconButton(paper, "insp_pkg_locked_open", EditorIcons.Cubes, () => PackageManagerPanel.Reveal(package.Name))
                    .Small().Ghost().Tooltip(Loc.Get("project.open_in_package_manager")).Show();
            }
        }
    }

    internal static void SaveImportSettings(EditorAssetBackend db, Guid guid, string metaPath)
    {
        if (ImportSettingsEditor.Pending(guid) is not EchoObject settings || !File.Exists(metaPath)) return;
        if (db.GetEntry(guid) is { } entry && AssetWriteGuard.IsReadOnly(entry.Path, out string reason))
        {
            Runtime.Debug.LogWarning($"Can't change the import settings of '{entry.Path}': {reason}");
            return;
        }

        MetaFileData meta = MetaFile.Read(metaPath);
        EchoObject merged = meta.Settings ?? EchoObject.NewCompound();
        foreach (KeyValuePair<string, EchoObject> kvp in settings.Tags)
            merged[kvp.Key] = kvp.Value.Clone();

        meta.Settings = merged;
        MetaFile.Write(metaPath, meta);
        ImportSettingsEditor.SetPending(guid, merged);
        db.Reimport(guid);
    }



    private static void DrawFolderInfo(Paper paper, Scribe.FontFile font, ContentItem item)
    {
        Origami.Header(paper, "insp_h_folder", Loc.Get("inspector.folder")).Show();
        Origami.Label(paper, "insp_folder_path", $"{Loc.Get("inspector.path")}: {item.RelativePath}").Show();

        if (Project.Current == null) return;
        string absPath = Project.Current.GetAbsolutePath(item.RelativePath);
        if (!Directory.Exists(absPath)) return;

        (int Files, int Folders)? counts = GetFolderCounts(item.RelativePath, absPath);
        if (counts == null) return;

        Origami.Label(paper, "insp_folder_files", $"{Loc.Get("inspector.files")}: {counts.Value.Files}").Show();
        Origami.Label(paper, "insp_folder_folders", $"{Loc.Get("inspector.subfolders")}: {counts.Value.Folders}").Show();
    }

    // Recursive folder counts are cached rather than walked every frame, since the inspector redraws
    // continuously while a folder stays selected. Dropped whenever the asset database content moves.
    private static readonly Dictionary<string, (int Files, int Folders)> _folderCounts = [];
    private static int _folderCountsVersion = -1;

    private static (int Files, int Folders)? GetFolderCounts(string relativePath, string absPath)
    {
        int version = EditorAssetBackend.Instance?.IndexVersion ?? -1;
        if (_folderCountsVersion != version)
        {
            _folderCounts.Clear();
            _folderCountsVersion = version;
        }

        if (_folderCounts.TryGetValue(relativePath, out (int Files, int Folders) cached)) return cached;

        try
        {
            // Hidden files and folders, and all in them (a clone's .git), are no assets.
            int files = Project.EnumerateVisible(absPath).Count(f => !f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase));
            int folders = Project.EnumerateVisible(absPath, directories: true).Count();
            (int files, int folders) counts = (files, folders);
            _folderCounts[relativePath] = counts;
            return counts;
        }
        catch { return null; }
    }

    private static void DrawSubAssetInspector(Paper paper, Scribe.FontFile font, ContentItem item, EditorAssetBackend db)
    {
        // Find the parent entry
        AssetEntry? parentEntry = null;
        SubAssetEntry? subEntry = null;
        foreach (AssetEntry e in db.GetAllEntries())
        {
            if (e.SubAssets == null) continue;
            SubAssetEntry? match = e.SubAssets.FirstOrDefault(s => s.Guid == item.Guid);
            if (match != null)
            {
                parentEntry = e;
                subEntry = match;
                break;
            }
        }

        // Header with sub-asset badge
        using (paper.Row("insp_sub_header").Height(28).PaddingLeft(8).Gap(6).Enter())
        {
            paper.Box("insp_sub_badge")
                .Width(UnitValue.Auto).Height(20)
                .PaddingLeft(6).PaddingRight(6)
                .BackgroundColor(EditorTheme.Selected)
                .Rounded(Origami.Current.Metrics.SmallRounding)
                .Text(Loc.Get("inspector.sub_asset"), font)
                .TextColor(EditorTheme.Ink500)
                .FontSize(EditorTheme.FontSizeSmall)
                .Alignment(TextAlignment.MiddleCenter);

            paper.Box("insp_sub_name")
                .Height(28)
                .Text(item.Name, font)
                .TextColor(EditorTheme.Ink500)
                .FontSize(EditorTheme.FontSize)
                .Alignment(TextAlignment.MiddleLeft);
        }

        Origami.Separator(paper, "insp_sub_sep1").Show();

        // Info
        Origami.Label(paper, "insp_sub_type", $"{Loc.Get("inspector.type")}: {item.TypeLabel}").Show();
        Origami.Label(paper, "insp_sub_guid", $"{Loc.Get("inspector.guid")}: {item.Guid}").Show();
        if (parentEntry != null)
            Origami.Label(paper, "insp_sub_parent", $"{Loc.Get("inspector.parent")}: {parentEntry.Path}").Show();

        Origami.Separator(paper, "insp_sub_sep2").Show();

        // A sub-asset uses the SAME custom editor as a main asset of its type, just wrapped in a read-only
        // scope so Origami widgets are disabled. Editors that draw non-Origami interactive elements gate them
        // on Origami.IsReadOnly themselves (e.g. TextureAssetEditor's Save button).
        Asset? asset = Runtime.AssetDatabase.Get(item.Guid);
        if (asset.IsValid())
        {
            AssetImporterEditor? subEditor = parentEntry != null ? EditorRegistries.GetAssetEditor(asset.GetType()) : null;
            if (subEditor != null)
            {
                Origami.BeginReadOnly();
                try { subEditor.OnGUI(paper, "insp_sub_editor", parentEntry!, asset); }
                finally { Origami.EndReadOnly(); }
            }
            else
            {
                // Generic read-only property grid for types without a custom editor.
                Origami.Header(paper, "insp_sub_h_props", Loc.Get("inspector.properties_readonly")).Show();
                FieldInfo[] fields = GUI.PropertyGridUtils.GetSerializableFields(asset.GetType());
                foreach (FieldInfo field in fields)
                {
                    object? val = field.GetValue(asset);
                    string label = GUI.PropertyGridUtils.NicifyName(field.Name);
                    Origami.Label(paper, $"insp_sub_prop_{field.Name}", $"{label}: {val ?? "(null)"}").Show();
                }
            }
        }

        // Dependencies (what this sub-asset itself references, e.g. a Sprite's own Texture)
        if (subEntry?.Dependencies.Length > 0)
        {
            Origami.Separator(paper, "insp_sub_sep_deps").Show();
            Origami.Header(paper, "insp_sub_h_deps", $"{Loc.Get("inspector.dependencies")} ({subEntry.Dependencies.Length})").Show();
            for (int i = 0; i < subEntry.Dependencies.Length && i < 20; i++)
                DrawAssetLink(paper, font, $"insp_sub_dep_{i}", subEntry.Dependencies[i], db);
        }

        // Dependents (who references this sub-asset directly, e.g. a SpriteRenderer pointing at this Sprite)
        IReadOnlySet<Guid> subDependents = db.Dependencies.GetDependents(item.Guid);
        if (subDependents.Count > 0)
        {
            Origami.Separator(paper, "insp_sub_sep_refs").Show();
            Origami.Header(paper, "insp_sub_h_refs", $"{Loc.Get("inspector.used_by")} ({subDependents.Count})").Show();
            int refCount = 0;
            foreach (Guid depGuid in subDependents)
            {
                if (refCount >= 20) break;
                DrawAssetLink(paper, font, $"insp_sub_ref_{refCount}", depGuid, db);
                refCount++;
            }
        }

        Origami.Separator(paper, "insp_sub_sep3").Show();

        // Extract button clone sub-asset to a standalone file
        Origami.Button(paper, "insp_sub_extract", $"{EditorIcons.FileExport}  {Loc.Get("inspector.extract_as_asset")}", () => ExtractSubAsset(db, item, parentEntry)).Show();
    }

    private static void ExtractSubAsset(EditorAssetBackend db, ContentItem item, AssetEntry? parentEntry)
    {
        if (parentEntry == null) return;

        string parentDir = Path.GetDirectoryName(parentEntry.Path)?.Replace('\\', '/') ?? "";
        if (db.ExtractSubAsset(item.Guid, parentDir) is { } relativePath)
            Runtime.Debug.Log($"Extracted sub-asset '{item.Name}' to '{relativePath}'");
    }

    /// <summary>
    /// Draws an asset's own serialized fields for types that have no editor of their own, which is
    /// what makes a custom <see cref="EngineObject"/> asset editable without writing one.
    /// </summary>
    private static void DrawAssetFieldsFallback(Paper paper, ContentItem item, AssetEntry? entry)
    {
        if (entry?.MainAssetType == null) return;
        if (!typeof(EngineObject).IsAssignableFrom(entry.MainAssetType)) return;

        Guid guid = item.Guid != Guid.Empty ? item.Guid : entry.Guid;
        if (Runtime.AssetDatabase.Load<Asset>(guid) is not { IsLoaded: true } asset) return;

        Origami.Header(paper, "insp_h_fields", Loc.Get("inspector.properties")).Underline().Show();
        bool readOnly = !Core.Undo.CanSave(asset);
        if (readOnly) Origami.BeginReadOnly();
        try { PropertyGridUtils.Draw(paper, "insp_asset_fields", asset, null); }
        finally { if (readOnly) Origami.EndReadOnly(); }

        if (Origami.IsReadOnly || !EditorUtility.IsDirty(asset)) return;

        EditorAssetBackend? db = EditorAssetBackend.Instance;
        if (db == null) return;

        // Edits live on the cached instance until they are written, so leaving the asset selected
        // does not lose them, but nothing else will write them either.
        using (paper.Row("insp_asset_fields_bar").Height(UnitValue.Auto).Gap(8).Enter())
        {
            Origami.Button(paper, "insp_asset_fields_save",
                $"{EditorIcons.FloppyDisk}  {Loc.Get("inspector.save_and_reimport")}", () =>
                {
                    if (db.SaveAsset(asset)) EditorUtility.ClearAssetDirty(guid);
                }).Show();

            Origami.Button(paper, "insp_asset_fields_revert",
                $"{EditorIcons.ArrowsRotate}  {Loc.Get("dialog.revert")}", () =>
                {
                    Core.Undo.RecordObject(asset, "Revert Asset");
                    Runtime.AssetDatabase.Refill(asset, ReloadReason.Revert);
                    Core.Undo.FlushUndoRecordObjects();
                    EditorUtility.ClearAssetDirty(guid);
                }).Show();
        }
    }

    private static void DrawEngineObjectInspector(Paper paper, Scribe.FontFile font, EngineObject obj)
    {
        Origami.Header(paper, "insp_h_eo", obj.GetType().Name).Show();

        Origami.Label(paper, "insp_eo_name", $"{Loc.Get("inspector.name")}: {obj.Name}").Show();
        Origami.Label(paper, "insp_eo_id", $"{Loc.Get("inspector.instance_id")}: {obj.InstanceID}").Show();

        if (obj is Asset { IsFromDatabase: true } asset)
        {
            Origami.Label(paper, "insp_eo_assetid", $"{Loc.Get("inspector.asset_id")}: {asset.AssetID}").Show();
            Origami.Label(paper, "insp_eo_assetpath", $"{Loc.Get("inspector.asset_path")}: {asset.AssetPath}").Show();
        }

        // Use PropertyGrid for reflection-based editing
        Origami.Header(paper, "insp_h_props", Loc.Get("inspector.properties")).Underline().Show();
        PropertyGridUtils.Draw(paper, "insp_pg", obj);
    }

    private static void DrawConsoleLogInspector(Paper paper, Scribe.FontFile font, ConsoleLogSelection log)
    {
        float fs = EditorTheme.FontSize;

        // Severity icon + label
        string icon = log.Severity switch
        {
            LogSeverity.Warning => EditorIcons.TriangleExclamation,
            LogSeverity.Error or LogSeverity.Exception => EditorIcons.CircleExclamation,
            LogSeverity.Success => EditorIcons.CircleCheck,
            _ => EditorIcons.CircleInfo
        };
        Color textColor = log.Severity switch
        {
            LogSeverity.Warning => EditorTheme.Amber400,
            LogSeverity.Error or LogSeverity.Exception => EditorTheme.Red400,
            LogSeverity.Success => EditorTheme.Green400,
            _ => EditorTheme.Ink500
        };

        Origami.Header(paper, "log_hdr", $"{icon}  {log.Severity}").Show();

        // Time + count
        using (paper.Row("log_meta").Height(EditorTheme.RowHeight).Gap(8).Enter())
        {
            Origami.Label(paper, "log_time", $"{Loc.Get("inspector.time")}: {log.Time}").Show();
            if (log.Count > 1)
                Origami.Label(paper, "log_count", $"{Loc.Get("inspector.count")}: {log.Count}").Show();
        }

        Origami.Separator(paper, "log_sep1").Show();

        // Full message (word-wrapped)
        Origami.Header(paper, "log_msg_hdr", Loc.Get("inspector.message")).Show();
        paper.Box("log_msg")
            .Width(UnitValue.Stretch()).Height(UnitValue.Auto).MinHeight(40)
            .BackgroundColor(EditorTheme.Neutral400).Rounded(EditorTheme.Roundness)
            .Padding(8, 8, 6, 6)
            .Text(log.Message, font).TextColor(textColor)
            .Wrap(Scribe.TextWrapMode.Wrap)
            .FontSize(fs - 1);

        // Stack trace
        if (log.StackTrace is not null)
        {
            paper.Box("log_sp").Height(8);
            Origami.Header(paper, "log_st_hdr", Loc.Get("inspector.stack_trace")).Underline().Show();

            for (int i = 0; i < log.StackTrace.LineCount; i++)
            {
                string frameText = log.StackTrace.GetLine(i);

                Color frameBg = i % 2 == 0
                    ? Color.FromArgb(8, 255, 255, 255)
                    : Color.Transparent;

                paper.Box($"log_frame_{i}")
                    .Width(UnitValue.Stretch()).Height(UnitValue.Auto).MinHeight(18)
                    .BackgroundColor(frameBg).Rounded(Origami.Current.Metrics.SmallRounding)
                    .Padding(8, 0, 2, 2)
                    .Text(frameText, font).TextColor(EditorTheme.Ink400)
                    .FontSize(fs - 2);
            }
        }
    }

    private static void DrawGenericInspector(Paper paper, Scribe.FontFile font, object obj)
    {
        // An editor registered for the type draws it, the same as it would for a component.
        if (EditorRegistries.GetCustomEditor(obj.GetType()) is { } editor)
        {
            editor.OnGUI(paper, "insp_custom", obj);
            return;
        }

        Origami.Header(paper, "insp_h_generic", obj.GetType().Name).Show();
        Origami.Label(paper, "insp_generic_str", obj.ToString() ?? "null").Show();

        Origami.Header(paper, "insp_h_gprops", Loc.Get("inspector.properties")).Underline().Show();
        PropertyGridUtils.Draw(paper, "insp_gpg", obj);
    }

    private static string GetExtensionIcon(string ext) => EditorRegistries.GetFileIconForExtension(ext);

    private static void DrawAssetLink(Paper paper, Scribe.FontFile font, string id, Guid guid, EditorAssetBackend db)
    {
        string? path = db.GuidToPath(guid);
        bool isBuiltIn = Runtime.BuiltInAssets.IsBuiltIn(guid);
        string displayName;
        string icon;

        if (isBuiltIn)
        {
            IReadOnlyDictionary<Guid, BuiltInAssets.BuiltInEntry> entries = Runtime.BuiltInAssets.Entries;
            displayName = entries.TryGetValue(guid, out BuiltInAssets.BuiltInEntry bi) ? bi.Name : guid.ToString()[..8];
            icon = EditorIcons.Star;
        }
        else if (path != null)
        {
            displayName = System.IO.Path.GetFileName(path);
            icon = GetExtensionIcon(System.IO.Path.GetExtension(path).ToLowerInvariant());
        }
        else
        {
            displayName = guid.ToString()[..8] + "...";
            icon = EditorIcons.CircleQuestion;
        }

        paper.Box(id)
            .Height(EditorTheme.RowHeight).PaddingLeft(8).Rounded(EditorTheme.Roundness)
            .Hovered.BackgroundColor(EditorTheme.Ink200).End()
            .Text($"{icon}  {displayName}", font)
            .TextColor(EditorTheme.Ink500)
            .FontSize(EditorTheme.FontSizeSmall)
            .Alignment(PaperUI.TextAlignment.MiddleLeft)
            .OnClick(guid, (g, _) => Selection.Ping(g));
    }
}
