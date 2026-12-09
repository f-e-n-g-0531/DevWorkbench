using System.Windows;
using System.Windows.Media;

namespace DevWorkbench.Desktop;

internal sealed record GraphEdge(int From, int To, int Color, bool FromTop = false, bool ToNode = false);
internal sealed record CommitGraphRow(int Node, int Color, GraphEdge[] Edges);
internal sealed record HistoryRow(VcsCommit Commit, CommitGraphRow? Graph = null, int LaneCount = 0);

internal static class CommitGraph
{
    internal static HistoryRow[] Build(VcsCommit[] commits)
    {
        var pending = new List<Lane>();
        var rows = new CommitGraphRow[commits.Length];
        var nextColor = 0;
        var laneCount = 1;
        for (var row = 0; row < commits.Length; row++)
        {
            var commit = commits[row];
            var before = pending.ToArray();
            var slot = pending.FindIndex(lane => lane.Commit == commit.Id);
            var color = slot >= 0 ? pending[slot].Color : nextColor++;
            if (slot < 0)
                slot = pending.Count;
            else
                pending.RemoveAt(slot);

            var edges = new List<GraphEdge>();
            var insertion = slot;
            foreach (var parent in commit.Parents ?? [])
            {
                var parentSlot = pending.FindIndex(lane => lane.Commit == parent);
                if (parentSlot < 0)
                {
                    parentSlot = insertion++;
                    pending.Insert(parentSlot, new(parent, parent == commit.FirstParent ? color : nextColor++));
                }
            }

            for (var i = 0; i < before.Length; i++)
            {
                var incoming = before[i];
                if (incoming.Commit == commit.Id)
                    edges.Add(new(i, slot, color, FromTop: true, ToNode: true));
                else
                {
                    var to = pending.IndexOf(incoming);
                    edges.Add(new(i, to, incoming.Color, FromTop: true));
                }
            }
            foreach (var parent in commit.Parents ?? [])
            {
                var to = pending.FindIndex(lane => lane.Commit == parent);
                edges.Add(new(slot, to, pending[to].Color));
            }
            laneCount = Math.Max(laneCount, Math.Max(slot + 1, pending.Count));
            rows[row] = new(slot, color, edges.ToArray());
        }
        return commits.Select((commit, i) => new HistoryRow(commit, rows[i], laneCount)).ToArray();
    }

    private sealed record Lane(string Commit, int Color);
}

public sealed class CommitGraphCell : FrameworkElement
{
    public static readonly DependencyProperty RowProperty = DependencyProperty.Register(nameof(Row), typeof(object),
        typeof(CommitGraphCell), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Pen[] Pens = new[] { "#EC9C25", "#6CA6DE", "#79B674", "#E2BE52", "#D86B7B", "#A286BF" }
        .Select(CreatePen).ToArray();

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
        var step = Math.Min(12, (ActualWidth - 14) / Math.Max(1, row.LaneCount - 1));
        foreach (var edge in graph.Edges)
        {
            var start = new Point(X(edge.From), edge.FromTop ? 0 : middle);
            var end = new Point(X(edge.To), edge.ToNode ? middle : height);
            var pen = Pens[edge.Color % Pens.Length];
            if (edge.From == edge.To)
            {
                drawing.DrawLine(pen, start, end);
                continue;
            }

            var curve = new StreamGeometry();
            using (var path = curve.Open())
            {
                var half = (start.Y + end.Y) / 2;
                path.BeginFigure(start, isFilled: false, isClosed: false);
                path.BezierTo(new Point(start.X, half), new Point(end.X, half), end, isStroked: true, isSmoothJoin: true);
            }
            drawing.DrawGeometry(null, pen, curve);
        }
        drawing.DrawEllipse(Pens[graph.Color % Pens.Length].Brush, null, new Point(X(graph.Node), middle), 3.5, 3.5);

        double X(int column) => 7 + column * step;
    }

    private static Pen CreatePen(string value)
    {
        var brush = (Brush)new BrushConverter().ConvertFromString(value)!;
        var pen = new Pen(brush, 1.7);
        pen.Freeze();
        return pen;
    }
}
