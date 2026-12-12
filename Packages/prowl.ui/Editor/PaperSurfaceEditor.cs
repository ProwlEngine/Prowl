// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.Prefabs;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime;
using Prowl.Runtime.GUI;
using Prowl.Runtime.GUI.Designs;
using Prowl.Vector;

namespace Prowl.Editor.Inspector;

/// <summary>
/// Inspector for <see cref="PaperSurface"/>: only the settings of the space it is in, then a call list for every event
/// its screen, and the screens it opens, send, so buttons in the design can run scene code without a script.
/// </summary>
[CustomEditor(typeof(PaperSurface))]
public class PaperSurfaceEditor : CustomEditor
{
    public override void OnGUI(Paper paper, string id, object target)
    {
        var surface = (PaperSurface)target;

        Field(paper, id, surface, "Space", surface.Space, v => surface.Space = v);
        Field(paper, id, surface, "Screen", surface.Screen, v => surface.Screen = v, restart: true);

        if (surface.Space == PaperSurfaceSpace.Screen)
        {
            Field(paper, id, surface, "Target Camera", surface.TargetCamera, v => surface.TargetCamera = v);
            Field(paper, id, surface, "Screen Scale", surface.ScreenScale, v => surface.ScreenScale = Maths.Clamp(v, 0.25f, 4f));
            Field(paper, id, surface, "Sort Order", surface.SortOrder, v => surface.SortOrder = v);
            Field(paper, id, surface, "Safe Area", surface.SafeArea, v => surface.SafeArea = v);
        }
        else
        {
            Field(paper, id, surface, "Size", surface.Size, v => surface.Size = v);
            Field(paper, id, surface, "Pixels Per Unit", surface.PixelsPerUnit, v => surface.PixelsPerUnit = MathF.Max(v, 1e-3f));
            Field(paper, id, surface, "Pivot", surface.Pivot, v => surface.Pivot = v);
            Field(paper, id, surface, "Luminance", surface.Luminance, v => surface.Luminance = MathF.Max(v, 0f));
            Field(paper, id, surface, "Always On Top", surface.AlwaysOnTop, v => surface.AlwaysOnTop = v);
            Field(paper, id, surface, "Pause When Unseen", surface.PauseWhenUnseen, v => surface.PauseWhenUnseen = v);
        }
        Field(paper, id, surface, "Receives Input", surface.ReceivesInput, v => surface.ReceivesInput = v);

        EventRows(paper, id, surface);
    }

    private static void Field<T>(Paper paper, string id, PaperSurface surface, string label, T value, Action<T> set, bool restart = false)
        => PropertyGridUtils.DrawField(paper, $"{id}_{label}", label, typeof(T), value, v =>
        {
            Undo.RecordObject(surface, $"Edit {label}");
            set((T)v!);
            if (restart) surface.Restart();
            PrefabUtility.NotifyEdited(surface);
        });

    // The events a surface's screens send, kept until one of those screens changes
    private sealed class Events
    {
        public Screen? Root;
        public readonly List<(Screen Screen, int Fingerprint)> Screens = [];
        public readonly List<string> Names = [];
    }

    private static readonly ConditionalWeakTable<PaperSurface, Events> s_events = new();

    private static List<string> EventNames(PaperSurface surface)
    {
        Events events = s_events.GetOrCreateValue(surface);
        bool current = ReferenceEquals(events.Root, surface.Screen);
        foreach ((Screen screen, int fingerprint) in events.Screens)
            if (!current || screen.IsNotValid() || screen.Fingerprint() != fingerprint) { current = false; break; }
        if (current) return events.Names;

        events.Root = surface.Screen;
        events.Screens.Clear();
        var all = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Screen screen in surface.Screen!.Reachable())
        {
            events.Screens.Add((screen, screen.Fingerprint()));
            all.UnionWith(screen.EventNames());
        }
        events.Names.Clear();
        events.Names.AddRange(all);
        Sync(surface, events.Names);
        return events.Names;
    }

    // Gives every event an entry, and drops entries for events no screen sends any more that hold no calls
    private static void Sync(PaperSurface surface, List<string> names)
    {
        bool missing = names.Exists(n => !surface.EventActions.Exists(e => e.Event == n));
        bool dead = surface.EventActions.Exists(e => !names.Contains(e.Event) && e.Action.Calls.Count == 0);
        if (!missing && !dead) return;
        Undo.RecordObject(surface, "Sync Design Events");
        surface.EventActions.RemoveAll(e => !names.Contains(e.Event) && e.Action.Calls.Count == 0);
        foreach (string name in names)
            if (!surface.EventActions.Exists(e => e.Event == name))
                surface.EventActions.Add(new PaperSurface.EventAction { Event = name });
        PrefabUtility.NotifyEdited(surface);
    }

    private static void EventRows(Paper paper, string id, PaperSurface surface)
    {
        if (surface.Screen.IsNotValid()) return;
        List<string> names = EventNames(surface);
        bool anyStale = surface.EventActions.Exists(e => !names.Contains(e.Event) && e.Action.Calls.Count > 0);
        if (names.Count == 0 && !anyStale) return;

        paper.Box($"{id}_ev_sp").Height(6);
        Origami.Header(paper, $"{id}_ev_h", "Design Events").Show();

        foreach (string name in names)
        {
            PaperSurface.EventAction? entry = surface.EventActions.Find(e => e.Event == name);
            if (entry == null)
            {
                // An undo took the entry away, so the next repaint syncs again
                s_events.Remove(surface);
                continue;
            }
            using (Undo.InspectorHolder(surface))
                PropertyGridUtils.DrawField(paper, $"{id}_ev_{name}", name, typeof(ProwlAction), entry.Action, _ => { }, 0);
        }

        foreach (PaperSurface.EventAction entry in surface.EventActions)
        {
            if (names.Contains(entry.Event) || entry.Action.Calls.Count == 0) continue;
            EditorGUI.Row(paper, $"{id}_stale_{entry.Event}", $"{entry.Event} (not in design)", () =>
                Origami.Button(paper, $"{id}_stale_{entry.Event}_x", "Remove", () =>
                {
                    Undo.RecordObject(surface, "Remove Design Event Calls");
                    surface.EventActions.Remove(entry);
                }).Show());
        }
    }
}
