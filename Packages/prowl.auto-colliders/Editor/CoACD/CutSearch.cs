// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.
//
// Ported from CoACD (https://github.com/SarahWeiii/CoACD), Copyright (c) 2022 Xinyue Wei, Minghua Liu.
// Licensed under the MIT License. See the LICENSE file in this folder.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Prowl.Editor.Colliders;

/// <summary>
/// Finds the best plane to cut a part along with a Monte Carlo tree search. It looks a few cuts ahead, as the first one
/// often only pays off with those after it.
/// </summary>
internal sealed class CutSearch(MeshPart part, CoacdOptions options)
{
    /// <summary>The parts after some cuts. Only the worst one is cut further.</summary>
    private sealed class State
    {
        public required MeshPart[] Parts;
        public int Worst;
        public int Round;
        /// <summary>The cost of the worst part after each cut, summed.</summary>
        public double Cost;

        /// <summary>Cuts the worst part, or returns null if it can't be cut there.</summary>
        public State? Cut(CutPlane plane)
        {
            if (!Parts[Worst].Cut(plane, out MeshPart above, out MeshPart below)) return null;

            var parts = new List<MeshPart>(Parts);
            parts.RemoveAt(Worst);
            parts.AddRange([above, below]);
            int worst = 0;
            for (int i = 1; i < parts.Count; i++)
                if (parts[i].Cost > parts[worst].Cost)
                    worst = i;
            return new State { Parts = [.. parts], Worst = worst, Round = Round + 1, Cost = Cost + parts[worst].Cost };
        }
    }

    private sealed class Node
    {
        /// <summary>Null if the cut couldn't be made.</summary>
        public State? State;
        public Node? Parent;
        public CutPlane Plane;
        public readonly List<Node> Children = [];
        /// <summary>The cuts to try from here, in random order.</summary>
        public CutPlane[]? Planes;
        public double BestCost = double.PositiveInfinity;
        public int Visits;
    }

    private readonly Random _random = new(options.Seed);

    /// <summary>The two halves for the best cut, or null if the part is too small to cut.</summary>
    public (MeshPart Above, MeshPart Below)? Run()
    {
        part.Close();
        var root = new Node { State = new State { Parts = [part] } };
        List<CutPlane> path = Search(root);

        Node? best = null;
        foreach (Node child in root.Children)
            if (child.BestCost < (best?.BestCost ?? double.PositiveInfinity))
                best = child;
        if (best == null) return null;

        CutPlane plane = Refine(best.Plane, path, best.BestCost);
        if (!part.Cut(plane, out MeshPart above, out MeshPart below) || !above.Close() || !below.Close()) return null;
        return (above, below);
    }

    /// <summary>Returns the best sequence of cuts, and leaves the cost of each first cut in the root's children.</summary>
    private List<CutPlane> Search(Node root)
    {
        double exploration = part.Cost / options.SearchDepth / Math.Sqrt(2);
        List<CutPlane> best = [];

        // The search tries every first cut before any second one. None of these depend on each other.
        root.Planes = Shuffled(part);
        var first = new (Node Node, double Cost, List<CutPlane> Path)[Math.Min(root.Planes.Length, options.SearchIterations)];
        Parallel.For(0, first.Length, i =>
        {
            Node node = Expand(root, root.Planes[i]);
            first[i] = (node, RollOut(node, out List<CutPlane> path), path);
        });
        foreach ((Node node, double cost, List<CutPlane> path) in first)
        {
            root.Children.Add(node);
            Record(node, cost, path);
        }

        for (int i = first.Length; i < options.SearchIterations && first.Length > 0; i++)
        {
            Node node = Choose(root);
            double cost = RollOut(node, out List<CutPlane> path);
            Record(node, cost, path);
        }
        return best;

        void Record(Node node, double cost, List<CutPlane> path)
        {
            for (Node? n = node; n != null; n = n.Parent)
            {
                if (n == root && cost < root.BestCost)
                {
                    best = path;
                    for (Node cut = node; cut.Parent != null; cut = cut.Parent) best.Insert(0, cut.Plane);
                }
                n.Visits++;
                n.BestCost = Math.Min(n.BestCost, cost);
            }
        }

        Node Choose(Node node)
        {
            while (node.State != null && node.State.Round < options.SearchDepth)
            {
                node.Planes ??= Shuffled(node.State.Parts[node.State.Worst]);
                if (node.Planes.Length == 0) break;
                if (node.Children.Count < node.Planes.Length)
                {
                    Node added = Expand(node, node.Planes[node.Children.Count]);
                    node.Children.Add(added);
                    return added;
                }

                Node next = node.Children[0];
                double lowest = double.PositiveInfinity;
                foreach (Node child in node.Children)
                {
                    double score = child.BestCost - exploration * Math.Sqrt(2 * Math.Log(node.Visits) / child.Visits);
                    if (score < lowest) (lowest, next) = (score, child);
                }
                node = next;
            }
            return node;
        }
    }

    private CutPlane[] Shuffled(MeshPart mesh)
    {
        CutPlane[] planes = [.. mesh.Candidates(options.CutsPerAxis)];
        _random.Shuffle(planes);
        return planes;
    }

    private static Node Expand(Node parent, CutPlane plane) => new() { Parent = parent, Plane = plane, State = parent.State!.Cut(plane) };

    /// <summary>Makes the cuts that are left the quick way: through the middle, along the best axis.</summary>
    private double RollOut(Node node, out List<CutPlane> path)
    {
        path = [];
        if (node.State == null) return double.PositiveInfinity;

        State state = node.State;
        while (state.Round < options.SearchDepth)
        {
            State? best = null;
            CutPlane bestPlane = default;
            double lowest = double.PositiveInfinity;
            foreach (CutPlane plane in state.Parts[state.Worst].Candidates(1))
            {
                State? next = state.Cut(plane);
                if (next == null) continue;
                double cost = Math.Max(next.Parts[^1].Cost, next.Parts[^2].Cost);
                if (cost < lowest) (lowest, best, bestPlane) = (cost, next, plane);
            }
            if (best == null) break;
            path.Add(bestPlane);
            state = best;
        }
        return state.Cost / options.SearchDepth;
    }

    /// <summary>Moves the first cut between its neighbours to where the whole sequence of cuts costs least.</summary>
    private CutPlane Refine(CutPlane plane, List<CutPlane> path, double cost)
    {
        double min = part.Min[plane.Axis] + 0.01, max = part.Max[plane.Axis] - 0.01;
        double step = Math.Max(0.01, (part.Max[plane.Axis] - part.Min[plane.Axis]) / (options.CutsPerAxis + 1));
        double left = Math.Max(min, plane.Offset - step), right = Math.Min(max, plane.Offset + step);
        double middle = plane.Offset;
        for (int i = 0; i < 10 && left + 1e-4 < right; i++)
        {
            double third = (right - left) / 3;
            (double a, double b) = (left + third, left + 2 * third);
            if (CostOf(a) < CostOf(b)) (right, middle) = (b, a);
            else (left, middle) = (a, b);
        }
        return CostOf(middle) < cost ? plane with { Offset = middle } : plane;

        double CostOf(double offset)
        {
            State? state = new State { Parts = [part] }.Cut(plane with { Offset = offset });
            for (int i = 1; i < path.Count && state != null; i++) state = state.Cut(path[i]);
            return state == null ? double.PositiveInfinity : state.Cost / options.SearchDepth;
        }
    }
}
