// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;
using Prowl.Editor.GUI;
using Prowl.PaperUI;

namespace Prowl.Editor.Inspector;

/// <summary>
/// What the model inspector passes its tabs: the model, the import settings being edited, which an extension keeps
/// under its own key, and the preview, when the model has one.
/// </summary>
public sealed record ModelSlotContext(AssetEntry Entry, EchoObject Settings, PreviewRenderer? Preview);

/// <summary>
/// A tab of the model inspector, such as one for a model import extension's settings. Register it with
/// <c>[EditorSlot(typeof(ModelAssetEditor), ModelAssetEditor.TabSlot, Title = "...")]</c>. Draw gets a
/// <see cref="ModelSlotContext"/>.
/// </summary>
public abstract class ModelImportTab : EditorSlot
{
    /// <summary>Shown on the tab, such as a count, or null for nothing.</summary>
    public virtual string? Badge(AssetEntry entry) => null;

    /// <summary>Whether the inspector opens on this tab for a model it has not shown yet.</summary>
    public virtual bool OpensFirst(AssetEntry entry) => false;

    /// <summary>Runs every frame before the preview draws, whichever tab is open, to pose what it shows.</summary>
    public virtual void BeforePreview(Paper paper, ModelSlotContext context) { }
}
