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
    public void A_hidden_layer_plays_its_disappear_animation_before_it_goes()
    {
        (Scene scene, PaperSurface surface, _) = Playing();
        DesignNode node = surface.Find("Button")!.Node;
        node.Set(P.Disappear, AppearAnimation.Fade).Set(P.DisappearDuration, 0.2f);
        Assert.True(surface.TryPlaying(out _, out UiRuntime? runtime, out _));

        surface.Find("Button")!.Visible = false;
        Update(scene);
        Time.AdvanceFrame(0.1f);
        Update(scene);
        Assert.True(runtime.HiddenAt.ContainsKey(node.Id));

        Time.AdvanceFrame(0.15f);
        Update(scene);
        Assert.False(runtime.HiddenAt.ContainsKey(node.Id));
        Assert.False(surface.Find("Button")!.Visible);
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
    public void Editing_the_screen_asset_in_play_keeps_what_code_changed()
    {
        (Scene scene, PaperSurface surface, Screen screen) = Playing();
        UILayer button = surface.Find("Button")!;
        button.Visible = false;

        screen.MarkChanged();
        Update(scene);

        Assert.True(button.IsValid);
        Assert.False(button.Visible);
    }

    [Fact]
    public void Editing_the_screen_asset_outside_play_rebuilds_it()
    {
        using (EditMode())
        {
            (Scene scene, PaperSurface surface, Screen screen) = Playing();
            UILayer button = surface.Find("Button")!;

            screen.MarkChanged();
            Update(scene);

            Assert.False(button.IsValid);
            Assert.NotNull(surface.Find("Button"));
        }
    }

    [Fact]
    public void Rebuild_starts_the_screen_over_from_its_asset()
    {
        (Scene scene, PaperSurface surface, _) = Playing();
        UILayer button = surface.Find("Button")!;

        surface.Rebuild();
        Update(scene);

        Assert.False(button.IsValid);
        Assert.True(surface.Find("Button")!.Visible);
    }

    [Fact]
    public void A_list_filled_from_code_survives_going_to_another_screen_and_back()
    {
        (Scene scene, PaperSurface surface, Screen screen) = Playing();
        var other = new Screen { Name = "Other" };
        screen.Links.Add(other);
        UILayer list = surface.Find("List")!;
        list.Children[0].Clone(list);

        surface.ShowScreen(other);
        Update(scene);
        surface.Back();
        Update(scene);

        Assert.True(list.IsValid);
        Assert.Equal(2, surface.Find("List")!.Children.Count);
    }

    [Fact]
    public void A_throwing_gui_handler_does_not_stop_the_surface()
    {
        (Scene scene, PaperSurface surface, _) = Playing();
        int built = 0;
        surface.Gui += _ => throw new System.InvalidOperationException("boom");
        surface.Gui += _ => built++;

        Update(scene, 2);

        Assert.Equal(2, built);
        Assert.True(surface.Paper.HitsElement(new Float2(5, 5)) || surface.Find("Button") != null);
    }

    [Fact]
    public void Set_converts_numbers_to_the_property_type()
    {
        (Scene scene, PaperSurface surface, _) = Playing();
        UILayer label = surface.Find("Label")!;

        label.Set(P.FontSize, 20).Set(P.Width, 200f);
        Update(scene);

        Assert.Equal(20f, label.Get<float>(P.FontSize));
        Assert.Equal(200f, label.Get<Prowl.PaperUI.LayoutEngine.UnitValue>(P.Width).Px);
    }

    [Fact]
    public void Set_refuses_a_value_of_the_wrong_kind()
    {
        (_, PaperSurface surface, _) = Playing();

        Assert.Throws<System.ArgumentException>(() => surface.Find("Label")!.Set(P.FontSize, "big"));
    }

    [Fact]
    public void A_handle_from_before_a_rebuild_changes_nothing()
    {
        (Scene scene, PaperSurface surface, _) = Playing();
        UILayer old = surface.Find("Button")!;
        surface.Rebuild();
        Update(scene);

        old.Visible = false;

        Assert.True(surface.Find("Button")!.Visible);
    }

    // A menu of three buttons in a column, the middle one focused first
    private (Scene Scene, PaperSurface Surface, Screen Screen, int[] Clicks) Menu()
    {
        var screen = new Screen();
        screen.Root.Set(P.AutoLayout, true).Set(P.Gap, 10f);
        var clicks = new int[3];
        for (int i = 0; i < 3; i++)
        {
            var button = new DesignNode(NodeKind.Frame, $"B{i}").Set(P.Width, Prowl.PaperUI.LayoutEngine.UnitValue.Pixels(200))
                .Set(P.Height, Prowl.PaperUI.LayoutEngine.UnitValue.Pixels(50)).Set(P.Focusable, true);
            button.Interactions.Add(new Interaction { Trigger = InteractionTrigger.Click, Action = InteractionAction.Event, Target = $"B{i}" });
            if (i == 1) button.Set(P.DefaultFocus, true);
            screen.Root.Add(button);
        }
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject("Menu");
        PaperSurface surface = go.AddComponent<PaperSurface>();
        surface.Screen = screen;
        surface.DesignEvent += name => clicks[name[1] - '0']++;
        scene.Add(go);
        Update(scene, 2);
        return (scene, surface, screen, clicks);
    }

    [Fact]
    public void Submit_with_nothing_chosen_confirms_the_default_button()
    {
        (Scene scene, PaperSurface surface, _, int[] clicks) = Menu();

        surface.Submit();
        Update(scene, 2);

        Assert.Equal(new[] { 0, 1, 0 }, clicks);
    }

    [Fact]
    public void Navigating_down_then_submitting_confirms_the_next_button()
    {
        (Scene scene, PaperSurface surface, _, int[] clicks) = Menu();

        surface.Navigate(Prowl.PaperUI.NavigationDirection.Down);
        Update(scene, 2);
        surface.Submit();
        Update(scene, 2);

        Assert.Equal(new[] { 0, 0, 1 }, clicks);
    }

    [Fact]
    public void Cancel_goes_back_a_screen()
    {
        (Scene scene, PaperSurface surface, Screen menu, _) = Menu();
        var other = new Screen { Name = "Other" };
        menu.Links.Add(other);
        surface.ShowScreen(other);
        Update(scene);

        surface.Cancel();
        Update(scene, 2);

        Assert.Same(menu, surface.CurrentScreen);
    }

    [Fact]
    public void Removed_rows_leave_no_state_behind()
    {
        (Scene scene, PaperSurface surface, _) = Playing();
        UILayer list = surface.Find("List")!;
        UILayer template = list.Children[0];
        Update(scene);
        surface.TryPlaying(out _, out var runtime, out _);
        int before = runtime!.Resolved.Count + runtime.Visibility.Count;

        for (int round = 0; round < 5; round++)
        {
            var rows = new System.Collections.Generic.List<UILayer>();
            for (int i = 0; i < 10; i++)
            {
                UILayer row = template.Clone(list)!;
                row.Visible = true;
                row.SetVariable("count", i);
                rows.Add(row);
            }
            Update(scene);
            foreach (UILayer row in rows) row.Remove();
            Update(scene);
        }

        Assert.Equal(before, runtime.Resolved.Count + runtime.Visibility.Count);
    }
}
