using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

using Avalonia;
using Avalonia.Media;

using CommunityToolkit.Mvvm.ComponentModel;

using FluentIcons.Common;

namespace Mirror.Models.Graphs;

/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */
/* Graphs                                                                                                                           */
/*                                                                                                                                  */
/* What the graph view draws, whichever kind of asset it came out of. A material's graph is read straight from the positions and    */
/* links the editor saved; a blueprint's, a sound cue's or a MetaSound's is put back together from what the cook kept, the way       */
/* Reflection rebuilds them, and laid out when nothing says where its nodes went.                                                   */
/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

public enum EPinShape
{
    Circle,

    /* Execution flow, the arrow */
    Exec,

    /* A container, drawn the way the editor draws each */
    Array,
    Set,
    Map,

    /* A delegate's square */
    Delegate
}

public enum ENodeStyle
{
    /* A title bar over its pins */
    Default,

    /* No title bar, the name written large across the middle: a blueprint's math and conversion nodes */
    Compact,

    /* A reroute: a single dot that wires pass through */
    Knot,

    /* A variable read: no title bar, one output named after it */
    Variable,

    /* Its title is its whole content, and its colour runs across all of it (named reroutes, anim states) */
    Pill
}

public sealed class GraphPin
{
    public GraphPin(GraphNode node, string name, bool isOutput)
    {
        Node = node;
        Name = name;
        IsOutput = isOutput;
    }

    public GraphNode Node { get; }

    /* What is written beside it, which can be nothing */
    public string Name { get; set; }

    public bool IsOutput { get; }

    public Color Color { get; set; } = Colors.White;

    public EPinShape Shape { get; set; } = EPinShape.Circle;

    /* The value an unconnected input falls back to, written inline the way a blueprint does */
    public string? DefaultValue { get; set; }

    /* The type, for the tooltip */
    public string? TypeName { get; set; }

    /* Doesn't apply to the asset as it is set up (a material output its blend mode ignores) */
    public bool IsInactive { get; set; }

    public bool IsHidden { get; set; }

    public List<GraphPin> Links { get; } = [];

    public bool IsConnected => Links.Count > 0;

    /* Where wires meet it, in graph space, worked out when its node is measured */
    public Point Anchor { get; set; }

    /* The row it sits on, in graph space */
    public Rect RowBounds { get; set; }
}

public enum EPreviewKind
{
    None,

    /* A flat colour, the way a constant's or a vector parameter's swatch shows */
    Color,

    /* A texture, read when the node first comes into view */
    Texture,

    /* The square the editor renders the node's output into, which isn't something that can be drawn here */
    Placeholder
}

public sealed class GraphNode
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public string Title { get; set; } = string.Empty;

    /* Further lines under the title, smaller */
    public List<string> Subtitles { get; } = [];

    public double X { get; set; }
    public double Y { get; set; }

    /* The colour the editor gives its title bar, or none for a plain one */
    public Color? TitleColor { get; set; }

    public ENodeStyle Style { get; set; } = ENodeStyle.Default;

    public List<GraphPin> Inputs { get; } = [];
    public List<GraphPin> Outputs { get; } = [];

    /* The note it carries, and whether the editor shows it as a bubble above the node */
    public string? Comment { get; set; }
    public bool ShowCommentBubble { get; set; }

    public EPreviewKind PreviewKind { get; set; }
    public Color PreviewColor { get; set; }

    /* The texture a preview shows, as a package path */
    public string? PreviewTexture { get; set; }

    /* A small glyph drawn before the title: "f" for a function call, the event diamond */
    public string? Glyph { get; set; }

    /* What kind of thing it is, shown on hover ("Material Expression Multiply") */
    public string? Kind { get; set; }

    /* The export it was read from, so the json can be found from the graph */
    public int ExportIndex { get; set; } = -1;

    /* Another asset the node stands for (the function a function call runs), as a package path,
     * which double clicking the node opens */
    public string? ReferencedAsset { get; set; }

    /* Its position wasn't saved, so it goes just after whatever feeds it once those are measured */
    public bool PlaceAfterInputs { get; set; }

    /* A width the node keeps whatever is in it */
    public double? FixedWidth { get; set; }

    /* Measured by the canvas, in graph space */
    public Rect Bounds { get; set; }
    public bool IsMeasured { get; set; }

    public GraphPin AddInput(string name, Color? color = null, EPinShape shape = EPinShape.Circle)
    {
        var pin = new GraphPin(this, name, false) { Color = color ?? Colors.White, Shape = shape };
        Inputs.Add(pin);

        return pin;
    }

    public GraphPin AddOutput(string name, Color? color = null, EPinShape shape = EPinShape.Circle)
    {
        var pin = new GraphPin(this, name, true) { Color = color ?? Colors.White, Shape = shape };
        Outputs.Add(pin);

        return pin;
    }

    public IEnumerable<GraphPin> Pins => Inputs.Concat(Outputs);
}

public sealed class GraphComment
{
    public string Text { get; set; } = string.Empty;

    public Rect Bounds { get; set; }

    public Color Color { get; set; } = Colors.White;

    public double FontSize { get; set; } = 18;
}

public sealed class GraphLink
{
    public GraphLink(GraphPin from, GraphPin to)
    {
        From = from;
        To = to;
    }

    /* Always the output end */
    public GraphPin From { get; }

    public GraphPin To { get; }
}

public enum ELayoutFlow
{
    /* Nothing to do: every node is where the editor saved it */
    None,

    /* Laid out left to right, the way data and execution flow */
    LeftToRight,

    /* A tree hung from a root at the top (behavior trees) */
    TopDown
}

/* One graph: the nodes, the wires between them and the comment boxes behind them */
public sealed class GraphData
{
    public List<GraphNode> Nodes { get; } = [];
    public List<GraphLink> Links { get; } = [];
    public List<GraphComment> Comments { get; } = [];

    /* How it gets its positions, when it came without any */
    public ELayoutFlow Layout { get; set; }

    public bool IsLaidOut { get; set; }

    /* Links are transitions between states, drawn as straight arrows rather than wires */
    public bool StraightLinks { get; set; }

    public GraphLink Link(GraphPin from, GraphPin to)
    {
        if (!from.IsOutput && to.IsOutput) (from, to) = (to, from);

        var link = new GraphLink(from, to);
        Links.Add(link);

        from.Links.Add(to);
        to.Links.Add(from);

        return link;
    }

    public GraphNode Add(GraphNode node)
    {
        Nodes.Add(node);

        return node;
    }
}

public enum EBookmarkKind
{
    Event,
    Entry,
    State
}

/* Something in a graph worth jumping to: an event in an event graph, a solve in a rig */
public sealed class GraphBookmark
{
    public GraphBookmark(string name, GraphNode node, EBookmarkKind kind = EBookmarkKind.Event)
    {
        Name = name;
        Node = node;
        Kind = kind;
    }

    public string Name { get; }
    public GraphNode Node { get; }
    public EBookmarkKind Kind { get; }
}

public enum EGraphKind
{
    Graph,
    EventGraph,
    Function,
    Macro,
    AnimGraph,
    StateMachine,
    State,
    Transition,
    Material,
    MaterialFunction,
    Sound,
    Rig,
    Collapsed,
    Delegate
}

/* A row of the sidebar: one graph, with the events in it and the graphs inside it */
public sealed partial class GraphEntry : ObservableObject
{
    private readonly Func<GraphData>? build;
    private GraphData? data;

    public GraphEntry(string name, EGraphKind kind, GraphData data)
    {
        Name = name;
        Kind = kind;
        this.data = data;
    }

    /* Put together the first time it is opened, since an asset can have hundreds of graphs */
    public GraphEntry(string name, EGraphKind kind, Func<GraphData> build)
    {
        Name = name;
        Kind = kind;
        this.build = build;
    }

    public string Name { get; }

    public EGraphKind Kind { get; }

    public string? Detail { get; init; }

    public GraphData Data => data ??= Build();

    /* A graph that can't be rebuilt says why, in place of the graph, rather than leaving the view empty */
    private GraphData Build()
    {
        try
        {
            return build!();
        }
        catch (Exception exception)
        {
            Serilog.Log.Warning(exception, "Could not rebuild the graph {Graph}", Name);

            var failed = new GraphData();
            var node = failed.Add(new GraphNode { Title = "Couldn't rebuild this graph", TitleColor = Color.FromRgb(0xEF, 0x6C, 0x6C), Kind = "Error" });
            node.Subtitles.Add(exception.Message.Length > 120 ? exception.Message[..119] + "…" : exception.Message);

            return failed;
        }
    }

    public ObservableCollection<GraphBookmark> Bookmarks { get; } = [];

    public ObservableCollection<GraphEntry> Children { get; } = [];

    public bool HasBookmarks => Bookmarks.Count > 0;
    public bool HasChildren => Children.Count > 0;

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isExpanded = true;

    public Icon Glyph => Kind switch
    {
        EGraphKind.EventGraph => Icon.Flow,
        EGraphKind.Function => Icon.MathFormula,
        EGraphKind.Macro => Icon.BracesVariable,
        EGraphKind.AnimGraph => Icon.Person,
        EGraphKind.StateMachine => Icon.Organization,
        EGraphKind.State => Icon.RectangleLandscape,
        EGraphKind.Transition => Icon.ArrowRight,
        EGraphKind.Material => Icon.Circle,
        EGraphKind.MaterialFunction => Icon.MathFormula,
        EGraphKind.Sound => Icon.Speaker2,
        EGraphKind.Rig => Icon.Organization,
        EGraphKind.Collapsed => Icon.BoxMultiple,
        EGraphKind.Delegate => Icon.Flash,
        _ => Icon.Flowchart
    };

    public IEnumerable<GraphEntry> SelfAndDescendants()
    {
        yield return this;

        foreach (var child in Children)
        {
            foreach (var inner in child.SelfAndDescendants()) yield return inner;
        }
    }
}

/* A heading in the sidebar and the graphs under it */
public sealed class GraphSection
{
    public GraphSection(string title)
    {
        Title = title;
    }

    public string Title { get; }

    public ObservableCollection<GraphEntry> Entries { get; } = [];

    public bool IsEmpty => Entries.Count == 0;
}

/* Every graph an asset has, the way the editor groups them */
public sealed class GraphDocument
{
    public List<GraphSection> Sections { get; } = [];

    /* The graph shown first */
    public GraphEntry? Initial { get; set; }

    /* Said above the graph, when what is drawn isn't exactly what the editor saved */
    public string? Notice { get; set; }

    public IEnumerable<GraphEntry> AllEntries => Sections.SelectMany(section => section.Entries).SelectMany(entry => entry.SelfAndDescendants());

    public int GraphCount => AllEntries.Count();

    public GraphSection Section(string title)
    {
        var section = Sections.FirstOrDefault(existing => existing.Title == title);
        if (section is not null) return section;

        section = new GraphSection(title);
        Sections.Add(section);

        return section;
    }
}
