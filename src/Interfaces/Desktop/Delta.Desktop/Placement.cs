namespace Delta.Desktop;

/// <summary>Where the windows go, worked out apart from them so it can be tested.</summary>
internal static class Placement
{
    /// <summary>Delta's window around a middle point, kept whole on the screen it's nearest to. No point: the bottom right corner.</summary>
    public static Rectangle Corner(Point? middle, int size, Rectangle work, int margin)
    {
        var at = middle is { } m ? new Point(m.X - size / 2, m.Y - size / 2) : new Point(work.Right - size - margin, work.Bottom - size - margin);
        return Inside(new Rectangle(at, new Size(size, size)), work);
    }

    /// <summary>The panel beside Delta: above it if there's room, else below, else on the side with more of it.</summary>
    public static Rectangle Beside(Rectangle delta, Size panel, Rectangle work, int gap)
    {
        panel = new Size(Math.Min(panel.Width, work.Width), Math.Min(panel.Height, work.Height));
        var x = delta.Left + delta.Width / 2 > work.Left + work.Width / 2 ? delta.Right - panel.Width : delta.Left;
        if (delta.Top - gap - panel.Height >= work.Top)
        {
            return Inside(new Rectangle(new Point(x, delta.Top - gap - panel.Height), panel), work);
        }
        if (delta.Bottom + gap + panel.Height <= work.Bottom)
        {
            return Inside(new Rectangle(new Point(x, delta.Bottom + gap), panel), work);
        }
        var left = delta.Left - work.Left >= work.Right - delta.Right;
        return Inside(new Rectangle(new Point(left ? delta.Left - gap - panel.Width : delta.Right + gap, delta.Bottom - panel.Height), panel), work);
    }

    public static Rectangle Inside(Rectangle r, Rectangle work) => new(
        Math.Clamp(r.X, work.Left, Math.Max(work.Left, work.Right - r.Width)),
        Math.Clamp(r.Y, work.Top, Math.Max(work.Top, work.Bottom - r.Height)), r.Width, r.Height);
}
