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
}
