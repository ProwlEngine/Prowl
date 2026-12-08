// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Linq;

using Prowl.Runtime.GUI;
using Prowl.Runtime.GUI.Designs;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using Xunit;

namespace Prowl.Runtime.Test;

public class UIAssetSplitTests : RuntimeTestBase
{
    private static UIComponent Component(string name, UIComponent? inner = null)
    {
        var component = new UIComponent { Name = name };
        component.Root.Name = name;
        if (inner is not null)
        {
            component.Components.Add(inner);
            component.Root.Add(new DesignNode(NodeKind.Frame, inner.Name) { SourceId = inner.Root.Id });
        }
        return component;
    }

    [Fact]
    public void A_change_three_components_deep_reaches_the_screen_in_one_sync()
    {
        UIComponent c = Component("C"), b = Component("B", c), a = Component("A", b);
        var screen = new Screen();
        screen.Components.Add(a);
        var instance = new DesignNode(NodeKind.Frame, "A") { SourceId = a.Root.Id };
        screen.Root.Add(instance);
        DesignDocument doc = screen.BuildDocument(live: false);
        ComponentSync.Sync(doc);

        doc.Components.First(r => r.Name == "C").Base.Values[P.BackgroundColor] = Color.Red;
        ComponentSync.Sync(doc);

        DesignNode deepest = doc.FindNode(instance.Id).Children[0].Children[0];
        Assert.Equal(Color.Red, deepest.Get<Color>(P.BackgroundColor));
    }

    [Fact]
    public void An_instance_of_a_component_that_failed_to_load_keeps_what_it_holds()
    {
        var screen = new Screen();
        var instance = new DesignNode(NodeKind.Frame, "Lost") { SourceId = "nmissing" }.Set(P.BackgroundColor, Color.Blue);
        screen.Root.Add(instance);
        DesignDocument doc = screen.BuildDocument(live: false);
        doc.HasMissingComponents = true;

        ComponentSync.Sync(doc);

        DesignNode kept = doc.FindNode(instance.Id);
        Assert.Equal("nmissing", kept.SourceId);
        Assert.Equal(Color.Blue, kept.Get<Color>(P.BackgroundColor));
    }

    [Fact]
    public void A_component_variable_is_found_from_the_screen()
    {
        UIComponent bar = Component("Bar");
        bar.Variables.Add(new Variable { Name = "health", Default = 40f });
        var screen = new Screen();
        screen.Components.Add(bar);

        DesignDocument doc = screen.BuildDocument(live: false);

        Assert.Equal(40f, new VariableStore().GetGlobal(doc, "health"));
    }

    [Fact]
    public void A_screen_opened_from_a_component_is_reachable()
    {
        var target = new Screen { Name = "Shop" };
        UIComponent button = Component("Button");
        button.Links.Add(target);
        var screen = new Screen();
        screen.Components.Add(button);

        Assert.Contains(target, screen.Reachable());
    }

    [Fact]
    public void A_game_value_above_the_range_is_kept()
    {
        var screen = new Screen();
        screen.Variables.Add(new Variable { Name = "gold", Type = VarType.Number });
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject("Panel");
        PaperSurface surface = go.AddComponent<PaperSurface>();
        surface.Screen = screen;
        scene.Add(go);
        Update(scene);

        surface.SetVariable("gold", 5000);

        Assert.Equal(5000f, surface.GetVariable("gold"));
    }

    [Fact]
    public void A_copy_made_again_inside_an_instance_keeps_its_id()
    {
        UIComponent card = Component("Card");
        card.Root.Add(new DesignNode(NodeKind.Text, "Title"));
        var screen = new Screen();
        screen.Components.Add(card);
        DesignDocument doc = screen.BuildDocument(live: true);
        DesignNode instance = ComponentSync.Instantiate(doc.Components[0]);
        screen.Root.Add(instance);
        doc.Reindex();
        string before = instance.Children[0].Id;

        instance.Children.Clear();
        ComponentSync.Sync(doc);

        Assert.Equal(before, instance.Children[0].Id);
    }

    [Fact]
    public void A_screen_that_cannot_be_opened_leaves_the_current_one_alone()
    {
        var doc = new DesignDocument();
        doc.Screens.Add(new DesignScreen { Id = "here", Root = new DesignNode() });
        var runtime = new UiRuntime { CanNavigate = _ => false };
        runtime.Reset("here");
        runtime.ScreenShownAt = 3f;

        runtime.Run(doc, new Interaction { Action = InteractionAction.NavigateTo, Target = "nowhere" }, null);

        Assert.Equal("here", runtime.ScreenId);
        Assert.Equal(3f, runtime.ScreenShownAt);
    }

    [Fact]
    public void Going_to_a_screen_behind_the_current_one_unwinds_the_history()
    {
        var doc = new DesignDocument();
        var runtime = new UiRuntime();
        runtime.Reset("menu");
        void Go(string id) => runtime.Run(doc, new Interaction { Action = InteractionAction.NavigateTo, Target = id }, null);

        for (int i = 0; i < 5; i++) { Go("options"); Go("audio"); Go("menu"); }
        Go("options");

        Assert.Equal("options", runtime.ScreenId);
        Assert.Equal(["menu"], runtime.History);
    }

    [Fact]
    public void Text_keys_translate_through_the_hook_and_fill_their_placeholders()
    {
        var doc = new DesignDocument();
        doc.Variables.Add(new Variable { Name = "score", Type = VarType.Number });
        var store = new VariableStore();
        store.SetGlobal("score", 7f);
        string language = "en";
        try
        {
            UILocalization.Translate = key => key == "test.score" ? (language == "en" ? "Score {score}" : "Points {score}") : null;
            Assert.Equal("Score 7!", store.Template(doc, null, "{#test.score}!"));
            Assert.Equal("test.missing", store.Template(doc, null, "{#test.missing}"));

            language = "fr";
            UILocalization.Refresh();
            Assert.Equal("Points 7!", store.Template(doc, null, "{#test.score}!"));
        }
        finally { UILocalization.Translate = null; }
    }

    [Fact]
    public void Fonts_marked_fallback_are_listed_for_the_renderer()
    {
        var screen = new Screen();
        FontAsset font = FontAsset.LoadDefault();
        screen.Fonts.Add(new UIAsset.NamedFont { Name = "Main", Font = font });
        screen.Fonts.Add(new UIAsset.NamedFont { Name = "Symbols", Font = font, Fallback = true });

        DesignAssets assets = screen.BuildAssets();

        Assert.Equal([font.FontFile], assets.Fallbacks);
    }

    [Fact]
    public void New_ids_are_unique()
    {
        var ids = Enumerable.Range(0, 20000).Select(_ => DesignNode.NewId()).ToHashSet();

        Assert.Equal(20000, ids.Count);
    }

    [Fact]
    public void Rebuilding_picks_up_screen_edits_and_keeps_variable_values()
    {
        var screen = new Screen();
        screen.Variables.Add(new Variable { Name = "score", Type = VarType.Number });
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject("Panel");
        PaperSurface surface = go.AddComponent<PaperSurface>();
        surface.Screen = screen;
        scene.Add(go);
        Update(scene);
        surface.SetVariable("score", 7);

        screen.Variables.Add(new Variable { Name = "lives", Type = VarType.Number, Default = 3f });
        surface.Rebuild();
        Update(scene);

        Assert.Equal(3f, surface.GetVariable("lives"));
        Assert.Equal(7f, surface.GetVariable("score"));
    }
}
