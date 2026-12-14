using System.Windows;
using System.Windows.Media;

namespace DevWorkbench.Desktop;

internal sealed record GraphEdge(int From, int To, int Color, bool FromTop = false, bool ToNode = false, bool JoinsLane = false);
internal sealed record CommitGraphRow(int Node, int Color, bool IsMerge, int LaneCount, GraphEdge[] Edges);
internal sealed class HistoryRow(VcsCommit commit, CommitGraphRow? graph = null, double laneSpacing = 0)
{
    public VcsCommit Commit { get; } = commit;
    public CommitGraphRow? Graph { get; } = graph;
    public double LaneSpacing { get; } = laneSpacing;
    public double GraphWidth { get; } = graph is null ? 0 : 17 + (graph.LaneCount - 1) * laneSpacing;
    public Brush? ReferenceColor => Graph is { } row ? CommitGraphCell.LaneBrush(row.Color) : null;
    public string[] ReferenceLabels { get; } = commit.References.Split("  ·  ", StringSplitOptions.RemoveEmptyEntries);
    public string? FirstReference => ReferenceLabels.FirstOrDefault();
    public string ExtraReferences => ReferenceLabels.Length > 1 ? $"+{ReferenceLabels.Length - 1}" : "";
}

internal static class CommitGraph
{
    internal static HistoryRow[] Build(VcsCommit[] commits)
    {
        var lanes = new List<Lane?>();
        var pending = new Dictionary<string, int>(StringComparer.Ordinal);
        var rows = new CommitGraphRow[commits.Length];
        var nextColor = 0;
        var laneCount = 1;
        for (var row = 0; row < commits.Length; row++)
        {
            var commit = commits[row];
            var alreadyPending = pending.Remove(commit.Id, out var slot);
            if (!alreadyPending)
                slot = FindFreeLane(0);
            var color = alreadyPending ? lanes[slot]!.Color : nextColor++;
            var edges = new List<GraphEdge>(lanes.Count);
            for (var i = 0; i < lanes.Count; i++)
            {
                if (lanes[i] is { } lane)
                    edges.Add(new(i, i, lane.Color, FromTop: true, ToNode: i == slot));
            }

            lanes[slot] = null;
            var parents = commit.Parents ?? [];
            var rightmostLane = Math.Max(slot, lanes.Count - 1);
            // Keep every continuing branch in its column until it joins another branch.
            for (var i = 0; i < parents.Length; i++)
            {
                var parent = parents[i];
                var joinsLane = pending.TryGetValue(parent, out var destination);
                if (!joinsLane)
                {
                    destination = i == 0 ? slot : FindFreeLane(slot + 1);
                    lanes[destination] = new(i == 0 ? color : nextColor++);
                    pending.Add(parent, destination);
                }
                var edgeColor = i == 0 ? color : lanes[destination]!.Color;
                edges.Add(new(slot, destination, edgeColor, JoinsLane: joinsLane));
                rightmostLane = Math.Max(rightmostLane, destination);
            }
            while (lanes.Count > 0 && lanes[^1] is null)
                lanes.RemoveAt(lanes.Count - 1);
            laneCount = Math.Max(laneCount, rightmostLane + 1);
            rows[row] = new(slot, color, parents.Length > 1, rightmostLane + 1, edges.ToArray());
        }
        // Very wide histories share a smaller spacing across all rows so the columns still line up.
        var spacing = Math.Min(12, 360d / Math.Max(1, laneCount - 1));
        return commits.Select((commit, i) => new HistoryRow(commit, rows[i], spacing)).ToArray();

        int FindFreeLane(int start)
        {
            for (var i = start; i < lanes.Count; i++)
                if (lanes[i] is null)
                    return i;
            lanes.Add(null);
            return lanes.Count - 1;
        }
    }

    private sealed record Lane(int Color);
}

public sealed class CommitGraphCell : FrameworkElement
{
    public static readonly DependencyProperty RowProperty = DependencyProperty.Register(nameof(Row), typeof(object),
        typeof(CommitGraphCell), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Pen[] Pens = new[]
        { "#CF800B", "#BA9500", "#D2404B", "#629A27", "#268FBA", "#9E60B0", "#148F86",
          "#C84A81", "#5868CC", "#A27753", "#638D09", "#C66C3D", "#477BB7", "#7D8490" }
        .Select(CreatePen).ToArray();

    internal static Brush LaneBrush(int color) => Pens[color % Pens.Length].Brush;

    public object? Row
    {
        get => GetValue(RowProperty);
        set => SetValue(RowProperty, value);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        if (Row is not HistoryRow { Graph: { } graph } row)
            return;

        var height = ActualHeight;
        var middle = height / 2;
        var radius = Math.Min(row.LaneSpacing * 0.42, 4.8);
        foreach (var edge in graph.Edges)
        {
            var start = new Point(X(edge.From), edge.FromTop ? 0 : middle);
            var end = new Point(X(edge.To), edge.ToNode ? middle : height);
            var pen = Pens[edge.Color % Pens.Length];
            if (graph.IsMerge && edge.ToNode)
                end.Y -= radius;
            if (edge.From == edge.To)
            {
                if (graph.IsMerge && !edge.FromTop)
                    start.Y += radius;
                drawing.DrawLine(pen, start, end);
                continue;
            }

            var curve = new StreamGeometry();
            using (var path = curve.Open())
            {
                var direction = Math.Sign(end.X - start.X);
                if (graph.IsMerge)
                    start.X += direction * radius;
                var bend = Math.Min(8, Math.Abs(end.X - start.X) * 0.65);
                var shoulder = Math.Min(6, (end.Y - start.Y) * 0.5);
                path.BeginFigure(start, isFilled: false, isClosed: false);
                path.LineTo(new Point(end.X - direction * bend, start.Y), isStroked: true, isSmoothJoin: true);
                path.QuadraticBezierTo(new Point(end.X, start.Y), new Point(end.X, start.Y + shoulder),
                    isStroked: true, isSmoothJoin: true);
                if (!edge.JoinsLane)
                    path.LineTo(end, isStroked: true, isSmoothJoin: true);
            }
            drawing.DrawGeometry(null, pen, curve);
        }
        var node = new Point(X(graph.Node), middle);
        var nodePen = Pens[graph.Color % Pens.Length];
        if (graph.IsMerge)
        {
            drawing.DrawEllipse(null, nodePen, node, radius, radius);
            var chevron = radius * 0.42;
            var tip = new Point(node.X, node.Y + chevron * 0.55);
            drawing.DrawLine(nodePen, new Point(node.X - chevron, node.Y - chevron * 0.45), tip);
            drawing.DrawLine(nodePen, tip, new Point(node.X + chevron, node.Y - chevron * 0.45));
        }
        else
        {
            var dot = Math.Min(2.35, row.LaneSpacing * 0.4);
            drawing.DrawEllipse(nodePen.Brush, null, node, dot, dot);
        }

        double X(int column) => 8 + column * row.LaneSpacing;
    }

    private static Pen CreatePen(string value)
    {
        var brush = (Brush)new BrushConverter().ConvertFromString(value)!;
        var pen = new Pen(brush, 1.25);
        pen.Freeze();
        return pen;
    }
}
