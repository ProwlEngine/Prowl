using System;
using System.Collections.Generic;

using Prowl.Echo;
using Prowl.Editor.GUI;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;

namespace Prowl.Editor.Inspector;

/// <summary>
/// Attribute to register a custom asset editor for a specific EngineObject type.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public class CustomAssetEditorAttribute : Attribute
{
    public Type TargetType { get; }
    public CustomAssetEditorAttribute(Type targetType) => TargetType = targetType;
}

/// <summary>
/// Base class for custom asset editors shown in the inspector when an asset is selected.
/// </summary>
/// <remarks>
/// Editors edit live: a change takes effect on the instance immediately, so the scene reflects it while
/// you work. What is <i>not</i> immediate is writing to disk, and the difference between the two is
/// measured rather than tracked. An editor exposes its authored state through <see cref="CaptureState"/>
/// and the base diffs that against a baseline snapshot with <see cref="EchoObject.CreateDelta"/>; a delta
/// with any operations means unapplied changes. No editor has to remember to flag each field it touches,
/// and none can forget one.
/// </remarks>
public abstract class AssetImporterEditor
{
    /// <summary>Draw the asset editor UI.</summary>
    public abstract void OnGUI(Paper paper, string id, AssetEntry entry, EngineObject? asset);

    /// <summary>
    /// Draws over the inspector's visible area, outside its scroll view, after <see cref="OnGUI"/>.
    /// For panels that should cover the inspector rather than scroll with it.
    /// </summary>
    public virtual void OnPanelOverlay(Paper paper, string id, float width, float height) { }

    // ============================================================
    // Pending changes
    // ============================================================

    /// <summary>
    /// Each asset's state as last written to disk, keyed by GUID. Static because the inspector reuses one
    /// editor instance per asset type, so per-instance state would be a single slot that the next
    /// selection overwrites.
    /// </summary>
    private static readonly Dictionary<Guid, EchoObject> s_baselines = [];

    /// <summary>Drops an asset's clean baseline after its state was written elsewhere, so the next draw takes it again.</summary>
    /// <summary>Applies a change that was written to disk to the clean baseline too, so it does not show as pending.</summary>
    internal static void PatchBaseline(Guid guid, Action<EchoObject> patch)
    {
        if (s_baselines.TryGetValue(guid, out EchoObject baseline)) patch(baseline);
    }

    public static void ForgetBaseline(Guid guid) => s_baselines.Remove(guid);

    protected static EchoObject? BaselineOf(Guid guid) => s_baselines.TryGetValue(guid, out EchoObject baseline) ? baseline : null;

    /// <summary>
    /// This editor's current authored state as Echo, or null when it has nothing that can be applied.
    /// For an importer this is the <c>.meta</c> settings compound; for a content asset it is the live
    /// object serialized.
    /// </summary>
    /// <remarks>
    /// Keep this cheap - it runs while the asset is selected, so it must not do real work. Serializing a
    /// <c>Texture2D</c> here, for instance, would read the entire image back off the GPU; the texture
    /// editor returns its import settings instead, which is what it actually authors.
    /// </remarks>
    protected virtual EchoObject? CaptureState(AssetEntry entry, EngineObject? asset) => null;

    /// <summary>
    /// The asset as persisted, used as the clean baseline. Defaults to whatever <see cref="CaptureState"/>
    /// reports, which is already right for editors that load their buffer from disk.
    /// </summary>
    /// <remarks>
    /// Editors whose state is a live object should override this to read what was actually imported.
    /// Baselining from the live instance instead adopts whatever it happens to hold when the inspector
    /// first draws it as "clean", so a mutation made somewhere else - a script or tool poking the asset
    /// directly - is silently accepted. Comparing against the imported form surfaces it as pending
    /// changes, which is the only signal that something diverged.
    /// </remarks>
    protected virtual EchoObject? CapturePersistedState(AssetEntry entry, EngineObject? asset)
        => CaptureState(entry, asset);

    /// <summary>Writes this editor's current state to disk and reimports. Returns false when nothing was
    /// written, so a failed write keeps its changes pending instead of being marked clean.</summary>
    protected virtual bool ApplyState(AssetEntry entry, EngineObject? asset) => false;

    /// <summary>Puts the editor and the live asset back to <paramref name="baseline"/>.</summary>
    protected virtual void RevertState(AssetEntry entry, EngineObject? asset, EchoObject baseline) { }

    /// <summary>True when this editor holds edits that differ from what is on disk.</summary>
    public bool HasPendingChanges(AssetEntry entry, EngineObject? asset)
    {
        EchoObject? current = CaptureState(entry, asset);
        if (current is null) return false;

        if (!s_baselines.TryGetValue(entry.Guid, out EchoObject baseline))
        {
            // Nothing seen for this asset yet. Take the persisted form as clean rather than whatever
            // the live object holds, so a change made before this inspector opened still registers.
            baseline = (CapturePersistedState(entry, asset) ?? current).Clone();
            s_baselines[entry.Guid] = baseline;
        }

        EchoObject delta = EchoObject.CreateDelta(baseline, current);
        return delta.TryGet("Operations", out EchoObject operations) && operations.List.Count > 0;
    }

    /// <summary>Writes the pending edits and marks the result clean.</summary>
    public void ApplyPendingChanges(AssetEntry entry, EngineObject? asset)
    {
        if (ApplyState(entry, asset))
            Rebaseline(entry, asset);
    }

    /// <summary>Drops the pending edits, restoring the asset to what is on disk.</summary>
    public void RevertPendingChanges(AssetEntry entry, EngineObject? asset)
    {
        if (!s_baselines.TryGetValue(entry.Guid, out EchoObject baseline)) return;
        if (this is ImportSettingsEditor) Core.Undo.RegisterImporterUndo(entry.Guid, "Revert Import Settings");
        RevertState(entry, asset, baseline.Clone());
    }

    /// <summary>
    /// Records the asset's current state as the clean baseline. Call after loading it from disk and after
    /// writing it back. The snapshot is cloned, because editors hand back the very object they go on to
    /// mutate - sharing it would leave the baseline tracking the edits and every delta empty.
    /// </summary>
    protected void Rebaseline(AssetEntry entry, EngineObject? asset)
    {
        EchoObject? persisted = CapturePersistedState(entry, asset);
        if (persisted is null) s_baselines.Remove(entry.Guid);
        else s_baselines[entry.Guid] = persisted.Clone();
    }


    // ============================================================
    // Shared UI
    // ============================================================

    /// <summary>
    /// Save and Revert for an asset edited in memory, shown while it is in the dirty asset set. Revert is undoable.
    /// </summary>
    protected static void DrawSaveRevertBar(Paper paper, string id, Asset asset)
    {
        if (Origami.IsReadOnly || !Core.EditorUtility.IsDirty(asset)) return;
        if (EditorAssetBackend.Instance is not EditorAssetBackend db) return;

        OrigamiMetrics m = Origami.Current.Metrics;
        using (paper.Row($"{id}_savebar").Height(UnitValue.Auto)
            .Margin(m.PaddingLarge, m.SpacingLarge)
            .Gap(m.SpacingMedium).Enter())
        {
            paper.Box($"{id}_savebar_spacer").Height(1).IsNotInteractable();

            Origami.Button(paper, $"{id}_revert", Prowl.Rosetta.Loc.Get("dialog.revert"), () =>
            {
                Core.Undo.RecordObject(asset, "Revert Asset");
                db.RevertToSaved(asset);
                Core.Undo.FlushUndoRecordObjects();
                Core.EditorUtility.ClearAssetDirty(asset.AssetID);
            }).Height(30).Show();

            Origami.Button(paper, $"{id}_save", $"{EditorIcons.FloppyDisk}  {Prowl.Rosetta.Loc.Get("dialog.save")}", () =>
            {
                if (db.SaveAsset(asset)) Core.EditorUtility.ClearAssetDirty(asset.AssetID);
            }).Primary().Height(30).Show();
        }
    }

    /// <summary>
    /// Draws the Apply / Revert pair, and nothing at all when there is nothing to apply. Every asset
    /// editor calls this so the choice reads the same wherever it appears, and matches the prompt raised
    /// when navigating away from an asset with unwritten changes.
    /// </summary>
    protected void DrawApplyRevertBar(Paper paper, string id, AssetEntry entry, EngineObject? asset)
    {
        if (Origami.IsReadOnly || !HasPendingChanges(entry, asset)) return;

        OrigamiMetrics m = Origami.Current.Metrics;

        using (paper.Row($"{id}_applybar").Height(UnitValue.Auto)
            .Margin(m.PaddingLarge, m.SpacingLarge)
            .Gap(m.SpacingMedium).Enter())
        {
            // Pushes both buttons to the right.
            paper.Box($"{id}_applybar_spacer").Height(1).IsNotInteractable();

            Origami.Button(paper, $"{id}_revert", Prowl.Rosetta.Loc.Get("dialog.revert"),
                () => RevertPendingChanges(entry, asset)).Height(30).Show();

            Origami.Button(paper, $"{id}_apply", $"{EditorIcons.FloppyDisk}  {Prowl.Rosetta.Loc.Get("dialog.apply")}",
                () => ApplyPendingChanges(entry, asset)).Primary().Height(30).Show();
        }
    }
}
