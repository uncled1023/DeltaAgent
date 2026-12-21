using System.Globalization;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// One measure over days, in a card: its name, its average, and a small chart. A day without a value is a gap, never a zero.
/// Touch it, or slide along it, and the day under the finger is where the average was. The website's chart.js.
/// </summary>
public sealed class DayChart : ContentView
{
    private const float Top = 10, Foot = 20, Left = 38, Right = 6;

    private readonly Trend _trend;
    private readonly IReadOnlyList<DayValue> _points;
    private readonly Label _says;
    private readonly GraphicsView _view;
    private int? _at;

    public DayChart(Trend trend, IReadOnlyList<DayValue> points)
    {
        (_trend, _points) = (trend, points);
        var average = $"Average {trend.Say(points.Where(p => p.Value is not null).Average(p => p.Value!.Value))}";
        _says = DeltaTheme.Secondary(average).Apply(l => l.VerticalOptions = LayoutOptions.Center);
        _view = new GraphicsView { HeightRequest = 132, BackgroundColor = Colors.Transparent, Drawable = new Drawn(this) };
        _view.StartInteraction += (_, e) => Read(e);
        _view.DragInteraction += (_, e) => Read(e);
        // Said in words for a screen reader, which can't slide along it.
        var last = points.LastOrDefault(p => p.Value is not null);
        SemanticProperties.SetDescription(_view, $"{trend.Label}, last {points.Count} days. {average}.{(last is null ? "" : $" Latest, {Day(last.Day)}: {trend.Say(last.Value!.Value)}.")}");
        var head = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 8 };
        head.Add(DeltaTheme.Body(trend.Label).Apply(l => l.FontAttributes = FontAttributes.Bold), 0, 0);
        head.Add(_says, 1, 0);
        Content = DeltaTheme.Card(new VerticalStackLayout { Spacing = 6, Children = { head, _view } });
    }

    private static string Day(DateOnly day) => day.ToString("MMM d", CultureInfo.CurrentCulture);

    private void Read(TouchEventArgs e)
    {
        if (e.Touches.Length == 0 || _view.Width <= Left + Right)
        {
            return;
        }
        var slot = (_view.Width - Left - Right) / _points.Count;
        var at = Math.Clamp((int)((e.Touches[0].X - Left) / slot), 0, _points.Count - 1);
        if (at == _at)
        {
            return;
        }
        _at = at;
        var p = _points[at];
        _says.Text = $"{p.Day.ToString("ddd, MMM d", CultureInfo.CurrentCulture)}: {(p.Value is { } v ? _trend.Say(v) : "no reading")}";
        _view.Invalidate();
    }

    private sealed class Drawn(DayChart chart) : IDrawable
    {
        public void Draw(ICanvas canvas, RectF area)
        {
            var (trend, points) = (chart._trend, chart._points);
            var (low, high) = WellnessForm.Scale(trend, points);
            var slot = (area.Width - Left - Right) / points.Count;
            float X(int i) => Left + slot * (i + 0.5f);
            float Y(double v) => (float)(Top + (area.Height - Top - Foot) * (1 - (v - low) / (high - low)));
            var ink = DeltaTheme.Current(DeltaTheme.Accent);

            canvas.FontSize = 11;
            canvas.FontColor = DeltaTheme.Current(DeltaTheme.TextMuted);
            canvas.StrokeSize = 1;
            canvas.StrokeColor = DeltaTheme.Current(DeltaTheme.Border);
            foreach (var mark in WellnessForm.Marks(trend, low, high))
            {
                canvas.DrawLine(Left, Y(mark), area.Width - Right, Y(mark));
                canvas.DrawString(trend.Axis(mark), 0, Y(mark) - 8, Left - 6, 16, HorizontalAlignment.Right, VerticalAlignment.Center);
            }
            canvas.DrawString(Day(points[0].Day), Left, area.Height - 16, 80, 16, HorizontalAlignment.Left, VerticalAlignment.Center);
            canvas.DrawString(Day(points[^1].Day), area.Width - Right - 80, area.Height - 16, 80, 16, HorizontalAlignment.Right, VerticalAlignment.Center);

            if (trend.Bars)
            {
                var thick = Math.Clamp(slot - 2, 1, 24);
                for (var i = 0; i < points.Count; i++)
                {
                    if (points[i].Value is { } v)
                    {
                        var top = Math.Min(Y(v), Y(low) - 1);
                        var round = Math.Min(4, Math.Min(thick / 2, Y(low) - top));
                        canvas.FillColor = i == chart._at ? DeltaTheme.Current(DeltaTheme.Text) : ink;
                        canvas.FillRoundedRectangle(X(i) - thick / 2, top, thick, Y(low) - top, round, round, 0, 0);
                    }
                }
                return;
            }
            if (chart._at is { } at)
            {
                canvas.StrokeColor = DeltaTheme.Current(DeltaTheme.TextSecondary);
                canvas.DrawLine(X(at), Top, X(at), area.Height - Foot);
            }
            canvas.StrokeColor = canvas.FillColor = ink;
            canvas.StrokeSize = 2;
            canvas.StrokeLineCap = LineCap.Round;
            var latest = Enumerable.Range(0, points.Count).LastOrDefault(i => points[i].Value is not null, -1);
            for (var i = 0; i < points.Count; i++)
            {
                if (points[i].Value is not { } v)
                {
                    continue;
                }
                var (before, after) = (i > 0 ? points[i - 1].Value : null, i + 1 < points.Count ? points[i + 1].Value : null);
                if (before is { } b)
                {
                    canvas.DrawLine(X(i - 1), Y(b), X(i), Y(v));
                }
                // The latest has its dot, the one being read, and a day with none beside it, which no line would show.
                if (i == latest || i == chart._at || (before is null && after is null))
                {
                    canvas.FillCircle(X(i), Y(v), i == chart._at ? 5 : 4);
                }
            }
        }
    }
}
