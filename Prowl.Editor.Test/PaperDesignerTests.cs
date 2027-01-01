using System;
using System.Linq;

using Prowl.Editor;
using Prowl.Editor.Core;
using Prowl.Editor.PaperDesigner;
using Prowl.Runtime;
using Prowl.Runtime.GUI.Designs;

using Xunit;

namespace Prowl.Editor.Test;

public class PaperDesignerTests : EditorTestHarness
{
    private (Guid guid, Screen screen, Designer designer) Open()
    {
        Undo.Clear();
        var created = new Screen { Name = "Menu" };
        Assets.CreateAsset(created, "Menu.screen");
        Screen screen = AssetDatabase.Load<Screen>(created.AssetID)!;
        return (created.AssetID, screen, new Designer(screen));
    }

    [Fact]
    public void An_edit_undoes_and_redoes_through_the_editor_history()
    {
        var (_, screen, designer) = Open();
        string before = screen.Root.Name;

        designer.Record();
        designer.Doc.Screens[0].Root.Name = "Title";
        Undo.IncrementCurrentGroup();

        Undo.PerformUndo();
        Assert.Equal(before, screen.Root.Name);

        Undo.PerformRedo();
        Assert.Equal("Title", screen.Root.Name);
    }

    [Fact]
    public void Edits_sharing_a_key_make_one_step()
    {
        var (_, screen, designer) = Open();
        string before = screen.Root.Name;

        designer.Record("rename");
        designer.Doc.Screens[0].Root.Name = "A";
        Undo.IncrementCurrentGroup();
        designer.Record("rename");
        designer.Doc.Screens[0].Root.Name = "AB";
        Undo.IncrementCurrentGroup();

        Undo.FlushUndoRecordObjects();
        Assert.Single(Undo.UndoSteps);
        Undo.PerformUndo();
        Assert.Equal(before, screen.Root.Name);
    }

    [Fact]
    public void An_edit_marks_the_screen_dirty_and_saving_keeps_it()
    {
        var (guid, screen, designer) = Open();

        designer.Record();
        designer.Doc.Screens[0].Root.Name = "Saved";
        Undo.IncrementCurrentGroup();
        Assert.True(EditorUtility.IsDirty(screen));

        Assets.SaveAsset(screen);
        AssetDatabase.ClearForTests();
        Assert.Equal("Saved", AssetDatabase.Load<Screen>(guid)!.Root.Name);
    }

    [Fact]
    public void A_screen_saves_the_components_its_instances_copy()
    {
        var (guid, screen, designer) = Open();
        var made = new UIComponent { Name = "Button" };
        Assets.CreateAsset(made, "Button.uicomponent");
        UIComponent component = AssetDatabase.Load<UIComponent>(made.AssetID)!;

        designer.Record();
        DesignDocument doc = designer.Doc;
        doc.AddComponent(component, component.Root.Clone(false));
        screen.Root.Add(ComponentSync.Instantiate(doc.Components[0]));
        screen.WriteBack(doc);
        Assets.SaveAsset(screen);
        AssetDatabase.ClearForTests();

        Screen loaded = AssetDatabase.Load<Screen>(guid)!;
        Assert.Equal(component.AssetID, loaded.Components.Single().AssetID);
    }

    [Fact]
    public void Opening_a_saved_screen_keeps_its_component_instances()
    {
        var madeComponent = new UIComponent { Name = "Button" };
        madeComponent.Root.Set(P.BackgroundColor, Prowl.Vector.Color.Red);
        Assets.CreateAsset(madeComponent, "Button.uicomponent");
        UIComponent component = AssetDatabase.Load<UIComponent>(madeComponent.AssetID)!;
        var madeScreen = new Screen { Name = "Menu" };
        madeScreen.Components.Add(component);
        var instance = new DesignNode(NodeKind.Frame, "Button") { SourceId = component.Root.Id }.Set(P.Opacity, 0.5f);
        madeScreen.Root.Add(instance);
        Assets.CreateAsset(madeScreen, "Menu.screen");
        Guid guid = madeScreen.AssetID;
        AssetDatabase.ClearForTests();

        Screen screen = AssetDatabase.Load<Screen>(guid)!;
        var designer = new Designer(screen);
        ComponentSync.Sync(designer.Doc);
        screen.WriteBack(designer.Doc);

        DesignNode kept = screen.Root.Children.Single();
        Assert.Equal(component.Root.Id, kept.SourceId);
        Assert.Equal(0.5f, kept.Get<float>(P.Opacity));
        Assert.Single(screen.Components);
    }

    [Fact]
    public void Undoing_a_screen_edit_keeps_a_breakpoint_added_since()
    {
        var (_, _, designer) = Open();
        var settings = EditorRegistries.GetSettings<Prowl.Editor.Projects.Settings.UISettings>();

        designer.Record();
        designer.Doc.Screens[0].Root.Name = "Edited";
        Undo.IncrementCurrentGroup();
        var added = new NamedBreakpoint { Name = "Added" };
        settings.Breakpoints.Add(added);

        Undo.PerformUndo();

        Assert.Contains(added, settings.Breakpoints);
        settings.Breakpoints.Remove(added);
    }
}
