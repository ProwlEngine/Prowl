using System;

using Prowl.Editor.Core;
using Prowl.Editor.GUI.Popups;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime;

namespace Prowl.Editor.GUI.PropertyEditors;

/// <summary>
/// PropertyEditor for AssetRef&lt;T&gt; fields. Shows the asset named without loading it, and assigns a new
/// reference from a pick or a drop. Only database assets can be referenced lazily.
/// </summary>
[CustomPropertyEditor(typeof(IAssetRef))]
public class AssetRefPropertyEditor : PropertyEditor
{
    public override void OnGUI(Paper paper, string id, string label, object? value, Action<object?> onChange, int depth)
    {
        if (value is not IAssetRef assetRef) return;
        
        Type refType = value.GetType();
        Type fieldType = assetRef.AssetType;
        Asset? target = assetRef.IsEmpty ? null : AssetDatabase.Get(assetRef.AssetID);
        bool isReadOnly = Origami.IsReadOnly;

        void Assign(object? picked)
            => onChange(Activator.CreateInstance(refType, picked is Asset { IsFromDatabase: true } asset ? asset.AssetID : Guid.Empty));
        void Pick() => SelectorModal.Open($"Select {fieldType.Name}", fieldType, SelectorTabs.Assets, Assign);

        bool missing = target.IsNotValid() ? !assetRef.IsEmpty : target.IsMissing;
        PropertyGridUtils.ObjectField(paper, id, label,
            assetRef.IsEmpty ? EditorIcons.Circle : EditorIcons.Cube,
            missing ? EditorTheme.Red400 : assetRef.IsEmpty ? EditorTheme.Ink300 : EditorTheme.Purple400,
            target.IsNotValid() && !assetRef.IsEmpty ? $"Missing ({fieldType.Name})" : PropertyGridUtils.DescribeObjectRef(target, fieldType),
            !assetRef.IsEmpty,
            EditorGUI.IsCompatibleDragTarget(fieldType),
            // Click pings what is assigned or opens the selector when empty, double click selects what is assigned.
            onClick: () =>
            {
                if (assetRef.IsEmpty && !isReadOnly) Pick();
                else Selection.Ping(assetRef.AssetID);
            },
            onDoubleClick: () => { if (target.IsValid()) Selection.Select(target); },
            onPick: Pick,
            acceptDrops: () =>
            {
                if (isReadOnly)
                    return;

                AssetDragPayload? drop = DragDrop.AcceptDrop<AssetDragPayload>(paper.IsParentHovered,
                    dp => dp.AssetType != null && fieldType.IsAssignableFrom(dp.AssetType));
                if (drop != null) Assign(AssetDatabase.Get(drop.AssetGuid));
            });
    }
}
