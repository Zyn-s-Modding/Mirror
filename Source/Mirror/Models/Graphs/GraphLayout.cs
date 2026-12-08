using System;
using System.Collections.Generic;
using System.Linq;

namespace Mirror.Models.Graphs;

/* Positions for a graph the cook kept no positions for, from its nodes' measured sizes.
 *
 * Left to right: each node goes one column after everything that feeds it, then as far right as
 * what it feeds allows, so a value sits beside what reads it the way someone wiring it by hand puts
 * it. Within a column nodes are ordered by where their neighbours are, a few sweeps each way, and
 * moved toward them without overlapping. Unconnected pieces are stacked under one another.
 *
 * Top down: a tree hung from its root, each parent centred over its children. */
public static class GraphLayout
{
    private const double ColumnGap = 90;
    private const double RowGap = 34;
    private const double ComponentGap = 140;

    public static void Run(GraphData graph)
    {
        if (graph.Nodes.Count == 0) return;

        switch (graph.Layout)
        {
            case ELayoutFlow.TopDown:
                TopDown(graph);
                break;

            default:
                LeftToRight(graph);
                break;
        }
    }

    private static Dictionary<GraphNode, List<GraphNode>> Edges(GraphData graph, bool forward)
    {
        var edges = graph.Nodes.ToDictionary(node => node, _ => new List<GraphNode>());

        foreach (var link in graph.Links)
        {
            var from = link.From.Node;
            var to = link.To.Node;

            if (ReferenceEquals(from, to) || !edges.ContainsKey(from) || !edges.ContainsKey(to)) continue;

            if (forward)
            {
                if (!edges[from].Contains(to)) edges[from].Add(to);
            }
            else
            {
                if (!edges[to].Contains(from)) edges[to].Add(from);
            }
        }

        return edges;
    }

    private static List<List<GraphNode>> Components(GraphData graph)
    {
        var neighbours = graph.Nodes.ToDictionary(node => node, _ => new HashSet<GraphNode>());

        foreach (var link in graph.Links)
        {
            if (!neighbours.ContainsKey(link.From.Node) || !neighbours.ContainsKey(link.To.Node)) continue;

            neighbours[link.From.Node].Add(link.To.Node);
            neighbours[link.To.Node].Add(link.From.Node);
        }

        var seen = new HashSet<GraphNode>();
        var components = new List<List<GraphNode>>();

        foreach (var start in graph.Nodes)
        {
            if (!seen.Add(start)) continue;

            var component = new List<GraphNode>();
            var stack = new Stack<GraphNode>();
            stack.Push(start);

            while (stack.Count > 0)
            {
                var node = stack.Pop();
                component.Add(node);

                foreach (var next in neighbours[node])
                {
                    if (seen.Add(next)) stack.Push(next);
                }
            }

            /* Kept in the order the nodes were added, which is the order they were read in */
            var order = graph.Nodes.Select((node, at) => (node, at)).ToDictionary(pair => pair.node, pair => pair.at);
            component.Sort((a, b) => order[a].CompareTo(order[b]));

            components.Add(component);
        }

        return components;
    }

    private static void LeftToRight(GraphData graph)
    {
        var successors = Edges(graph, true);
        var predecessors = Edges(graph, false);

        var top = 0.0;

        foreach (var component in Components(graph))
        {
            var height = LayoutComponent(component, successors, predecessors, top);
            top += height + ComponentGap;
        }
    }

    private static double LayoutComponent(List<GraphNode> nodes, Dictionary<GraphNode, List<GraphNode>> successors,
        Dictionary<GraphNode, List<GraphNode>> predecessors, double top)
    {
        var inComponent = nodes.ToHashSet();

        /* Order the nodes so that each comes after what feeds it, dropping the edges that close a loop */
        var order = new List<GraphNode>();
        var state = new Dictionary<GraphNode, int>();
        var backEdges = new HashSet<(GraphNode, GraphNode)>();

        void Visit(GraphNode node)
        {
            state[node] = 1;

            foreach (var next in successors[node])
            {
                if (!inComponent.Contains(next)) continue;

                var nextState = state.GetValueOrDefault(next);

                if (nextState == 1) backEdges.Add((node, next));
                else if (nextState == 0) Visit(next);
            }

            state[node] = 2;
            order.Add(node);
        }

        foreach (var node in nodes.Where(node => predecessors[node].Count == 0)) if (state.GetValueOrDefault(node) == 0) Visit(node);
        foreach (var node in nodes) if (state.GetValueOrDefault(node) == 0) Visit(node);

        order.Reverse();

        IEnumerable<GraphNode> Next(GraphNode node) => successors[node].Where(next => inComponent.Contains(next) && !backEdges.Contains((node, next)));
        IEnumerable<GraphNode> Previous(GraphNode node) => predecessors[node].Where(previous => inComponent.Contains(previous) && !backEdges.Contains((previous, node)));

        /* Longest path from a source */
        var layer = new Dictionary<GraphNode, int>();

        foreach (var node in order)
        {
            layer[node] = Previous(node).Select(previous => layer.GetValueOrDefault(previous) + 1).DefaultIfEmpty(0).Max();
        }

        /* Pulled right, up against the first thing that reads it */
        for (var at = order.Count - 1; at >= 0; at--)
        {
            var node = order[at];
            var next = Next(node).ToList();

            if (next.Count > 0) layer[node] = Math.Max(layer[node], next.Min(successor => layer[successor]) - 1);
        }

        var columns = layer.GroupBy(pair => pair.Value).OrderBy(group => group.Key).Select(group => group.Select(pair => pair.Key).ToList()).ToList();

        /* Order within columns by the average position of neighbours, sweeping both ways */
        var position = new Dictionary<GraphNode, double>();

        void Number()
        {
            foreach (var column in columns)
            {
                for (var at = 0; at < column.Count; at++) position[column[at]] = at;
            }
        }

        Number();

        for (var sweep = 0; sweep < 6; sweep++)
        {
            var forward = sweep % 2 == 0;
            var sequence = forward ? columns.Skip(1) : columns.AsEnumerable().Reverse().Skip(1);

            foreach (var column in sequence)
            {
                var keys = column.ToDictionary(node => node, node =>
                {
                    var neighbours = (forward ? Previous(node) : Next(node)).ToList();
                    return neighbours.Count == 0 ? position[node] : neighbours.Average(neighbour => position[neighbour]);
                });

                column.Sort((a, b) => keys[a].CompareTo(keys[b]));

                for (var at = 0; at < column.Count; at++) position[column[at]] = at;
            }
        }

        /* Columns left to right, each as wide as its widest node */
        var x = 0.0;
        foreach (var column in columns)
        {
            var width = column.Max(node => node.Bounds.Width);

            foreach (var node in column)
            {
                /* Right aligned in its column, so wires into the next one are short */
                node.X = x + (width - node.Bounds.Width);
            }

            x += width + ColumnGap;
        }

        /* Stacked first, then each column eased toward its neighbours without overlapping */
        foreach (var column in columns)
        {
            var y = 0.0;
            foreach (var node in column)
            {
                node.Y = y;
                y += node.Bounds.Height + RowGap;
            }
        }

        for (var pass = 0; pass < 4; pass++)
        {
            var forward = pass % 2 == 0;
            var sequence = forward ? columns : columns.AsEnumerable().Reverse().ToList();

            foreach (var column in sequence)
            {
                var wanted = column.Select(node =>
                {
                    var neighbours = Previous(node).Concat(Next(node)).ToList();
                    if (neighbours.Count == 0) return node.Y;

                    return neighbours.Average(neighbour => neighbour.Y + neighbour.Bounds.Height / 2) - node.Bounds.Height / 2;
                }).ToList();

                Place(column, wanted);
            }
        }

        var minY = nodes.Min(node => node.Y);
        var maxY = nodes.Max(node => node.Y + node.Bounds.Height);

        foreach (var node in nodes) node.Y += top - minY;

        return maxY - minY;
    }

    /* Puts each node of a column as near as it can to where it wants to be, in order, without overlaps */
    private static void Place(List<GraphNode> column, List<double> wanted)
    {
        var y = new double[column.Count];

        for (var at = 0; at < column.Count; at++)
        {
            y[at] = wanted[at];

            if (at > 0) y[at] = Math.Max(y[at], y[at - 1] + column[at - 1].Bounds.Height + RowGap);
        }

        /* Pushed back up where the pushing down overshot */
        for (var at = column.Count - 2; at >= 0; at--)
        {
            var limit = y[at + 1] - column[at].Bounds.Height - RowGap;
            if (y[at] > limit) y[at] = Math.Max(limit, wanted[at] - 400);
        }

        for (var at = 1; at < column.Count; at++)
        {
            y[at] = Math.Max(y[at], y[at - 1] + column[at - 1].Bounds.Height + RowGap);
        }

        for (var at = 0; at < column.Count; at++) column[at].Y = y[at];
    }

    private static void TopDown(GraphData graph)
    {
        var children = Edges(graph, true);
        var parents = Edges(graph, false);

        var roots = graph.Nodes.Where(node => parents[node].Count == 0).ToList();
        if (roots.Count == 0) roots.Add(graph.Nodes[0]);

        var placed = new HashSet<GraphNode>();
        var nextX = 0.0;
        const double gapX = 40;
        const double gapY = 70;

        double Lay(GraphNode node, double y)
        {
            placed.Add(node);
            node.Y = y;

            var kids = children[node].Where(child => !placed.Contains(child)).ToList();

            if (kids.Count == 0)
            {
                node.X = nextX;
                nextX += node.Bounds.Width + gapX;

                return node.X + node.Bounds.Width / 2;
            }

            var centres = kids.Select(child => Lay(child, y + node.Bounds.Height + gapY)).ToList();
            var centre = (centres.First() + centres.Last()) / 2;

            node.X = centre - node.Bounds.Width / 2;
            nextX = Math.Max(nextX, node.X + node.Bounds.Width + gapX);

            return centre;
        }

        foreach (var root in roots) Lay(root, 0);

        foreach (var node in graph.Nodes.Where(node => !placed.Contains(node))) Lay(node, 0);
    }
}
