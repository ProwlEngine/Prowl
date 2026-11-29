// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.PaperUI;
using Prowl.Runtime;
using Prowl.Runtime.GUI;
using Prowl.Runtime.Resources;
using Prowl.Vector;
using Prowl.Vector.Geometry;

using Xunit;

namespace Prowl.Runtime.Test;

public class PaperSurfaceTests : RuntimeTestBase
{
    private sealed class Drawer : Component, IPaperSurfaceGui
    {
        public int Built;
        public Paper? Seen;

        public void OnSurfaceGui(Paper paper)
        {
            Built++;
            Seen = paper;
        }
    }

    private (Scene Scene, PaperSurface Surface, Drawer Drawer) Setup()
    {
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject("Panel");
        PaperSurface surface = go.AddComponent<PaperSurface>();
        Drawer drawer = go.AddComponent<Drawer>();
        scene.Add(go);
        return (scene, surface, drawer);
    }

    [Fact]
    public void A_playing_surface_builds_each_frame()
    {
        (Scene scene, PaperSurface surface, Drawer drawer) = Setup();
        int events = 0;
        surface.Gui += _ => events++;

        Update(scene, 3);

        Assert.Equal(3, drawer.Built);
        Assert.Equal(3, events);
        Assert.Same(surface.Paper, drawer.Seen);
    }

    [Fact]
    public void A_surface_lays_out_at_its_size()
    {
        (Scene scene, PaperSurface surface, _) = Setup();
        surface.Size = new Float2(640, 480);

        Update(scene);

        Assert.Equal(640, surface.Paper.Width);
        Assert.Equal(480, surface.Paper.Height);
    }

    [Fact]
    public void A_disabled_surface_does_not_build()
    {
        (Scene scene, PaperSurface surface, Drawer drawer) = Setup();
        surface.Enabled = false;

        Update(scene);

        Assert.Equal(0, drawer.Built);
    }

    [Fact]
    public void Edit_mode_builds_every_frame()
    {
        using (EditMode())
        {
            (Scene scene, _, Drawer drawer) = Setup();

            Update(scene);
            Update(scene);
            Assert.Equal(2, drawer.Built);
        }
    }

    [Fact]
    public void Surfaces_share_one_glyph_atlas()
    {
        (Scene scene, PaperSurface first, _) = Setup();
        GameObject other = CreateGameObject("Other");
        PaperSurface second = other.AddComponent<PaperSurface>();
        scene.Add(other);

        Update(scene);

        Assert.Same(first.Paper.Canvas.Text, second.Paper.Canvas.Text);
    }

    // A 2 by 1 unit surface 2 units ahead along +Z, a clickable box over its left half and nothing on its right, with a
    // ray pointer looking down +Z
    private (Scene Scene, PaperSurface Surface, RayPaperPointer Pointer, PaperInput Input, Func<int> Clicks) Pointed()
    {
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject("Panel");
        go.Transform.Position = new Float3(0f, 0f, 2f);
        PaperSurface surface = go.AddComponent<PaperSurface>();
        surface.Size = new Float2(200, 100);
        surface.PixelsPerUnit = 100;
        int clicks = 0;
        surface.Gui += p => p.Box("button").Width(100).Height(100).BackgroundColor(Color.White).OnClick(_ => clicks++);
        scene.Add(go);

        GameObject inputGo = CreateGameObject("Paper Input");
        PaperInput input = inputGo.AddComponent<PaperInput>();
        scene.Add(inputGo);

        GameObject pointerGo = CreateGameObject("Laser");
        RayPaperPointer pointer = pointerGo.AddComponent<RayPaperPointer>();
        pointerGo.Transform.Position = new Float3(5f, 0f, 0f);
        scene.Add(pointerGo);

        Update(scene);
        return (scene, surface, pointer, input, () => clicks);
    }

    private void Point(Scene scene, RayPaperPointer pointer, Float3 from, bool down, Float3? forward = null)
    {
        pointer.Transform.Position = from;
        pointer.Transform.LookAt(from + (forward ?? Float3.UnitZ));
        pointer.Down = down;
        Update(scene);
    }

    [Fact]
    public void A_ray_clicks_what_it_points_at_on_a_surface()
    {
        (Scene scene, PaperSurface surface, RayPaperPointer pointer, _, Func<int> clicks) = Pointed();

        Point(scene, pointer, new Float3(-0.5f, 0f, 0f), false);
        Point(scene, pointer, new Float3(-0.5f, 0f, 0f), true);
        Point(scene, pointer, new Float3(-0.5f, 0f, 0f), false);

        Assert.Equal(1, clicks());
        Assert.Same(surface, pointer.Target);
        Assert.Equal(2f, pointer.Distance!.Value, 3);
        Assert.Equal(new Float2(50, 50), surface.Paper.PointerPos);
    }

    [Fact]
    public void A_ray_passes_through_the_empty_part_of_a_surface()
    {
        (Scene scene, _, RayPaperPointer pointer, _, _) = Pointed();

        Point(scene, pointer, new Float3(0.5f, 0f, 0f), false);

        Assert.Null(pointer.Distance);
        Assert.False(pointer.Target.IsValid());
    }

    [Fact]
    public void A_ray_from_behind_hits_the_surface()
    {
        (Scene scene, _, RayPaperPointer pointer, _, _) = Pointed();

        Point(scene, pointer, new Float3(-0.5f, 0f, 4f), false, -Float3.UnitZ);
        Assert.Equal(2f, pointer.Distance!.Value, 3);
    }

    [Fact]
    public void A_surface_left_sees_no_pointer()
    {
        (Scene scene, PaperSurface surface, RayPaperPointer pointer, _, _) = Pointed();

        Point(scene, pointer, new Float3(-0.5f, 0f, 0f), false);
        Assert.True(surface.Paper.IsPointerPresent);

        Point(scene, pointer, new Float3(5f, 0f, 0f), false);
        Assert.False(surface.Paper.IsPointerPresent);
    }

    [Fact]
    public void A_press_holds_the_surface_while_the_ray_drags_off_it()
    {
        (Scene scene, PaperSurface surface, RayPaperPointer pointer, _, _) = Pointed();

        Point(scene, pointer, new Float3(-0.5f, 0f, 0f), false);
        Point(scene, pointer, new Float3(-0.5f, 0f, 0f), true);
        Point(scene, pointer, new Float3(3f, 0f, 0f), true);

        Assert.Same(surface, pointer.Target);
        Assert.Equal(400f, surface.Paper.PointerPos.X, 2);
        Assert.Equal(2f, pointer.Distance!.Value, 3);

        Point(scene, pointer, new Float3(3f, 0f, 0f), false);
        Point(scene, pointer, new Float3(3f, 0f, 0f), false);
        Assert.False(pointer.Target.IsValid());
    }

    [Fact]
    public void A_surface_held_by_one_pointer_is_out_of_reach_of_another()
    {
        (Scene scene, PaperSurface surface, RayPaperPointer first, _, _) = Pointed();
        GameObject secondGo = CreateGameObject("Other Laser");
        RayPaperPointer second = secondGo.AddComponent<RayPaperPointer>();
        scene.Add(secondGo);
        second.Transform.Position = new Float3(-0.8f, 0f, 0f);

        first.Transform.Position = new Float3(-0.5f, 0f, 0f);
        first.Down = true;
        Update(scene);
        Update(scene);

        Assert.Same(surface, first.Target);
        Assert.False(second.Target.IsValid());
    }

    [Fact]
    public void Pressing_a_surface_takes_the_keyboard_and_pressing_elsewhere_gives_it_back()
    {
        (Scene scene, PaperSurface surface, RayPaperPointer pointer, PaperInput input, _) = Pointed();

        Point(scene, pointer, new Float3(-0.5f, 0f, 0f), true);
        Point(scene, pointer, new Float3(-0.5f, 0f, 0f), false);
        Assert.Same(surface, input.Focused);

        Point(scene, pointer, new Float3(5f, 0f, 0f), true);
        Point(scene, pointer, new Float3(5f, 0f, 0f), false);
        Assert.False(input.Focused.IsValid());
    }

    [Fact]
    public void Pointer_events_report_target_changes_and_presses()
    {
        (Scene scene, _, RayPaperPointer pointer, _, _) = Pointed();
        int changed = 0, pressed = 0, released = 0;
        pointer.TargetChanged += _ => changed++;
        pointer.Pressed += _ => pressed++;
        pointer.Released += _ => released++;

        Point(scene, pointer, new Float3(-0.5f, 0f, 0f), false);
        Point(scene, pointer, new Float3(-0.5f, 0f, 0f), true);
        Point(scene, pointer, new Float3(-0.5f, 0f, 0f), false);
        Point(scene, pointer, new Float3(5f, 0f, 0f), false);

        Assert.Equal(2, changed);
        Assert.Equal(1, pressed);
        Assert.Equal(1, released);
    }

    // The panel sits at z 2 facing a viewer looking down +Z, so its front is toward smaller z
    private PokePaperPointer Finger(Scene scene)
    {
        GameObject go = CreateGameObject("Fingertip");
        PokePaperPointer poke = go.AddComponent<PokePaperPointer>();
        go.Transform.Position = new Float3(5f, 0f, 0f);
        scene.Add(go);
        return poke;
    }

    private void Touch(Scene scene, PokePaperPointer poke, Float3 tip)
    {
        poke.Transform.Position = tip;
        Update(scene);
    }

    [Fact]
    public void A_fingertip_pushed_in_from_the_front_clicks()
    {
        (Scene scene, PaperSurface surface, _, _, Func<int> clicks) = Pointed();
        PokePaperPointer poke = Finger(scene);

        Touch(scene, poke, new Float3(-0.5f, 0f, 1.98f));
        Assert.Same(surface, poke.Touching);
        Assert.Equal(0.02f, poke.Depth!.Value, 3);

        Touch(scene, poke, new Float3(-0.5f, 0f, 2.005f));
        Touch(scene, poke, new Float3(-0.5f, 0f, 1.98f));

        Assert.Equal(1, clicks());
        Assert.Same(surface, poke.Target);
    }

    [Fact]
    public void A_fast_jab_from_out_of_reach_still_presses()
    {
        (Scene scene, _, _, _, Func<int> clicks) = Pointed();
        PokePaperPointer poke = Finger(scene);

        Touch(scene, poke, new Float3(-0.5f, 0f, 1.8f));
        Touch(scene, poke, new Float3(-0.5f, 0f, 2.02f));
        Touch(scene, poke, new Float3(-0.5f, 0f, 1.9f));

        Assert.Equal(1, clicks());
    }

    [Fact]
    public void A_fingertip_coming_from_behind_never_presses()
    {
        (Scene scene, _, _, _, Func<int> clicks) = Pointed();
        PokePaperPointer poke = Finger(scene);

        Touch(scene, poke, new Float3(-0.5f, 0f, 2.05f));
        Touch(scene, poke, new Float3(-0.5f, 0f, 2.01f));
        Touch(scene, poke, new Float3(-0.5f, 0f, 1.95f));

        Assert.Equal(0, clicks());
    }

    [Fact]
    public void A_pressed_fingertip_holds_its_point_until_it_slides_away()
    {
        (Scene scene, PaperSurface surface, _, _, _) = Pointed();
        PokePaperPointer poke = Finger(scene);

        Touch(scene, poke, new Float3(-0.5f, 0f, 1.98f));
        Touch(scene, poke, new Float3(-0.5f, 0f, 2.005f));
        Touch(scene, poke, new Float3(-0.497f, 0f, 2.005f));
        Assert.Equal(50f, surface.Paper.PointerPos.X, 2);

        Touch(scene, poke, new Float3(-0.48f, 0f, 2.005f));
        Assert.Equal(52f, surface.Paper.PointerPos.X, 2);
    }

    [Fact]
    public void A_pointer_reports_the_widget_under_it()
    {
        (Scene scene, _, RayPaperPointer pointer, _, _) = Pointed();
        int changes = 0;
        pointer.ElementChanged += _ => changes++;

        Point(scene, pointer, new Float3(-0.5f, 0f, 0f), false);
        Point(scene, pointer, new Float3(-0.5f, 0f, 0f), false);
        Assert.NotEqual(0, pointer.Element);

        Point(scene, pointer, new Float3(5f, 0f, 0f), false);
        Assert.Equal(0, pointer.Element);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Raycast_finds_the_nearest_surface_in_a_scene()
    {
        (Scene scene, PaperSurface surface, _, _, _) = Pointed();

        Assert.True(PaperSurface.Raycast(scene, new Ray(new Float3(-0.5f, 0f, 0f), Float3.UnitZ), out PaperSurface? hit, out Float2 point, out float distance));
        Assert.Same(surface, hit);
        Assert.Equal(new Float2(50, 50), point);
        Assert.Equal(2f, distance, 3);
    }
}
