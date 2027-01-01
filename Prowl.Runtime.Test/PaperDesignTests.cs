// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Linq;

using Prowl.Echo;
using Prowl.PaperUI;
using Prowl.Runtime.GUI;
using Prowl.Runtime.GUI.Designs;
using Prowl.Runtime.Resources;
using Prowl.Vector;
using Prowl.Vector.Geometry;

using Xunit;

using Gradient = Prowl.PaperUI.Gradient;

namespace Prowl.Runtime.Test;

public class PaperDesignTests : RuntimeTestBase
{
    [Fact]
    public void Every_property_value_survives_a_save_and_load()
    {
        var screen = new Screen();
        var child = new DesignNode();
        screen.Root.Children.Add(child);
        foreach (var info in Props.All)
            child.Set(info.Id, info.Default);

        var loaded = Serializer.Deserialize<Screen>(Serializer.Serialize(typeof(object), screen))!.BuildDocument(live: false);

        var copy = loaded.Screens[0].Root.Children[0];
        Assert.Same(loaded.Screens[0].Root, copy.Parent);
        var wrong = Props.All.Where(info => info.Id is not (P.Shadow or P.Gradient) && !Equals(info.Default, copy.Base.Values.GetValueOrDefault(info.Id))).Select(info => info.Id).ToList();
        Assert.Empty(wrong);
    }

    [Fact]
    public void Shadow_and_gradient_colours_survive_a_save_and_load()
    {
        var shadow = new BoxShadow(2, 3, 8, 1, System.Drawing.Color.FromArgb(128, 200, 10, 20));
        var gradient = Gradient.Linear(0, 0, 1, 1, System.Drawing.Color.FromArgb(255, 1, 2, 3), System.Drawing.Color.FromArgb(10, 250, 251, 252));
        var node = new DesignNode().Set(P.Shadow, shadow).Set(P.Gradient, gradient);

        var copy = Serializer.Deserialize<DesignNode>(Serializer.Serialize(typeof(object), node))!;

        BoxShadow loadedShadow = copy.Get<BoxShadow>(P.Shadow);
        Gradient loadedGradient = copy.Get<Gradient>(P.Gradient);
        Assert.Equal(shadow.Color.ToArgb(), loadedShadow.Color.ToArgb());
        Assert.Equal((shadow.OffsetX, shadow.OffsetY, shadow.Blur, shadow.Spread), (loadedShadow.OffsetX, loadedShadow.OffsetY, loadedShadow.Blur, loadedShadow.Spread));
        Assert.Equal(gradient.Color2.ToArgb(), loadedGradient.Color2.ToArgb());
        Assert.Equal((gradient.Type, gradient.X1, gradient.Y1, gradient.X2, gradient.Y2), (loadedGradient.Type, loadedGradient.X1, loadedGradient.Y1, loadedGradient.X2, loadedGradient.Y2));
    }

    private static Screen MakeScreen(string name)
    {
        var screen = new Screen { Name = name };
        screen.Root.Name = name;
        screen.Root.Set(P.BackgroundColor, Color.White);
        screen.Variables.Add(new Variable { Name = "score", Type = VarType.Number, Default = 0f });
        return screen;
    }

    private (Scene Scene, PaperSurface Surface, Screen Menu, Screen Settings) Playing()
    {
        Screen menu = MakeScreen("Menu"), settings = MakeScreen("Settings");
        menu.Links.Add(settings);

        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject("Panel");
        PaperSurface surface = go.AddComponent<PaperSurface>();
        surface.Screen = menu;
        scene.Add(go);
        Update(scene);
        return (scene, surface, menu, settings);
    }

    [Fact]
    public void A_surface_draws_its_screen()
    {
        (_, PaperSurface surface, Screen menu, _) = Playing();

        Assert.Same(menu, surface.CurrentScreen);
        Assert.True(surface.Paper.HitsElement(new Float2(10, 10)));
    }

    [Fact]
    public void Show_screen_and_back_move_between_screens_keeping_variables()
    {
        (Scene scene, PaperSurface surface, Screen menu, Screen settings) = Playing();
        surface.SetVariable("score", 3);

        surface.ShowScreen(settings);
        Update(scene);
        Assert.Same(settings, surface.CurrentScreen);
        Assert.Equal(3f, surface.GetVariable("score"));

        surface.Back();
        Update(scene);
        Assert.Same(menu, surface.CurrentScreen);
    }

    [Fact]
    public void Go_to_screen_opens_a_linked_screen_asset()
    {
        (Scene scene, PaperSurface surface, Screen menu, Screen settings) = Playing();
        menu.Root.Set(P.DefaultFocus, true);
        menu.Root.Interactions.Add(new Interaction { Trigger = InteractionTrigger.Click, Action = InteractionAction.NavigateTo, Target = settings.ScreenId });
        surface.Restart();
        Update(scene, 3);

        surface.Submit();
        Update(scene);

        Assert.Same(settings, surface.CurrentScreen);
    }

    [Fact]
    public void A_screen_instance_copies_its_component_asset()
    {
        var component = new UIComponent { Name = "Button" };
        component.Root.Set(P.BackgroundColor, Color.Red);
        var screen = new Screen();
        screen.Components.Add(component);
        var instance = new DesignNode(NodeKind.Frame, "Button") { SourceId = component.Root.Id };
        screen.Root.Add(instance);

        DesignDocument doc = screen.BuildDocument(live: false);
        ComponentSync.Sync(doc);

        Assert.Equal(Color.Red, doc.FindNode(instance.Id).Get<Color>(P.BackgroundColor));
        Assert.Same(component, doc.OwnerOf(instance.SourceId));
    }

    [Fact]
    public void Variables_take_their_declared_type()
    {
        (_, PaperSurface surface, _, _) = Playing();

        surface.SetVariable("score", 5);

        Assert.Equal(5f, surface.GetVariable("score"));
    }

    [Fact]
    public void A_screen_canvas_takes_points_on_its_camera_and_no_rays()
    {
        (Scene scene, PaperSurface surface, _, _) = Playing();
        GameObject eye = CreateGameObject("Eye");
        Camera camera = eye.AddComponent<Camera>();
        scene.Add(eye);
        surface.Space = PaperSurfaceSpace.Screen;
        surface.TargetCamera = camera;
        surface.ScreenScale = 2f;
        Update(scene);

        Assert.True(surface.TryProjectScreen(camera, new Float2(0.5f, 0.25f), out Float2 point));
        Assert.Equal(surface.Paper.Width * 0.5f, point.X, 3);
        Assert.Equal(surface.Paper.Height * 0.25f, point.Y, 3);
        Assert.True(PaperSurface.RaycastScreen(scene, camera, new Float2(0.1f, 0.1f), out PaperSurface? hit, out _));
        Assert.Same(surface, hit);
        Assert.False(surface.TryProjectRay(new Ray(new Float3(0, 0, -1), new Float3(0, 0, 1)), out _, out _));
    }

    [Fact]
    public void The_higher_sort_order_screen_canvas_is_reached_first()
    {
        (Scene scene, PaperSurface low, _, _) = Playing();
        GameObject eye = CreateGameObject("Eye");
        Camera camera = eye.AddComponent<Camera>();
        scene.Add(eye);
        GameObject other = CreateGameObject("Other");
        PaperSurface high = other.AddComponent<PaperSurface>();
        high.Screen = low.Screen;
        scene.Add(other);
        foreach (PaperSurface surface in new[] { low, high })
        {
            surface.Space = PaperSurfaceSpace.Screen;
            surface.TargetCamera = camera;
        }
        low.SortOrder = 5;
        Update(scene);

        Assert.True(PaperSurface.RaycastScreen(scene, camera, new Float2(0.5f, 0.5f), out PaperSurface? hit, out _));
        Assert.Same(low, hit);

        high.SortOrder = 10;
        Assert.True(PaperSurface.RaycastScreen(scene, camera, new Float2(0.5f, 0.5f), out hit, out _));
        Assert.Same(high, hit);
    }

    // A component C holding a Toggle button B aimed at its child Y, placed on a screen beside its instances
    private static (DesignDocument Doc, DesignNode Component, DesignNode Root) ToggleComponent()
    {
        var doc = new DesignDocument();
        var root = new DesignNode(NodeKind.Frame, "Root");
        var component = new DesignNode(NodeKind.Frame, "C") { IsComponent = true };
        var y = new DesignNode(NodeKind.Frame, "Y");
        var b = new DesignNode(NodeKind.Frame, "B");
        component.Add(y);
        component.Add(b);
        b.Interactions.Add(new Interaction { Trigger = InteractionTrigger.Click, Action = InteractionAction.Toggle, Target = y.Id });
        root.Add(component);
        doc.Screens.Add(new DesignScreen { Name = "S", Root = root });
        return (doc, component, root);
    }

    private static DesignNode Place(DesignDocument doc, DesignNode parent, DesignNode component)
    {
        var instance = ComponentSync.Instantiate(component);
        parent.Add(instance);
        ComponentSync.Sync(doc);
        doc.Reindex();
        return instance;
    }

    private static DesignNode Named(DesignNode root, string name) => root.Walk().First(n => n.Name == name);

    [Fact]
    public void An_instance_keeps_its_overrides_through_a_save_and_load()
    {
        (DesignDocument doc, DesignNode component, DesignNode root) = ToggleComponent();
        component.Set(P.BackgroundColor, Color.Red);
        DesignNode instance = Place(doc, root, component);
        instance.Set(P.BackgroundColor, Color.Blue);
        var screen = new Screen { Root = root };

        var loaded = Serializer.Deserialize<Screen>(Serializer.Serialize(typeof(object), screen))!.BuildDocument(live: false);
        ComponentSync.Sync(loaded);

        Assert.Equal(Color.Blue, loaded.FindNode(instance.Id).Get<Color>(P.BackgroundColor));
    }

    [Fact]
    public void Submit_toggles_the_instance_copy_not_the_main_component()
    {
        (DesignDocument doc, DesignNode component, DesignNode root) = ToggleComponent();
        DesignNode instance = Place(doc, root, component);
        var runtime = new UiRuntime();
        runtime.FocusedNode = Named(instance, "B").Id;

        runtime.Submit(doc);

        Assert.True(runtime.Visibility.ContainsKey(Named(instance, "Y").Id));
        Assert.False(runtime.Visibility.ContainsKey(Named(component, "Y").Id));
    }

    [Fact]
    public void Submit_leaves_a_pointer_driven_value_alone()
    {
        var doc = new DesignDocument();
        var slider = new DesignNode(NodeKind.Frame, "Slider");
        slider.Interactions.Add(new Interaction { Trigger = InteractionTrigger.Click, Action = InteractionAction.SetFromPointer, Variable = "volume", Value = "x" });
        doc.Screens.Add(new DesignScreen { Name = "S", Root = slider });
        doc.Variables.Add(new Variable { Name = "volume", Default = 10f });
        var runtime = new UiRuntime { FocusedNode = slider.Id };

        runtime.Submit(doc);

        Assert.Equal(10f, runtime.Variables.GetGlobal(doc, "volume"));
    }

    [Fact]
    public void A_toggle_in_a_nested_instance_aims_at_its_own_copy()
    {
        (DesignDocument doc, DesignNode component, DesignNode root) = ToggleComponent();
        var outer = new DesignNode(NodeKind.Frame, "M") { IsComponent = true };
        root.Add(outer);
        Place(doc, outer, component);
        DesignNode instance = Place(doc, root, outer);
        DesignNode button = Named(instance, "B");

        var local = ComponentSync.Localize(button.Interactions[0], button, doc);

        Assert.Equal(Named(instance, "Y").Id, local.Target);
    }

    [Fact]
    public void Detaching_aims_toggles_at_the_detached_copy()
    {
        (DesignDocument doc, DesignNode component, DesignNode root) = ToggleComponent();
        DesignNode instance = Place(doc, root, component);

        ComponentSync.DetachInstance(instance, doc);

        Assert.Equal(Named(instance, "Y").Id, Named(instance, "B").Interactions[0].Target);
    }

    [Fact]
    public void Detaching_keeps_nested_binding_and_variable_overrides()
    {
        (DesignDocument doc, DesignNode component, DesignNode root) = ToggleComponent();
        component.Variables.Add(new Variable { Name = "count", Default = 1f });
        var outer = new DesignNode(NodeKind.Frame, "M") { IsComponent = true };
        root.Add(outer);
        DesignNode nested = Place(doc, outer, component);
        nested.Bindings.Add(new Binding { Prop = P.Opacity, Variable = "count" });
        nested.BindingsOverridden = true;
        nested.Variables[0].Default = 7f;
        nested.VariableOverrides.Add("count");
        DesignNode instance = Place(doc, root, outer);

        ComponentSync.DetachInstance(instance, doc);
        ComponentSync.Sync(doc);

        DesignNode copy = instance.Children.First(n => n.Name == "C");
        Assert.Single(copy.Bindings);
        Assert.Equal(7f, copy.Variables[0].Default);
    }

    [Fact]
    public void A_screen_leaves_breakpoints_it_did_not_define()
    {
        (Scene scene, PaperSurface surface, _, _) = Playing();
        surface.Paper.DefineBreakpoint("Custom", Breakpoint.Width(0, 600));

        Update(scene, 2);

        Assert.True(surface.Paper.Breakpoints.ContainsKey("Custom"));
    }

    [Fact]
    public void A_zero_sized_screen_scales_by_one()
    {
        var screen = new DesignScreen { ReferenceWidth = 1920, ReferenceHeight = 1080 };

        Assert.Equal(1f, screen.ScaleFor(0, 720));
        Assert.Equal(1f, screen.ScaleFor(1280, 0));
    }

    public sealed class Counter : Component
    {
        public int Hits;
        public void Hit() => Hits++;
    }

    [Fact]
    public void A_screen_event_runs_the_calls_set_for_it()
    {
        var screen = new Screen();
        screen.Root.Set(P.BackgroundColor, Color.White).Set(P.DefaultFocus, true);
        screen.Root.Interactions.Add(new Interaction { Trigger = InteractionTrigger.Click, Action = InteractionAction.Event, Target = "Play" });

        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject("Panel");
        PaperSurface surface = go.AddComponent<PaperSurface>();
        Counter counter = go.AddComponent<Counter>();
        surface.Screen = screen;
        var action = new ProwlAction();
        action.Calls.Add(new ProwlCall { Target = counter, Member = nameof(Counter.Hit) });
        surface.EventActions.Add(new PaperSurface.EventAction { Event = "Play", Action = action });
        string? raised = null;
        surface.DesignEvent += name => raised = name;
        scene.Add(go);
        Update(scene, 3);

        surface.Submit();
        Update(scene);

        Assert.Equal(1, counter.Hits);
        Assert.Equal("Play", raised);
        Assert.Equal(["Play"], screen.EventNames());
    }
}
