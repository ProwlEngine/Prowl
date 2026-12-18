using System.Linq;

using Prowl.Editor.Core;
using Prowl.Runtime;

using Xunit;

namespace Prowl.Editor.Test;

public class ShortcutGroupTests : EditorTestHarness
{
    [Fact]
    public void Global_comes_first_and_tools_have_their_names()
    {
        EditorRegistries.Initialize();

        var groups = ShortcutManager.GetGroups();

        Assert.Equal(ShortcutManager.GlobalCategory, groups[0].Category);
        Assert.Contains(groups, g => g.Category == "MeshEdit" && g.DisplayName == "Mesh Editor");
        var designer = groups.Single(g => g.Category == "PaperDesigner");
        Assert.Equal("Paper Designer", designer.DisplayName);
        Assert.NotEmpty(designer.Gestures);
    }

    [Fact]
    public void A_new_category_gets_a_group_named_from_it()
    {
        EditorRegistries.Initialize();
        ShortcutManager.Register("TerrainSculpt/Raise", "Raise", KeyCode.Unknown);

        Assert.Contains(ShortcutManager.GetGroups(), g => g.Category == "TerrainSculpt" && g.DisplayName == "Terrain Sculpt");
    }

    [Fact]
    public void The_designer_keys_clash_with_nothing()
    {
        EditorRegistries.Initialize();

        var mine = ShortcutManager.GetAllShortcuts().Where(s => s.Category == "PaperDesigner");
        var clashes = mine.SelectMany(s => ShortcutManager.FindConflicts(s, s.Binding).Select(o => $"{s.Id} {o.Id}")).ToList();

        Assert.Empty(clashes);
    }

    [Fact]
    public void Menu_keys_follow_a_rebinding()
    {
        var shortcut = new ShortcutDefinition("Edit/Copy", "Copy", new ShortcutBinding(KeyCode.C, ctrl: true));
        string before = shortcut.KeysText;

        shortcut.Override = new ShortcutBinding(KeyCode.F6, shift: true);
        string after = shortcut.KeysText;
        shortcut.Override = new ShortcutBinding(KeyCode.Unknown);

        Assert.EndsWith("+C", before);
        Assert.Equal("Shift+F6", after);
        Assert.Equal("", shortcut.KeysText);
        Assert.Equal("", ShortcutManager.GetKeysText("No/SuchShortcut"));
    }

    private sealed class PressedKeys : NullInputHandler, IInputHandler
    {
        public readonly HashSet<KeyCode> Pressed = [];
        bool IInputHandler.GetKeyDown(KeyCode key) => Pressed.Contains(key);
    }

    [Fact]
    public void Asking_whether_any_shortcut_was_pressed_leaves_its_key_unclaimed()
    {
        EditorRegistries.Initialize();
        var input = new PressedKeys();
        input.Pressed.Add(KeyCode.Delete);
        Input.PushHandler(input);
        try
        {
            ShortcutManager.BeginFrame();

            // The undo system asks this at the start of every frame, before anything acts on the key
            Assert.True(ShortcutManager.AnyPressedExcept("Global/Undo", "Global/Redo"));
            Assert.False(ShortcutManager.IsClaimed("Edit/Delete"));

            Assert.True(ShortcutManager.IsPressed("Edit/Delete"));
            Assert.True(ShortcutManager.IsClaimed("Edit/Delete"));
        }
        finally
        {
            Input.PopHandler();
            ShortcutManager.BeginFrame();
        }
    }
}
