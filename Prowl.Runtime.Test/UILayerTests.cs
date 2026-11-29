// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Linq;

using Prowl.Runtime.GUI;
using Prowl.Runtime.GUI.Designs;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using Xunit;

namespace Prowl.Runtime.Test;

public class UILayerTests : RuntimeTestBase
{
    // A screen with a list holding a hidden template row that shows {count}
    private (Scene Scene, PaperSurface Surface, Screen Screen) Playing()
    {
        var screen = new Screen();
        var list = new DesignNode(NodeKind.Frame, "List");
        var row = new DesignNode(NodeKind.Frame, "Row").Set(P.Visible, false);
        row.Variables.Add(new Variable { Name = "count", Type = VarType.Number });
        row.Add(new DesignNode(NodeKind.Text, "Label").Set(P.Text, "x{count}"));
        list.Add(row);
        screen.Root.Add(list);
        screen.Root.Add(new DesignNode(NodeKind.Frame, "Button").Set(P.BackgroundColor, Color.White));

        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject("Panel");
        PaperSurface surface = go.AddComponent<PaperSurface>();
        surface.Screen = screen;
        scene.Add(go);
        Update(scene);
        return (scene, surface, screen);
    }

    [Fact]
    public void A_layer_is_found_by_its_path()
    {
        (_, PaperSurface surface, _) = Playing();

        Assert.Equal("Label", surface.Find("List/Row/Label")!.Name);
        Assert.Equal("Label", surface.Find("Label")!.Name);
        Assert.Null(surface.Find("List/Missing"));
    }

    [Fact]
    public void Hiding_a_layer_hides_it()
    {
        (_, PaperSurface surface, _) = Playing();
        UILayer button = surface.Find("Button")!;

        button.Visible = false;

        Assert.False(button.Visible);
    }

    [Fact]
    public void Copies_of_a_hidden_template_fill_a_list_with_their_own_values()
    {
        (Scene scene, PaperSurface surface, Screen screen) = Playing();
        UILayer template = surface.Find("List/Row")!;

        for (int i = 1; i <= 3; i++)
        {
            UILayer row = template.Clone(surface.Find("List"))!;
            row.Visible = true;
            row.SetVariable("count", i);
        }
        Update(scene);

        var rows = surface.Find("List")!.Children;
        Assert.Equal(4, rows.Count);
        Assert.False(rows[0].Visible);
        Assert.Equal(new object[] { 1f, 2f, 3f }, rows.Skip(1).Select(r => r.GetVariable("count")).ToArray());
        Assert.Single(screen.Root.Children[0].Children);
    }

    [Fact]
    public void Setting_text_and_properties_changes_only_what_the_surface_plays()
    {
        (_, PaperSurface surface, Screen screen) = Playing();
        UILayer button = surface.Find("Button")!;

        button.Set(P.BackgroundColor, Color.Red);
        surface.Find("Label")!.Text = "Hello";

        Assert.Equal(Color.Red, button.Get<Color>(P.BackgroundColor));
        Assert.Equal("Hello", surface.Find("Label")!.Text);
        Assert.Equal(Color.White, screen.Root.Children[1].Get<Color>(P.BackgroundColor));
    }

    [Fact]
    public void Removing_a_layer_takes_it_out()
    {
        (_, PaperSurface surface, _) = Playing();
        UILayer button = surface.Find("Button")!;

        button.Remove();

        Assert.False(button.IsValid);
        Assert.Null(surface.Find("Button"));
    }

    [Fact]
    public void Editing_the_screen_asset_starts_its_layers_over()
    {
        (Scene scene, PaperSurface surface, Screen screen) = Playing();
        UILayer button = surface.Find("Button")!;

        screen.MarkChanged();
        Update(scene);

        Assert.False(button.IsValid);
        Assert.NotNull(surface.Find("Button"));
    }
}
