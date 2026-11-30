// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Vector;

using Color = Prowl.Vector.Color;

namespace Prowl.Runtime.GUI.Designs;


/// <summary>
/// Keeps instances in step with their main components. Instance nodes are real nodes in the tree
/// that mirror a source node: every sync copies the source's values and children across, except the
/// values the instance has overridden, and except where an instance root sits in its own parent.
/// </summary>
public static class ComponentSync
{
    private static readonly HashSet<P> s_placement = new()
    {
        P.Absolute, P.AlignSelf, P.MarginLeft, P.MarginRight, P.MarginTop, P.MarginBottom,
        P.ConstraintH, P.ConstraintV, P.PosLeft, P.PosRight, P.PosTop, P.PosBottom, P.CenterX, P.CenterY,
    };

    public static bool IsPlacement(P p) => s_placement.Contains(p);

    public static void Sync(DesignDocument doc)
    {
        var index = new Dictionary<string, DesignNode>();
        foreach (var root in doc.Roots)
            foreach (var n in root.Walk())
                index[n.Id] = n;

        BreakCycles(doc, index);

        // Components first, each after the ones it uses, so a pass carries changes through any depth of nesting
        foreach (var root in SyncOrder(doc, index))
            SyncTree(root, index, doc, 0);
    }

    /// <summary>The document's trees, each after every tree holding the sources of its instances.</summary>
    private static List<DesignNode> SyncOrder(DesignDocument doc, Dictionary<string, DesignNode> index)
    {
        var roots = doc.Roots.ToList();
        var rootOf = new Dictionary<DesignNode, DesignNode>();
        foreach (var root in roots)
            foreach (var n in root.Walk()) rootOf[n] = root;

        var order = new List<DesignNode>();
        var state = new Dictionary<DesignNode, int>();
        void Visit(DesignNode root)
        {
            if (state.TryGetValue(root, out int s)) return;
            state[root] = 1;
            foreach (var n in root.Walk())
                if (n.SourceId != null && index.TryGetValue(n.SourceId, out var source) && rootOf.TryGetValue(source, out var used) && used != root && !state.ContainsKey(used))
                    Visit(used);
            state[root] = 2;
            order.Add(root);
        }
        foreach (var root in roots) Visit(root);
        return order;
    }

    private static void SyncTree(DesignNode node, Dictionary<string, DesignNode> index, DesignDocument doc, int depth)
    {
        if (depth > 64) return;
        if (node.SourceId != null)
        {
            if (!index.TryGetValue(node.SourceId, out var source))
            {
                // A component that failed to load leaves its instances as they were saved, rather than stripping them
                if (!doc.HasMissingComponents) Detach(node, doc);
            }
            else if (source == node || source.IsAncestorOf(node))
                Detach(node, doc);
            else
                SyncNode(node, source, index);
        }
        for (int i = 0; i < node.Children.Count; i++)
            SyncTree(node.Children[i], index, doc, depth + 1);
    }

    /// <summary>The component a node belongs to: the nearest component at or above it.</summary>
    private static DesignNode ComponentOf(DesignNode node)
    {
        for (var n = node; n != null; n = n.Parent)
            if (n.IsComponent) return n;
        return null;
    }

    /// <summary>Components used by instances anywhere inside <paramref name="subtree"/>.</summary>
    private static IEnumerable<DesignNode> UsedComponents(DesignNode subtree, Func<string, DesignNode> find)
    {
        foreach (var n in subtree.Walk())
            if (n.SourceId != null && ComponentOf(find(n.SourceId)) is { } c)
                yield return c;
    }

    /// <summary>Every component <paramref name="subtree"/> pulls in, directly or through the components it uses.</summary>
    private static HashSet<DesignNode> Dependencies(DesignNode subtree, Func<string, DesignNode> find)
    {
        var found = new HashSet<DesignNode>();
        var pending = new Stack<DesignNode>();
        if (subtree.IsComponent) pending.Push(subtree);
        foreach (var c in UsedComponents(subtree, find)) pending.Push(c);
        while (pending.Count > 0)
        {
            var c = pending.Pop();
            if (!found.Add(c)) continue;
            foreach (var d in UsedComponents(c, find)) pending.Push(d);
        }
        return found;
    }

    /// <summary>True when placing <paramref name="inserted"/> under <paramref name="parent"/> would make a component contain itself, directly or through other components.</summary>
    public static bool WouldCycle(DesignNode parent, DesignNode inserted, DesignDocument doc)
    {
        var hosts = new HashSet<DesignNode>();
        for (var n = parent; n != null; n = n.Parent)
            if (n.IsComponent) hosts.Add(n);
        if (hosts.Count == 0) return false;
        return Dependencies(inserted, doc.FindNode).Overlaps(hosts);
    }

    /// <summary>Detaches instances that make a component depend on itself, so syncing can never grow the tree.</summary>
    private static void BreakCycles(DesignDocument doc, Dictionary<string, DesignNode> index)
    {
        DesignNode Find(string id) => id != null && index.TryGetValue(id, out var n) ? n : null;
        var uses = new Dictionary<DesignNode, HashSet<DesignNode>>();
        foreach (var n in index.Values)
        {
            if (n.SourceId == null || ComponentOf(n) is not { } host || ComponentOf(Find(n.SourceId)) is not { } used) continue;
            if (!uses.TryGetValue(host, out var set)) uses[host] = set = new HashSet<DesignNode>();
            set.Add(used);
        }
        if (uses.Count == 0) return;

        bool Reaches(DesignNode from, DesignNode target)
        {
            var seen = new HashSet<DesignNode>();
            var stack = new Stack<DesignNode>();
            stack.Push(from);
            while (stack.Count > 0)
            {
                var c = stack.Pop();
                if (c == target) return true;
                if (seen.Add(c) && uses.TryGetValue(c, out var next))
                    foreach (var d in next) stack.Push(d);
            }
            return false;
        }

        foreach (var (host, used) in uses)
        {
            if (!used.Any(u => Reaches(u, host))) continue;
            foreach (var node in host.Walk().Where(n => n != host && n.SourceId != null).ToList())
                if (node.SourceId != null && ComponentOf(Find(node.SourceId)) is { } c && Reaches(c, host))
                    Detach(node, doc);
        }
    }

    /// <summary>An instance root mirrors a main component. It keeps its own place in its parent.</summary>
    public static bool IsInstanceRoot(DesignNode node, DesignDocument doc) =>
        node.SourceId != null && !MirrorsParent(node, doc.FindNode(node.SourceId));

    /// <summary>True when the node sits under the mirror of its source's parent, so it is inside an instance rather than the top of one.</summary>
    private static bool MirrorsParent(DesignNode node, DesignNode source) =>
        node.Parent?.SourceId != null && source?.Parent != null && node.Parent.SourceId == source.Parent.Id;

    private static void SyncNode(DesignNode inst, DesignNode source, Dictionary<string, DesignNode> index)
    {
        bool root = !MirrorsParent(inst, source);
        inst.Kind = source.Kind;
        if (!inst.NameOverridden) inst.Name = source.Name;

        SyncLayer(inst, inst.Base, source.Base, root);
        foreach (var layer in source.Overrides)
            SyncLayer(inst, inst.GetOrCreateLayer(layer.Breakpoint, layer.State), layer, root);
        foreach (var layer in inst.Overrides.ToList())
        {
            if (source.FindLayer(layer.Breakpoint, layer.State) == null)
                SyncLayer(inst, layer, new StyleLayer(), root);
            if (layer.Values.Count == 0) inst.Overrides.Remove(layer);
        }

        if (!inst.InteractionsOverridden)
        {
            inst.Interactions.Clear();
            foreach (var i in source.Interactions) inst.Interactions.Add(i.Clone());
        }
        if (!inst.BindingsOverridden)
        {
            inst.Bindings.Clear();
            foreach (var b in source.Bindings) inst.Bindings.Add(b.Clone());
        }
        var defaults = inst.Variables.Where(v => inst.VariableOverrides.Contains(v.Name)).ToDictionary(v => v.Name, v => v.Default);
        inst.Variables.Clear();
        foreach (var v in source.Variables)
        {
            var copy = v.Clone();
            if (defaults.TryGetValue(v.Name, out var d)) copy.Default = d;
            inst.Variables.Add(copy);
        }

        var children = new List<DesignNode>();
        foreach (var sc in source.Children)
        {
            if (sc == inst || sc.IsAncestorOf(inst)) continue;
            children.Add(inst.Children.FirstOrDefault(c => c.SourceId == sc.Id) ?? Mirror(sc, inst.Id));
        }
        inst.Children.Clear();
        foreach (var c in children)
        {
            c.Parent = inst;
            inst.Children.Add(c);
        }
    }

    private static void SyncLayer(DesignNode inst, StyleLayer target, StyleLayer source, bool root)
    {
        int present = 0;
        foreach (var (p, v) in source.Values)
        {
            if (root && IsPlacement(p) || inst.Overridden.Contains(new OverrideKey(target.Breakpoint, target.State, p)))
            {
                if (target.Values.ContainsKey(p)) present++;
                continue;
            }
            target.Values[p] = v;
            present++;
        }
        if (target.Values.Count == present) return;
        var stale = t_stale ??= new();
        stale.Clear();
        foreach (var p in target.Values.Keys)
        {
            if (source.Values.ContainsKey(p) || root && IsPlacement(p)) continue;
            if (inst.Overridden.Contains(new OverrideKey(target.Breakpoint, target.State, p))) continue;
            stale.Add(p);
        }
        foreach (var p in stale) target.Values.Remove(p);
    }

    [ThreadStatic] private static List<P> t_stale;

    /// <summary>The component a node sits in, if any. Edits outside every component never need a sync.</summary>
    public static bool InsideComponent(DesignNode node) => ComponentOf(node) != null;

    /// <summary>A new, empty node tree pointing at <paramref name="source"/>. The next sync fills it in.</summary>
    private static DesignNode Mirror(DesignNode source, string parentId)
    {
        var node = new DesignNode(source.Kind, source.Name) { SourceId = source.Id };
        if (parentId != null) node.Id = DesignNode.DerivedId(parentId, source.Id);
        node.Base.Values.Clear();
        foreach (var c in source.Children)
            node.Add(Mirror(c, node.Id));
        return node;
    }

    public static DesignNode Instantiate(DesignNode component)
    {
        var instance = Mirror(component, null);
        var index = new Dictionary<string, DesignNode>();
        foreach (var n in component.Walk()) index[n.Id] = n;
        foreach (var n in instance.Walk())
            if (index.TryGetValue(n.SourceId, out var source))
                SyncNode(n, source, index);
        return instance;
    }

    public static void Detach(DesignNode node, DesignDocument doc)
    {
        LocalizeTargets(node, doc);
        foreach (var n in node.Walk())
        {
            n.SourceId = null;
            n.Overridden.Clear();
            n.NameOverridden = false;
            n.InteractionsOverridden = false;
            n.BindingsOverridden = false;
            n.VariableOverrides.Clear();
        }
    }

    /// <summary>
    /// Turns an instance into plain layers: instances nested inside it stay
    /// linked, re-pointed from the outer component straight at their own component.
    /// </summary>
    public static void DetachInstance(DesignNode root, DesignDocument doc)
    {
        LocalizeTargets(root, doc);
        foreach (var n in root.Walk().ToList())
        {
            var source = doc.FindNode(n.SourceId);
            if (n != root && source?.SourceId != null)
            {
                n.SourceId = source.SourceId;
                n.Overridden.UnionWith(source.Overridden);
                n.NameOverridden |= source.NameOverridden;
                n.InteractionsOverridden |= source.InteractionsOverridden;
                n.BindingsOverridden |= source.BindingsOverridden;
                n.VariableOverrides.UnionWith(source.VariableOverrides);
                continue;
            }
            n.SourceId = null;
            n.Overridden.Clear();
            n.NameOverridden = false;
            n.InteractionsOverridden = false;
            n.BindingsOverridden = false;
            n.VariableOverrides.Clear();
        }
    }

    // Points the Show, Hide and Toggle actions inside an instance at its own copies, before it stops being one
    private static void LocalizeTargets(DesignNode root, DesignDocument doc)
    {
        var retarget = new List<(Interaction Interaction, string Target)>();
        foreach (var n in root.Walk())
            foreach (var i in n.Interactions)
                if (Localize(i, n, doc) is var local && !ReferenceEquals(local, i))
                    retarget.Add((i, local.Target));
        foreach (var (interaction, target) in retarget)
            interaction.Target = target;
    }

    public static void ResetOverrides(DesignNode instanceRoot)
    {
        foreach (var n in instanceRoot.Walk())
        {
            n.Overridden.RemoveWhere(k => n != instanceRoot || !IsPlacement(k.Prop));
            n.NameOverridden = n == instanceRoot && n.NameOverridden;
            n.InteractionsOverridden = false;
            n.BindingsOverridden = false;
            n.VariableOverrides.Clear();
        }
    }

    /// <summary>The top node of the instance this node belongs to, or null when it is not part of one.</summary>
    public static DesignNode InstanceRootOf(DesignNode node, DesignDocument doc)
    {
        for (var n = node; n != null && n.SourceId != null; n = n.Parent)
            if (IsInstanceRoot(n, doc)) return n;
        return null;
    }

    /// <summary>
    /// The interaction as it acts from <paramref name="node"/>: a Show, Hide or Toggle inside an instance aims at the
    /// instance's own copy of its target, the nearest copy when nested instances hold several.
    /// </summary>
    public static Interaction Localize(Interaction interaction, DesignNode node, DesignDocument doc)
    {
        if (interaction.Action is not (InteractionAction.Toggle or InteractionAction.Show or InteractionAction.Hide)) return interaction;
        string target = CopyOf(interaction.Target, node, doc);
        if (target == interaction.Target) return interaction;
        var local = interaction.Clone();
        local.Target = target;
        return local;
    }

    /// <summary>The id of the copy of <paramref name="target"/> inside the instance holding <paramref name="node"/>, nearest to it, else the target itself.</summary>
    public static string CopyOf(string target, DesignNode node, DesignDocument doc)
    {
        if (string.IsNullOrEmpty(target) || node.SourceId == null) return target;
        if (doc.Localized.TryGetValue((node.Id, target), out var known)) return known;
        string found = FindCopy(target, node, doc);
        doc.Localized[(node.Id, target)] = found;
        return found;
    }

    private static string FindCopy(string target, DesignNode node, DesignDocument doc)
    {
        if (InstanceRootOf(node, doc) is not { } root) return target;
        DesignNode best = null;
        int bestDepth = -1;
        foreach (var n in root.Walk())
        {
            if (!MirrorsNode(n, target, doc)) continue;
            int depth = SharedDepth(n, node);
            if (depth <= bestDepth) continue;
            best = n;
            bestDepth = depth;
        }
        return best?.Id ?? target;
    }

    /// <summary>True when the node copies <paramref name="id"/>, directly or through the components between them.</summary>
    public static bool MirrorsNode(DesignNode node, string id, DesignDocument doc)
    {
        var source = node.SourceId;
        for (int i = 0; source != null && i < 64; i++)
        {
            if (source == id) return true;
            source = doc.FindNode(source)?.SourceId;
        }
        return false;
    }

    // How deep the nearest node holding both sits in the tree
    private static int SharedDepth(DesignNode a, DesignNode b)
    {
        var ancestors = new HashSet<DesignNode>();
        for (var n = a; n != null; n = n.Parent) ancestors.Add(n);
        for (var n = b; n != null; n = n.Parent)
        {
            if (!ancestors.Contains(n)) continue;
            int depth = 0;
            for (var m = n; m != null; m = m.Parent) depth++;
            return depth;
        }
        return 0;
    }
}
