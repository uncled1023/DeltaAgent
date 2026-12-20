using System.Diagnostics;
using Microsoft.Maui.Graphics.Platform;
using ACanvas = Android.Graphics.Canvas;
using AColor = Android.Graphics.Color;
using APaint = Android.Graphics.Paint;

namespace Delta.Phone;

/// <summary>What Delta is doing, shown by the shape it takes (docs/design/README.md, "Its shapes").</summary>
public enum OrbState
{
    Idle,        // the shell opens and it looks at you
    Listening,   // a sound wave through the middle, running in from the edges with your voice
    Thinking,    // the two crystals
    Speaking,    // the same wave, running out from the centre
    Happy,       // a check mark (done, saved, sent)
    Concerned,   // a question mark: something needs you
    Offline,     // the orb, gray, with broken links: Delta can't be reached
    Error,       // a question mark: something went wrong
}

/// <summary>
/// Delta as it looks now (docs/design/README.md, "Its shapes"): the network that changes shape, in a
/// <see cref="GraphicsView"/> that animates while it's on screen. Set <see cref="State"/>, and while listening feed the microphone level (0..1) to <see cref="Level"/>. Each size has a
/// network of its own, picked by the size it's shown at, so it can glide between sizes.
/// </summary>
public sealed class DeltaShape : GraphicsView
{
    private readonly DeltaShapeDrawable _drawable = new();
    private IDispatcherTimer? _timer;

    /// <summary>How much bigger its canvas is than the size it reads as: room for its light.</summary>
    public const float Room = 1.5f;

    public DeltaShape(double size = 48)
    {
        Drawable = _drawable;
        WidthRequest = size;
        HeightRequest = size;
        BackgroundColor = Colors.Transparent;
        Loaded += (_, _) => StartTimer();
        Unloaded += (_, _) => StopTimer();
    }

    public OrbState State
    {
        get => _drawable.State;
        set => _drawable.State = value;
    }

    /// <summary>Microphone level, 0..1, while listening.</summary>
    public float Level
    {
        set => _drawable.Level = Math.Clamp(value, 0f, 1f);
    }

    private void StartTimer()
    {
        if (_timer is not null || Dispatcher is null)
        {
            Invalidate();
            return;
        }
        _timer = Dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(16);
        _timer.Tick += (_, _) => Invalidate();
        _timer.Start();
    }

    private void StopTimer()
    {
        _timer?.Stop();
        _timer = null;
    }
}

/// <summary>
/// Runs the network for <see cref="DeltaShape"/> and for the assistant overlay's view: the clock, which size's network is shown, where it looks and when it
/// blinks (as the desktop app's orb.js does, with nobody's pointer to follow), and the voice it hears.
/// </summary>
public sealed class DeltaShapeDrawable : IDrawable
{
    private readonly Dictionary<NetworkSize, DeltaNetwork> _nets = [];
    private DeltaNetwork? _net;
    private NetworkSize _size;
    private OrbState _state = OrbState.Idle;
    private double _now, _nextBlink = 3, _blinkAt = -9;
    private long _last;
    private volatile float _level = -1;

    public OrbState State
    {
        get => _state;
        set
        {
            if (_state == value)
            {
                return;
            }
            _state = value;
            _level = -1;
            _nextBlink = _now + 3;
            if (_net is not null)
            {
                _net.Hear(null);
                _net.SetState(ShapeOf(value));
            }
        }
    }

    /// <summary>What it hears while listening; anything else it makes up.</summary>
    public float Level
    {
        set => _level = value;
    }

    /// <summary>The app's states, in the shapes Delta has: the same as the website's and the desktop app's.</summary>
    private static string ShapeOf(OrbState state) => state switch
    {
        OrbState.Listening => "listening",
        OrbState.Thinking => "thinking",
        OrbState.Speaking => "speaking",
        OrbState.Happy => "done",
        OrbState.Concerned or OrbState.Error => "needs",
        OrbState.Offline => "offline",
        _ => "ready",
    };

    /// <summary>The network for a size on screen: full 170 and up, corner 70 to 170, watch 34 to 70, taskbar below.</summary>
    private static NetworkSize SizeFor(double size) =>
        size >= 170 ? NetworkSize.Full : size >= 70 ? NetworkSize.Corner : size >= 34 ? NetworkSize.Watch : NetworkSize.Taskbar;

    private void Use(NetworkSize size)
    {
        _size = size;
        var fresh = !_nets.TryGetValue(size, out var net);
        if (fresh)
        {
            _nets[size] = net = new DeltaNetwork(size);
        }
        _net = net!;
        _net.Hear(null);
        _net.SetState(ShapeOf(_state));
        // A network seen for the first time arrives already in its shape, not building it from the resting orb.
        for (var i = 0; fresh && i < 150; i++)
        {
            Advance(1 / 60.0);
        }
    }

    private void Advance(double dt)
    {
        _now += dt;
        if (_now > _nextBlink)
        {
            _blinkAt = _now;
            _nextBlink = _now + 2.6 + Random.Shared.NextDouble() * 3.6;
        }
        // Looking at you, it looks around by itself.
        var t = Math.Floor(_now / 2.6);
        var (gx, gy) = _state == OrbState.Idle ? (Math.Sin(t * 2.4) * .5, Math.Sin(t * 4.1) * .3) : (0, 0);
        _net!.Input(gx, gy, Math.Max(0, 1 - Math.Abs(_now - _blinkAt - .11) / .11));
        _net.Advance(dt);
    }

    public void Draw(ICanvas canvas, RectF rect)
    {
        var size = SizeFor(Math.Min(rect.Width, rect.Height));
        if (_net is null || size != _size)
        {
            Use(size);
        }
        var stamp = Stopwatch.GetTimestamp();
        var dt = _last == 0 ? 1 / 60.0 : Math.Min(.1, Stopwatch.GetElapsedTime(_last, stamp).TotalSeconds);
        _last = stamp;
        if (_state == OrbState.Listening && _level >= 0)
        {
            _net!.Hear(_level);
        }
        for (; dt > 0; dt -= 1 / 60.0)
        {
            Advance(Math.Min(dt, 1 / 60.0));
        }
        _net!.Render(canvas, rect);
    }
}

/// <summary>The sizes Delta's network comes in: each has its own, simpler as it gets smaller, never scaled down.</summary>
public enum NetworkSize
{
    Full,
    Corner,
    Watch,
    Taskbar,
}

/// <summary>
/// Delta as a network that rebuilds itself: a port of the website's js/shapes.js (the reference is
/// docs/design/delta-shapes.html). A shape is a graph: neurons and the links between them. To change shape, neurons
/// already there travel to the nearest place that needs one, missing ones split off a neighbor, spare ones are absorbed,
/// and links are cut and grown one by one. Nothing is masked or bent: a gap is a place with no neurons or links.
/// Everything is light added together (the page's 'lighter' compositing, done here with a layer and PorterDuff ADD,
/// since MAUI Graphics ignores blend modes on Android).
/// </summary>
public sealed class DeltaNetwork
{
    // ---- looks: neurons in the shell, middle and core; radius; line core and halo (width, strength); neuron size;
    // whiteness; bloom; and for the signs, rings per tube, tube radius and step ----
    private sealed record LookOf(int Shell, int Mid, int Core, double R, double Line0, double Line1, double Halo0, double Halo1,
        double Dot, double White, double Bloom, int Rings = 0, double Tube = 0, double Step = 0);

    private static LookOf LookFor(NetworkSize size) => size switch
    {
        NetworkSize.Corner => new(52, 14, 12, .35, .0044, .5, .014, .13, .0095, .32, 1, 6, .235, .21),
        NetworkSize.Watch => new(20, 0, 4, .41, .017, .85, .045, .16, .024, .42, .3),
        NetworkSize.Taskbar => new(9, 0, 1, .43, .042, 1, .09, .16, .042, .48, .5),
        _ => new(96, 36, 28, .3, .0016, .38, .007, .11, .0055, .25, 1, 7, .215, .15),
    };

    private static readonly Dictionary<string, Rgb[]> Pal = new()
    {
        ["rest"] = Hexes("#3b5bdb", "#7048e8", "#1098ad", "#ae3ec9"),
        ["ready"] = Hexes("#3b5bdb", "#7048e8", "#1098ad", "#ae3ec9"),
        ["listening"] = Hexes("#0b7285", "#1098ad", "#3b5bdb", "#0ca678"),
        ["thinking"] = Hexes("#6741d9", "#9c36b5", "#d6336c", "#4263eb"),
        ["speaking"] = Hexes("#364fc7", "#1c7ed6", "#7048e8", "#0c8599"),
        ["done"] = Hexes("#087f5b", "#0ca678", "#1098ad", "#5c940d"),
        ["needs"] = Hexes("#d9480f", "#f08c00", "#fab005", "#e8590c"),
        ["offline"] = Hexes("#495057", "#868e96", "#adb5bd", "#6c757d"),
    };

    private static Rgb[] Hexes(params string[] hex) => hex.Select(Rgb.Parse).ToArray();

    private readonly NetworkSize _size;
    private readonly LookOf _look;
    private readonly bool _few, _flat, _full;
    private readonly Lehmer _rand = new(11);
    private readonly Dictionary<string, Shape> _shapes = [];

    public DeltaNetwork(NetworkSize size)
    {
        _size = size;
        _look = LookFor(size);
        _few = size is NetworkSize.Watch or NetworkSize.Taskbar;
        _flat = size == NetworkSize.Taskbar;
        _full = size == NetworkSize.Full;
        _cols = Pal["rest"].ToArray();
        for (var m = 0; m < _motes.Length; m++)
        {
            _motes[m] = new Mote(_rand.Next() * 6.283, 1.05 + _rand.Next() * .7, _rand.Next() * 1.6 - .8, .05 + _rand.Next() * .12, .4 + _rand.Next() * .8);
        }

        var add = new Android.Graphics.PorterDuffXfermode(Android.Graphics.PorterDuff.Mode.Add!);
        _fill = new APaint(Android.Graphics.PaintFlags.AntiAlias);
        _fill.SetStyle(APaint.Style.Fill);
        _fill.SetXfermode(add);
        _grad = new APaint(Android.Graphics.PaintFlags.AntiAlias);
        _grad.SetStyle(APaint.Style.Fill);
        _grad.SetXfermode(add);
        _stroke = new APaint(Android.Graphics.PaintFlags.AntiAlias);
        _stroke.SetStyle(APaint.Style.Stroke);
        _stroke.StrokeCap = APaint.Cap.Round;
        _stroke.SetXfermode(add);

        Become("rest");
    }

    // ---------- shapes ----------

    private static double Clamp(double x, double a, double b) => Math.Max(a, Math.Min(b, x));
    private static double Smooth(double f) => f * f * (3 - 2 * f);

    /// <summary>Points spread evenly over a sphere.</summary>
    private static List<V3> Fib(int n, double r)
    {
        var p = new List<V3>(n);
        for (var i = 0; i < n; i++)
        {
            var y = 1 - i / (double)(n - 1) * 2;
            var q = Math.Sqrt(1 - y * y);
            var t = Math.PI * (3 - Math.Sqrt(5)) * i;
            p.Add(new V3(Math.Cos(t) * q * r, y * r, Math.Sin(t) * q * r));
        }
        return p;
    }

    /// <summary>Points scattered through a ball, between two radii.</summary>
    private static List<V3> Ball(Lehmer rnd, int n, double r0, double r1)
    {
        var p = new List<V3>(n);
        while (p.Count < n)
        {
            var v = new V3(rnd.Next() * 2 - 1, rnd.Next() * 2 - 1, rnd.Next() * 2 - 1);
            var d = v.Length;
            if (d > 1 || d < .05)
            {
                continue;
            }
            var r = r0 + (r1 - r0) * Math.Cbrt(rnd.Next());
            p.Add(v / d * r);
        }
        return p;
    }

    /// <summary>Each neuron links to its nearest three, as in today's orb, unless something is in the way.</summary>
    private List<(int A, int B)> Nearest(IReadOnlyList<V3> pts, double? reach = null, Func<V3, V3, bool>? ok = null)
    {
        var limit = reach ?? .62 * Math.Sqrt(96.0 / _look.Shell);
        var edges = new List<(int, int)>();
        var near = new List<(double D, int J)>();
        for (var i = 0; i < pts.Count; i++)
        {
            near.Clear();
            for (var j = 0; j < pts.Count; j++)
            {
                var d = V3.Dist(pts[i], pts[j]);
                if (j != i && d < limit && d > .001)
                {
                    near.Add((d, j));
                }
            }
            foreach (var (_, j) in near.OrderBy(x => x.D).Take(3))
            {
                if (ok is null || ok(pts[i], pts[j]))
                {
                    edges.Add((i, j));
                }
            }
        }
        return edges;
    }

    /// <summary>One network, always: any piece that isn't joined to the rest gets a link to its nearest neighbor outside the piece.</summary>
    private static List<(int A, int B)> Join(IReadOnlyList<V3> pts, List<(int A, int B)> edges)
    {
        var up = Enumerable.Range(0, pts.Count).ToArray();
        int Root(int i)
        {
            while (up[i] != i)
            {
                i = up[i] = up[up[i]];
            }
            return i;
        }
        foreach (var (a, b) in edges)
        {
            up[Root(a)] = Root(b);
        }
        while (true)
        {
            var home = Root(0);
            (double D, int I, int J)? best = null;
            for (var i = 0; i < pts.Count; i++)
            {
                if (Root(i) != home)
                {
                    continue;
                }
                for (var j = 0; j < pts.Count; j++)
                {
                    if (Root(j) == home)
                    {
                        continue;
                    }
                    var d = V3.Dist(pts[i], pts[j]);
                    if (best is null || d < best.Value.D)
                    {
                        best = (d, i, j);
                    }
                }
            }
            if (best is not { } b2)
            {
                return edges;
            }
            edges.Add((b2.I, b2.J));
            up[Root(b2.J)] = home;
        }
    }

    private static Shape Tidy(List<V3> pts, List<(int A, int B)> edges, Func<V3, int, double> order)
    {
        var seen = new HashSet<(int, int)>();
        var kept = edges.Where(e => e.A != e.B && seen.Add((Math.Min(e.A, e.B), Math.Max(e.A, e.B)))).ToList();
        return new Shape
        {
            Pts = pts.ToArray(),
            Edges = kept,
            Order = pts.Select((p, i) => Clamp(order(p, i), 0, 1)).ToArray(),
            Lid = new double?[pts.Count],
        };
    }

    private Shape Layered(List<V3> pts, List<(int A, int B)> edges)
    {
        var s = Tidy(pts, Join(pts, edges), (p, _) => (1 - p.Y) / 2);
        s.Turn = true;
        return s;
    }

    // Today's orb is where everything starts: an outer shell, a middle one, and a loose core.
    private Shape Orb()
    {
        var pts = Fib(_look.Shell, 1);
        if (_look.Mid > 0)
        {
            pts.AddRange(Fib(_look.Mid, .62));
        }
        pts.AddRange(Ball(new Lehmer(7), _look.Core, .1, .4));
        return Layered(pts, Nearest(pts));
    }

    private Shape Broken()
    {
        var s = Orb();
        var rnd = new Lehmer(4);
        s.Edges = s.Edges.Where(_ => rnd.Next() < .6).ToList();
        return s;
    }

    /// <summary>
    /// The same orb with its front opened. The outer shell draws back to a ring; from each neuron on the ring a branch
    /// runs inward, forks, and ends on the middle shell; some go on to the core, which you see through the opening.
    /// </summary>
    private Shape Eye(int seed, double wide, int count)
    {
        var rnd = new Lehmer(seed);
        static V3 At(double th, double a, double r) => new(Math.Sin(th) * Math.Cos(a) * r, Math.Sin(th) * Math.Sin(a) * r, Math.Cos(th) * r);
        static double Theta(V3 p) => Math.Acos(Clamp(p.Z / (p.Length is var l and > 0 ? l : 1), -1, 1));
        double lip = wide + .3, inner = wide + .06;
        var pts = new List<V3>();
        var edges = new List<(int A, int B)>();
        var lid = new Dictionary<int, double>();
        int Add(V3 p, double? f = null)
        {
            if (f is { } x)
            {
                lid[pts.Count] = x;
            }
            pts.Add(p);
            return pts.Count - 1;
        }
        var outer = Fib(_look.Shell, 1).Where(p => Theta(p) > lip + .1).Select(p => Add(p)).ToList();
        var mid = Fib(_look.Mid, .62).Where(p => Theta(p) > inner + .12).Select(p => Add(p)).ToList();
        var core = Ball(new Lehmer(7), _look.Core, .1, .4).Select(p => Add(new V3(p.X * .5, p.Y * .5, p.Z * .6 - .12))).ToList();
        bool Block(V3 a, V3 b) => !new[] { .2, .4, .6, .8 }.Any(f =>
        {
            var m = V3.Lerp(a, b, f);
            var r = m.Length;
            return r > .5 && m.Z > 0 && Theta(m) < inner + (r - .62) / .38 * (lip - inner) - .02;
        });
        edges.AddRange(Nearest(pts, null, Block));
        List<int> Closest(int i, List<int> list, int n) => list.OrderBy(a => V3.Dist(pts[a], pts[i])).Take(n).ToList();
        var ring = new List<int>();
        for (var i = 0; i < count; i++)
        {
            var a = (i + (rnd.Next() - .5) * .55) / count * 6.2832;
            var root = Add(At(lip + (rnd.Next() - .5) * .09, a, 1), 0);
            ring.Add(root);
            foreach (var j0 in Closest(root, outer, 2))
            {
                edges.Add((root, j0));
            }
            var bend = (rnd.Next() - .5) * .12;
            var knee = .35 + rnd.Next() * .2;
            V3 Down(double f, double w) => At(lip + (inner - lip) * f, a + bend * f + w, 1 - .38 * f);
            var j = Add(Down(knee, 0), knee);
            edges.Add((root, j));
            int[] ways = rnd.Next() < .6 ? [-1, 1] : [0];
            foreach (var way in ways)
            {
                var end = rnd.Next() < .25 ? .78 : 1;
                var w = way * 6.2832 / count * .27;
                var from = j;
                foreach (var f in new[] { knee + (end - knee) * .5, end })
                {
                    var me = Add(Down(f, w * Math.Min(1, f * 1.3) + (rnd.Next() - .5) * .03), f);
                    edges.Add((from, me));
                    from = me;
                }
                foreach (var k in Closest(from, mid, 1))
                {
                    edges.Add((from, k));
                }
                if (rnd.Next() < .07)
                {
                    edges.Add((from, Closest(from, core, 1)[0]));
                }
            }
        }
        for (var i = 0; i < ring.Count; i++)
        {
            if (rnd.Next() < .75)
            {
                edges.Add((ring[i], ring[(i + 1) % count]));
            }
        }
        var s = Layered(pts, edges);
        s.Eyes = true;
        s.Pupil = inner;
        s.Order = pts.Select(p => Clamp(V3.Dist(p, new V3(0, 0, 1)) / 2, 0, 1)).ToArray();
        s.Lid = pts.Select((_, i) => lid.TryGetValue(i, out var f) ? f : (double?)null).ToArray();
        return s;
    }

    /// <summary>Sound: the shell stays as it is, and what's inside strings itself into strands across the middle, tied to the shell at both ends.</summary>
    private Shape Sound()
    {
        var pts = Fib(_look.Shell, 1);
        var shell = pts.Count;
        var edges = Nearest(pts);
        var wave = new Dictionary<int, Wave>();
        var length = _full ? 27 : 21;
        var rows = new List<int[]>();
        for (var s = 0; s < (_full ? 4 : 3); s++)
        {
            var row = new int[length];
            for (var i = 0; i < length; i++)
            {
                var x = (i / (double)(length - 1) * 2 - 1) * .84;
                pts.Add(new V3(x, 0, (s - 1.5) * .13 * (1 - x * x)));
                var me = pts.Count - 1;
                wave[me] = new Wave(x / .84, s);
                if (i > 0)
                {
                    edges.Add((me, me - 1));
                }
                row[i] = me;
            }
            rows.Add(row);
            foreach (var end in new[] { row[0], row[length - 1] })
            {
                foreach (var j in Enumerable.Range(0, shell).OrderBy(a => V3.Dist(pts[a], pts[end])).Skip(s).Take(2))
                {
                    edges.Add((end, j));
                }
            }
            if (s > 0)
            {
                for (var i = s % 2 + 1; i < length; i += 3)
                {
                    edges.Add((rows[s][i], rows[s - 1][i]));
                }
            }
        }
        var out_ = Layered(pts, edges);
        out_.Sound = true;
        out_.Wave = pts.Select((_, i) => wave.TryGetValue(i, out var w) ? w : (Wave?)null).ToArray();
        out_.Order = pts.Select((p, i) => wave.ContainsKey(i) ? Math.Abs(p.X) * .5 : .3 + (p.Y + 1) * .2).ToArray();
        return out_;
    }

    /// <summary>Today's two crystals.</summary>
    private Shape Crystal(bool cube)
    {
        var rnd = new Lehmer(7);
        var p = new List<V3>();
        var e = _full ? 8 : 5;
        var all = _full ? 160 : 78;
        if (cube)
        {
            for (var i = 0; i < 5; i++)
            {
                for (var j = 0; j < 5; j++)
                {
                    for (var k = 0; k < 5; k++)
                    {
                        var edge = (i is 0 or 4 ? 1 : 0) + (j is 0 or 4 ? 1 : 0) + (k is 0 or 4 ? 1 : 0) >= 2;
                        if (edge || (i + j + k) % 3 == 0)
                        {
                            p.Add(new V3((i / 2.0 - 1) * .68, (j / 2.0 - 1) * .68, (k / 2.0 - 1) * .68));
                        }
                    }
                }
            }
            p.AddRange(Ball(rnd, Math.Max(0, all - p.Count), .05, .45));
        }
        else
        {
            V3[] v = [new(1, 0, 0), new(-1, 0, 0), new(0, 1, 0), new(0, -1, 0), new(0, 0, 1), new(0, 0, -1)];
            for (var i = 0; i < v.Length; i++)
            {
                for (var j = i + 1; j < v.Length; j++)
                {
                    if (Math.Abs(V3.Dot(v[i], v[j])) < .1)
                    {
                        for (var k = 0; k < e; k++)
                        {
                            p.Add(V3.Lerp(v[i], v[j], k / (double)e));
                        }
                    }
                }
            }
            foreach (var x in v)
            {
                for (var k = 1; k <= e - 2; k++)
                {
                    p.Add(x * (k / (double)(e - 1)));
                }
            }
            p.AddRange(Ball(rnd, Math.Max(0, all - p.Count), .1, .55));
        }
        var s = Layered(p, Nearest(p, .62));
        s.Turn = false;
        return s;
    }

    /// <summary>A path's length, a point along it, and the way across it at a point.</summary>
    private sealed class Walk
    {
        private readonly (double X, double Y)[] _path;
        private readonly double[] _seg;

        public Walk((double X, double Y)[] path)
        {
            _path = path;
            _seg = path.Skip(1).Select((b, i) => Math.Sqrt(Math.Pow(b.X - path[i].X, 2) + Math.Pow(b.Y - path[i].Y, 2))).ToArray();
            Total = _seg.Sum();
        }

        public double Total { get; }

        public (double X, double Y) At(double d)
        {
            d = Clamp(d, 0, Total);
            var j = 0;
            while (j < _seg.Length - 1 && d > _seg[j])
            {
                d -= _seg[j++];
            }
            var f = d / _seg[j];
            var (a, b) = (_path[j], _path[j + 1]);
            return (a.X + (b.X - a.X) * f, a.Y + (b.Y - a.Y) * f);
        }

        public (double X, double Y) Side(double d)
        {
            var a = At(d - .13);
            var b = At(d + .13);
            var l = Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));
            if (l == 0)
            {
                l = 1;
            }
            return (-(b.Y - a.Y) / l, (b.X - a.X) / l);
        }
    }

    /// <summary>A stroke grown along a path: a tube of linked rings, so a sign is still a piece of network.</summary>
    private Shape Stroke((double X, double Y)[] path, double r, double step, (double X, double Y, double R)? dot = null)
    {
        var pts = new List<V3>();
        var edges = new List<(int A, int B)>();
        var rings = _look.Rings;
        var way = new Walk(path);
        var n = (int)Math.Round(way.Total / step);
        for (var i = 0; i <= n; i++)
        {
            var d = i / (double)n * way.Total;
            var (x, y) = way.At(d);
            var (nx, ny) = way.Side(d);
            var w = r * (i == 0 || i == n ? .6 : 1);
            for (var k = 0; k < rings; k++)
            {
                var t = (k + (i % 2) / 2.0) / rings * 6.2832;
                pts.Add(new V3(x + nx * Math.Cos(t) * w, y + ny * Math.Cos(t) * w, Math.Sin(t) * w));
                var me = i * rings + k;
                edges.Add((me, i * rings + (k + 1) % rings));
                if (i > 0)
                {
                    edges.Add((me, me - rings));
                    edges.Add((me, (i - 1) * rings + (k + (i % 2 == 1 ? 1 : rings - 1)) % rings));
                }
            }
        }
        var spine = new List<int>();
        var walls = pts.Count;
        for (var i = 1; i < n; i += 2)
        {
            var m = new V3(0, 0, 0);
            for (var k = 0; k < rings; k++)
            {
                m += pts[i * rings + k] / rings;
            }
            pts.Add(m);
            var me = pts.Count - 1;
            if (spine.Count > 0)
            {
                edges.Add((me, spine[^1]));
            }
            edges.Add((me, i * rings + i % rings));
            edges.Add((me, i * rings + (i + 2) % rings));
            spine.Add(me);
        }
        var main = pts.Count;
        if (dot is { } o)
        {
            var b = Fib(_full ? 18 : 10, o.R).Concat(Fib(_full ? 6 : 3, o.R * .4)).Select(p => new V3(p.X + o.X, p.Y + o.Y, p.Z)).ToList();
            var at = pts.Count;
            pts.AddRange(b);
            foreach (var (x, y) in Nearest(b, .5))
            {
                edges.Add((x + at, y + at));
            }
        }
        var s = Tidy(pts, edges, (_, i) => i < walls ? i / (double)walls * .85 : i < main ? (i - walls) / (double)(main - walls) * .85 : 1);
        s.Sign = true;
        return s;
    }

    // ---------- the two smallest sizes: every neuron placed by hand ----------

    /// <summary>The globe becomes a ring of neurons facing you in the taskbar; on the watch it's still round.</summary>
    private static List<V3> Ring(int n, double r, double turn = 0) => Enumerable.Range(0, n).Select(i =>
    {
        var a = (i / (double)n + turn) * 6.2832 - 1.5708;
        return new V3(Math.Cos(a) * r, Math.Sin(a) * r, 0);
    }).ToList();

    private static IEnumerable<(int A, int B)> Loop(int from, int n) => Enumerable.Range(0, n).Select(i => (from + i, from + (i + 1) % n));

    private static int NearestIn(IReadOnlyList<V3> list, V3 to)
    {
        var best = 0;
        for (var j = 1; j < list.Count; j++)
        {
            if (V3.Dist(list[j], to) < V3.Dist(list[best], to))
            {
                best = j;
            }
        }
        return best;
    }

    private Shape SmallOrb()
    {
        if (!_flat)
        {
            return Orb();
        }
        var n = _look.Shell;
        var pts = Ring(n, 1);
        pts.Add(new V3(.2, .14, 0));
        pts.Add(new V3(-.3, -.22, 0));
        var edges = Loop(0, n).ToList();
        edges.AddRange([(n, n + 1), (2, n), (4, n), (6, n + 1), (8, n + 1), (0, n)]);
        var s = Tidy(pts, edges, (p, _) => (1 - p.Y) / 2);
        s.Front = true;
        return s;
    }

    private Shape SmallEye()
    {
        var n = _flat ? 9 : 12;
        var lip = _flat ? 1 : .86;
        var pts = Ring(n, lip);
        pts.AddRange(Ring(n, _flat ? .58 : .5));
        var edges = Loop(0, n).ToList();
        edges.AddRange(Enumerable.Range(0, n).Select(i => (i, i + n)));
        if (!_flat)
        {
            for (var i = 0; i < pts.Count; i++)
            {
                pts[i] = pts[i] with { Z = i < n ? .5 : .3 };
            }
            var back = Fib(_look.Shell, 1).Where(p => p.Z < .3).ToList();
            var at = pts.Count;
            pts.AddRange(back);
            foreach (var (a, b) in Nearest(back))
            {
                edges.Add((a + at, b + at));
            }
            for (var i = 0; i < n; i++)
            {
                edges.Add((i, at + NearestIn(back, pts[i])));
            }
        }
        pts.Add(new V3(0, 0, 0));
        edges.Add((pts.Count - 1, n + 4));
        var s = Tidy(pts, edges, (p, _) => Math.Sqrt(p.X * p.X + p.Y * p.Y) / 1.2);
        s.Eyes = true;
        s.Pupil = .4;
        s.Front = true;
        s.Lid = pts.Select((_, i) => i >= n && i < 2 * n ? (_flat ? .5 : .8) : (double?)null).ToArray();
        return s;
    }

    private Shape SmallSound()
    {
        var bases = _flat ? Ring(_look.Shell, 1, .25) : Fib(_look.Shell, 1);
        var m = bases.Count;
        var pts = bases.ToList();
        var edges = _flat ? Loop(0, m).ToList() : Nearest(bases);
        var length = _flat ? 9 : 15;
        var wave = new Dictionary<int, Wave>();
        for (var i = 0; i < length; i++)
        {
            var x = (i / (double)(length - 1) * 2 - 1) * (_flat ? .8 : .86);
            pts.Add(new V3(x, 0, 0));
            var me = pts.Count - 1;
            wave[me] = new Wave(x / .86, 0);
            if (i > 0)
            {
                edges.Add((me, me - 1));
            }
        }
        foreach (var e in new[] { m, m + length - 1 })
        {
            edges.Add((e, NearestIn(bases, pts[e])));
        }
        var s = Tidy(pts, edges, (p, _) => Math.Abs(p.X));
        s.Sound = true;
        s.Front = true;
        s.Wave = pts.Select((_, i) => wave.TryGetValue(i, out var w) ? w : (Wave?)null).ToArray();
        return s;
    }

    private Shape SmallCrystal(bool cube)
    {
        if (_flat)
        {
            Shape flat;
            if (cube)
            {
                var pts = Ring(6, .95);
                pts.Add(new V3(0, 0, 0));
                flat = Tidy(pts, [.. Loop(0, 6), (1, 6), (3, 6), (5, 6)], (p, _) => (p.Y + 1) / 2);
            }
            else
            {
                flat = Tidy([new(0, -1.05, 0), new(.86, 0, 0), new(0, 1.05, 0), new(-.86, 0, 0), new(.26, 0, 0)],
                    [(0, 1), (1, 2), (2, 3), (3, 0), (0, 4), (2, 4), (1, 4), (3, 4)], (p, _) => (p.Y + 1) / 2);
            }
            flat.Front = true;
            return flat;
        }
        List<V3> v = cube
            ? (from x in new[] { -1, 1 } from y in new[] { -1, 1 } from z in new[] { -1, 1 } select new V3(x * .62, y * .62, z * .62)).ToList()
            : [new(1, 0, 0), new(-1, 0, 0), new(0, 1.08, 0), new(0, -1.08, 0), new(0, 0, 1), new(0, 0, -1)];
        var all = v.ToList();
        var edges = new List<(int A, int B)>();
        var side = cube ? 1.3 : 1.5;
        for (var i = 0; i < v.Count; i++)
        {
            for (var j = i + 1; j < v.Count; j++)
            {
                if (V3.Dist(v[i], v[j]) < side)
                {
                    all.Add(V3.Lerp(v[i], v[j], .5));
                    edges.Add((i, all.Count - 1));
                    edges.Add((all.Count - 1, j));
                }
            }
        }
        all.Add(new V3(0, 0, 0));
        var c = all.Count - 1;
        for (var i = 0; i < v.Count; i++)
        {
            if (!cube || i % 3 == 0)
            {
                edges.Add((i, c));
            }
        }
        return Tidy(all, edges, (p, _) => (p.Y + 1.1) / 2.2);
    }

    /// <summary>A sign: two rails of neurons laced together on the watch, one heavy line of them in the taskbar.</summary>
    private Shape SmallSign((double X, double Y)[] path, int n, V3? dot = null)
    {
        var way = new Walk(path);
        var pts = new List<V3>();
        var edges = new List<(int A, int B)>();
        for (var i = 0; i < n; i++)
        {
            var d = i / (double)(n - 1) * way.Total;
            var (x, y) = way.At(d);
            var (nx, ny) = way.Side(d);
            if (_flat)
            {
                pts.Add(new V3(x, y, 0));
                if (i > 0)
                {
                    edges.Add((i, i - 1));
                }
                continue;
            }
            foreach (var s in new[] { -1, 1 })
            {
                pts.Add(new V3(x + nx * s * .155, y + ny * s * .155, 0));
            }
            edges.Add((2 * i, 2 * i + 1));
            if (i > 0)
            {
                edges.Add((2 * i, 2 * i - 2));
                edges.Add((2 * i + 1, 2 * i - 1));
                edges.Add(i % 2 == 1 ? (2 * i, 2 * i - 1) : (2 * i + 1, 2 * i - 2));
            }
        }
        if (dot is { } o)
        {
            var at = pts.Count;
            if (_flat)
            {
                pts.Add(o);
            }
            else
            {
                pts.AddRange(Ring(4, .17).Select(p => new V3(p.X + o.X, p.Y + o.Y, 0)));
                edges.AddRange(Loop(at, 4));
                edges.Add((at, at + 2));
            }
        }
        var count = pts.Count;
        var sign = Tidy(pts, edges, (_, i) => i / (double)count);
        sign.Sign = true;
        sign.Bold = true;
        return sign;
    }

    private Shape SmallBroken()
    {
        if (!_flat)
        {
            return Broken();
        }
        var s = SmallOrb();
        s.Edges = s.Edges.Where(e => !new[] { 1, 4, 5, 8 }.Contains(e.A) && e.B != 10).ToList();
        return s;
    }

    private static readonly (double X, double Y)[] Arc = Enumerable.Range(0, 20).Select(i =>
    {
        var t = -Math.PI * 1.03 + i / 19.0 * Math.PI * 1.4;
        return (Math.Cos(t) * .5, Math.Sin(t) * .46 - .42);
    }).ToArray();

    private Shape Make(string name) => _few
        ? name switch
        {
            "ready" => SmallEye(),
            "sound" => SmallSound(),
            "thinking" => SmallCrystal(false),
            "thinking2" => SmallCrystal(true),
            "offline" => SmallBroken(),
            "done" => SmallSign([(-.82, .08), (-.26, .64), (.86, -.6)], _flat ? 6 : 10),
            "needs" => SmallSign([.. Arc.Select(p => (p.X * 1.16, p.Y * 1.06)), (.04, .14), (0, .36)], _flat ? 9 : 13, new V3(0, .92, 0)),
            _ => SmallOrb(),
        }
        : name switch
        {
            "ready" => Eye(3, .5, _full ? 26 : 16),
            "sound" => Sound(),
            "thinking" => Crystal(false),
            "thinking2" => Crystal(true),
            "done" => Stroke([(-.8, .06), (-.24, .62), (.84, -.6)], _look.Tube, _look.Step),
            "needs" => Stroke([.. Arc, (.04, .16), (0, .4)], _look.Tube - .01, _look.Step, (0, .95, .225)),
            "offline" => Broken(),
            _ => Orb(),
        };

    private Shape ShapeNamed(string name)
    {
        if (!_shapes.TryGetValue(name, out var s))
        {
            _shapes[name] = s = Make(name);
        }
        return s;
    }

    // ---------- the living network ----------

    private double _now, _yaw, _pitch = .3, _crystalAt, _env, _inflow, _sylNext, _sylTo, _gazeX, _gazeY, _blink, _settled;
    private double? _heard;
    private string _state = "rest";
    private string? _shape;
    private Rgb[] _cols;
    private readonly double[] _hist = new double[60];
    private List<Node> _nodes = [];
    private List<Link> _links = [];
    private readonly List<Pulse> _pulses = [];
    private readonly List<Twig> _twigs = [];

    private Node NewNode(V3 p, int? hue = null)
    {
        var n = new Node { P = p, V = p, From = p, To = p, T0 = -9, Dur = 1, Grow = 1, Born = -9 };
        n.Size = _few ? 1 : .65 + _rand.Next() * .7;
        n.Hue = hue ?? (int)(_rand.Next() * 4);
        n.Phase = _rand.Next() * 6.28;
        n.Depth = .6 + _rand.Next() * .6;
        return n;
    }

    private void Become(string name)
    {
        if (name == _shape)
        {
            return;
        }
        var first = _shape is null;
        var wasGlobe = _shape is not null && ShapeNamed(_shape).Turn;
        var s = ShapeNamed(name);
        _shape = name;
        if (first)
        {
            _nodes = s.Pts.Select(p => NewNode(p)).ToList();
            _links = s.Edges.Select(e => new Link { A = _nodes[e.A], B = _nodes[e.B], G = 1, T0 = -9 }).ToList();
            for (var i = 0; i < _nodes.Count; i++)
            {
                _nodes[i].Lid = s.Lid[i];
            }
            return;
        }
        var alive = _nodes.Where(n => !n.Gone).ToList();
        var free = alive.ToList();
        var took = new Node?[s.Pts.Length];
        var slow = s.Sign ? 1.5 : 1.15;
        // 1. whoever is nearest goes: the outline of an opening picks first, because it matters most
        var turnOrder = Enumerable.Range(0, s.Pts.Length).OrderBy(i => s.Lid[i] is null ? 1 : 0).ThenBy(i => s.Order[i]);
        foreach (var i in turnOrder)
        {
            Node? best = null;
            var bd = s.Turn && wasGlobe ? .5 : 9;
            foreach (var n in free)
            {
                var d = V3.Dist(n.P, s.Pts[i]);
                if (d < bd)
                {
                    bd = d;
                    best = n;
                }
            }
            if (best is null)
            {
                continue;
            }
            took[i] = best;
            free.Remove(best);
            best.From = best.P;
            best.To = s.Pts[i];
            best.T0 = _now + s.Order[i] * slow * .8 + _rand.Next() * .12;
            best.Dur = .55 + Math.Min(1, bd) * .4 + _rand.Next() * .2;
            best.Parent = null;
        }
        // 2. places nobody reached: a neighbor splits, and the new neuron pushes out along the link between them
        var beside = s.Pts.Select(_ => new List<int>()).ToArray();
        foreach (var (a, b) in s.Edges)
        {
            beside[a].Add(b);
            beside[b].Add(a);
        }
        var left = Enumerable.Range(0, s.Pts.Length).Where(i => took[i] is null).ToList();
        while (left.Count > 0)
        {
            var next = new List<int>();
            var grew = false;
            var ready = left.Select(i => (I: i, J: beside[i].FindIndex(j => took[j] is not null) is var k and >= 0 ? beside[i][k] : -1)).ToList();
            foreach (var (i, j) in ready)
            {
                if (j < 0)
                {
                    next.Add(i);
                    continue;
                }
                var from = took[j]!;
                var n = NewNode(from.P, from.Hue);
                n.Parent = from;
                n.From = from.To;
                n.To = s.Pts[i];
                n.T0 = Math.Min(from.T0 + from.Dur * .7, _now + slow + .5) + _rand.Next() * .12;
                n.Dur = .4 + _rand.Next() * .25;
                n.Grow = 0;
                n.Born = n.T0;
                took[i] = n;
                _nodes.Add(n);
                grew = true;
            }
            if (!grew)
            {
                var i = next[0];
                next.RemoveAt(0);
                var from = alive[(int)(_rand.Next() * alive.Count)];
                var n = NewNode(from.P, from.Hue);
                n.To = s.Pts[i];
                n.T0 = _now + .3;
                n.Dur = .7;
                n.Grow = 0;
                n.Born = n.T0;
                took[i] = n;
                _nodes.Add(n);
            }
            left = next;
        }
        for (var i = 0; i < took.Length; i++)
        {
            var n = took[i]!;
            n.Lid = s.Lid[i];
            n.IsRim = s.Lid[i] is not null;
            n.Waving = s.Wave?[i] is not null;
            if (n.Waving)
            {
                n.Wave = s.Wave![i];
            }
        }
        // 3. neurons with nowhere to go are taken in by the nearest one that stays
        var stay = took.Where(n => n!.Grow == 1).ToList();
        foreach (var n in free)
        {
            var best = stay.Count > 0 ? stay[0]! : took[0]!;
            var bd = 99.0;
            foreach (var o in stay)
            {
                var d = V3.Dist(o!.P, n.P);
                if (d < bd)
                {
                    bd = d;
                    best = o;
                }
            }
            n.Gone = true;
            n.From = n.P;
            n.Into = best;
            n.T0 = _now + _rand.Next() * .55;
            n.Dur = .4 + _rand.Next() * .3;
            n.Lid = null;
            n.IsRim = false;
            n.Waving = false;
        }
        // 4. links: the ones in both shapes stay, the rest are cut, new ones grow once both ends are nearly there
        var wantOrder = new List<Node>();
        var want = new Dictionary<Node, List<Node>>();
        foreach (var (a, b) in s.Edges)
        {
            var from = took[a]!;
            if (!want.TryGetValue(from, out var set))
            {
                want[from] = set = [];
                wantOrder.Add(from);
            }
            if (!set.Contains(took[b]!))
            {
                set.Add(took[b]!);
            }
        }
        bool Wants(Node a, Node b) => want.TryGetValue(a, out var set) && set.Contains(b);
        foreach (var l in _links)
        {
            (Node, Node)? w = Wants(l.A, l.B) ? (l.A, l.B) : Wants(l.B, l.A) ? (l.B, l.A) : null;
            if (w is { } kept && l.Cut == 0)
            {
                want[kept.Item1].Remove(kept.Item2);
            }
            else if (l.Cut == 0)
            {
                l.Cut = Math.Max(_now + .05, Math.Max(l.A.T0 + l.A.Dur * .6, l.B.T0 + l.B.Dur * .6) - .1 + _rand.Next() * .3);
            }
        }
        foreach (var a in wantOrder)
        {
            foreach (var b in want[a])
            {
                var (x, y) = a.T0 + a.Dur < b.T0 + b.Dur ? (a, b) : (b, a);
                var split = y.Parent == x;
                var link = new Link { A = x, B = y, G = split ? 1 : 0, Split = split };
                link.T0 = split ? y.T0 : Math.Max(x.T0 + x.Dur, y.T0 + y.Dur) - .5 + _rand.Next() * .3;
                link.Dur = .22 + _rand.Next() * .2;
                _links.Add(link);
            }
        }
        _settled = _now + slow + 1.4;
    }

    private void Fire(Node from, int depth)
    {
        if (_pulses.Count > 60)
        {
            return;
        }
        var out_ = _links.Where(l => l.G > .95 && l.Cut == 0 && (l.A == from || l.B == from)).ToList();
        if (out_.Count == 0)
        {
            return;
        }
        var link = out_[(int)(_rand.Next() * out_.Count)];
        _pulses.Add(new Pulse { L = link, From = from, To = link.A == from ? link.B : link.A, Dur = .16 + _rand.Next() * .2, Depth = depth });
    }

    /// <summary>A feeler: a short new branch that grows out of the surface, forks, and is drawn back in.</summary>
    private void Sprout(double reach, bool toward)
    {
        var all = _nodes.Where(n => !n.Gone && n.Grow > .9 && !n.IsRim).ToList();
        if (all.Count == 0 || _twigs.Count > 46)
        {
            return;
        }
        var n = all[(int)(_rand.Next() * all.Count)];
        static double Aim(Node x) => Math.Abs(x.V.Z - .1) + Math.Abs(x.V.Y + .1) * .3;
        for (var i = 0; toward && i < 7; i++)
        {
            var o = all[(int)(_rand.Next() * all.Count)];
            if (Aim(o) < Aim(n))
            {
                n = o;
            }
        }
        double J() => (_rand.Next() - .5) * .9;
        var twig = new Twig { N = n, Dur = 1 + _rand.Next() * 1.1 };
        twig.Len = reach * (.6 + _rand.Next() * .8);
        twig.Bend = new V3(J(), J(), J());
        twig.Fork = [new V3(J(), J(), J()), new V3(J(), J(), J())];
        _twigs.Add(twig);
    }

    private void Step(double dt)
    {
        var talking = _state is "speaking" or "listening";
        if (talking)
        {
            if (_now >= _sylNext)
            {
                if (_rand.Next() < .14)
                {
                    _sylTo = 0;
                    _sylNext = _now + .22 + _rand.Next() * .25;
                }
                else
                {
                    _sylTo = .35 + .65 * _rand.Next();
                    _sylNext = _now + .12 + _rand.Next() * .16;
                }
            }
        }
        else
        {
            _sylTo = 0;
        }
        var to = _heard is null || !talking ? _sylTo : _heard.Value;
        _env += (to - _env) * (to > _env ? .4 : .16);
        Array.Copy(_hist, 1, _hist, 0, _hist.Length - 1);
        _hist[^1] = _env;
        _inflow += ((_state == "listening" ? 1 : 0) - _inflow) * (1 - Math.Exp(-5 * dt));
        var pal = Pal[_state];
        for (var i = 0; i < 4; i++)
        {
            _cols[i] = _cols[i].Mix(pal[i], .04);
        }
        // it looks at you by turning: the openings are part of it, so all of it has to come round
        var s = ShapeNamed(_shape!);
        var faces = s.Eyes || s.Sign || s.Sound || s.Front;
        if (faces)
        {
            var want = _gazeX * (s.Sign || s.Sound ? .3 : .62) + (s.Sign ? .16 * Math.Sin(_now * .7) : 0);
            var off = Math.Atan2(Math.Sin(want - _yaw), Math.Cos(want - _yaw));
            _yaw += off * (1 - Math.Exp(-4.5 * dt));
            _pitch += (_gazeY * (s.Sound ? -.25 : -.45) - _pitch) * (1 - Math.Exp(-4.5 * dt));
        }
        else
        {
            _yaw += dt * (_state switch { "thinking" => .5, "offline" => .04, _ => .2 });
            _pitch += ((_state == "thinking" ? .56 : .38) - _pitch) * (1 - Math.Exp(-2 * dt));
        }
        if (_state == "thinking" && _now > _crystalAt)
        {
            _crystalAt = _now + 3.6;
            Become(_shape == "thinking" ? "thinking2" : "thinking");
        }
        if (_flat)
        {
            _yaw = 0;
            _pitch = 0;
        }
        var breath = 1 + (_state == "rest" ? .02 * Math.Sin(_now * 1.1) - .05 : .012 * Math.Sin(_now * 1.1));
        double cy = Math.Cos(_yaw), sy = Math.Sin(_yaw), cp = Math.Cos(_pitch), sp = Math.Sin(_pitch);
        foreach (var n in _nodes)
        {
            var f = Clamp((_now - n.T0) / n.Dur, 0, 1);
            var e = Smooth(f);
            if (n.Gone)
            {
                n.To = n.Into!.P;
                n.Grow = 1 - e;
            }
            else if (n.Grow < 1)
            {
                if (n.Parent is not null && f < 1)
                {
                    n.From = n.Parent.P;
                }
                n.Grow = Clamp((_now - n.Born) / .3, 0, 1);
            }
            var p = V3.Lerp(n.From, n.To, e);
            if (s.Turn && f < 1)   // crawl over the surface, not through it
            {
                double a = n.From.Length, b = n.To.Length;
                if (a > .6 && b > .6)
                {
                    var l = p.Length is var pl and > 0 ? pl : 1;
                    p *= (a + (b - a) * e) / l;
                }
            }
            n.P = p;
            n.Flash = Math.Max(0, n.Flash - dt * 1.8);
            var (x, y, z) = (p.X, p.Y, p.Z);
            if (n.Lid is { } lidF && s.Pupil > 0)   // the branches draw in and let go, a little all the time, and almost shut to blink
            {
                var r0 = p.Length is var r1 and > 0 ? r1 : 1;
                var th = Math.Acos(Clamp(z / r0, -1, 1));
                var by = s.Pupil * lidF * (_blink * .85 + .1 * Math.Sin(_now * .83) * Math.Sin(_now * .37 + 1) - .22 * _env);
                var toTh = Math.Max(.01, th - by);
                var q = Math.Sin(toTh) / (Math.Sin(th) is var st and not 0 ? st : 1);
                x *= q;
                y *= q;
                z = Math.Cos(toTh) * r0;
            }
            n.Amp += ((n.Waving ? e : 0) - n.Amp) * (1 - Math.Exp(-6 * dt));
            if (n.Wave is { } wave && n.Amp > .01)   // your voice comes in from the edges, Delta's goes out from the middle
            {
                var far = Math.Abs(wave.X);
                var back = _hist.Length - 1;
                var outward = _hist[back - (int)Math.Round(far * 26)];
                var inward = _hist[back - (int)Math.Round((1 - far) * 26)];
                var level = .1 + outward * (1 - _inflow) + inward * _inflow * .8;
                var run = _now * (9 * (1 - _inflow) - 7 * _inflow);
                var shape = Math.Sin(far * 8.5 - run + wave.S * .9) * .72 + Math.Sin(far * 17 - run * 1.6 + wave.S * 2.1) * .36;
                y += shape * level * Math.Pow(Math.Max(0, Math.Cos(wave.X * Math.PI / 2)), .6) * (_few ? .8 : .62 - wave.S * .07) * n.Amp;
            }
            var r = Math.Sqrt(x * x + y * y + z * z);
            if (r == 0)
            {
                r = 1e-6;
            }
            var lat = Math.Asin(Clamp(y / r, -1, 1));
            var lon = Math.Atan2(z, x);
            var loud = s.Turn && !_few && _state == "speaking" ? _hist[_hist.Length - 1 - Math.Min(40, (int)Math.Round(r * 13))] : 0;
            var k = breath + (s.Sign ? 0 : .022 * Math.Sin(lon * 3 + lat * 2 - _now * 1.4) * r)
                + (_state == "listening" ? .03 * Math.Sin(_now * 2.1 - (1 - r) * 2.4) : 0)
                + (n.IsRim ? .35 : 1) * Math.Pow(r, .8) * n.Depth * (_full ? .17 : .08) * Math.Pow(loud, .6);
            var drift = _few ? .003 : .008;
            x = x * k + drift * Math.Sin(_now * .9 + n.Phase);
            y = y * k + drift * Math.Sin(_now * 1.1 + n.Phase * 2);
            z *= k;
            var bigX = x * cy + z * sy;
            var bigZ = -x * sy + z * cy;
            n.V = new V3(bigX, y * cp - bigZ * sp, y * sp + bigZ * cp);
        }
        _nodes.RemoveAll(n => n.Gone && n.Grow <= 0);
        foreach (var l in _links)
        {
            if (l.Split && _now > l.B.T0 + l.B.Dur)
            {
                l.Split = false;
            }
            if (l.Cut != 0 && _now > l.Cut)
            {
                l.G -= dt / .24;
            }
            else if (l.Cut == 0 && l.G < 1 && _now > l.T0)
            {
                l.G = Math.Min(1, l.G + dt / l.Dur);
            }
        }
        _links.RemoveAll(l => !(l.G > 0 || (l.Cut == 0 && _now < l.T0 + 1)) || (l.A.Gone && l.A.Grow <= 0) || (l.B.Gone && l.B.Grow <= 0));
        var rate = _few ? (_state == "offline" ? 0 : 1.2) : _state switch
        {
            "rest" => .6,
            "ready" => 3,
            "listening" => 7,
            "thinking" => 14,
            "speaking" => 6,
            "done" => 6,
            "needs" => 5,
            _ => 0,
        };
        if (_nodes.Count > 0 && _rand.Next() < rate * dt)
        {
            Fire(_nodes[(int)(_rand.Next() * _nodes.Count)], 0);
        }
        var grow = _few ? 0 : _state switch
        {
            "ready" => 1.2,
            "listening" => 7,
            "speaking" => 4 + _env * 22,
            "rest" => .3,
            _ => 0,
        };
        if (s.Turn && _now > _settled - 1 && _rand.Next() < grow * dt)
        {
            Sprout(_state == "listening" ? .34 : _state == "speaking" ? .14 + _env * .2 : .16, _state == "listening");
        }
        foreach (var t in _twigs)
        {
            t.T += dt / t.Dur;
        }
        _twigs.RemoveAll(t => t.T >= 1 || t.N.Gone);
        for (var i = _pulses.Count - 1; i >= 0; i--)
        {
            var p = _pulses[i];
            p.T += dt / p.Dur;
            if (p.L.Cut == 0 && p.T < 1)
            {
                continue;
            }
            _pulses.RemoveAt(i);
            if (p.L.Cut == 0)
            {
                p.To.Flash = 1;
                if (p.Depth < 7 && _rand.Next() < .8)
                {
                    Fire(p.To, p.Depth + 1);
                }
            }
        }
    }

    // ---------- what it's told ----------

    /// <summary>rest, ready, listening, thinking, speaking, done, needs or offline.</summary>
    public void SetState(string state)
    {
        _state = Pal.ContainsKey(state) ? state : "ready";
        if (_state == "thinking")
        {
            _crystalAt = _now + 4.2;
        }
        Become(_state is "listening" or "speaking" ? "sound" : _state);
    }

    /// <summary>Where it looks (-1..1 each way) and how shut it is to blink (0..1).</summary>
    public void Input(double gazeX, double gazeY, double blink)
    {
        _gazeX = gazeX;
        _gazeY = gazeY;
        _blink = blink;
    }

    /// <summary>How loud it is, 0 to 1: a microphone or Delta's voice. Null: none to go by, so it makes one up.</summary>
    public void Hear(double? level) => _heard = level is { } l ? Clamp(l, 0, 1) : null;

    public void Advance(double dt)
    {
        _now += dt;
        Step(dt);
    }

    // ---------- drawing ----------

    private readonly Mote[] _motes = new Mote[34];
    private double _heart = 1, _iris;
    private readonly APaint _fill, _grad, _stroke;
    private readonly int[] _gc = new int[3];
    private readonly float[] _gs = new float[3];
    private readonly HashSet<Link> _hot = [];
    private double _dim = 1;

    /// <summary>Draws it into the square in the middle of <paramref name="rect"/>, with nothing behind it.</summary>
    public void Render(ICanvas canvas, RectF rect)
    {
        var cv = Native(canvas);
        if (cv is null)
        {
            return;
        }
        // MAUI gives sizes in device-independent units, but the Android canvas under it is in pixels: scale it to match
        // (unless something already did, which the clip's size gives away).
        cv.Save();
        var clip = cv.ClipBounds;
        var density = Android.App.Application.Context.Resources?.DisplayMetrics?.Density ?? 1f;
        if (clip.Width() > rect.Width * 1.5f)
        {
            cv.Scale(density, density);
        }
        // everything below adds light together in its own layer, then the layer sits on the page
        cv.SaveLayer(rect.Left, rect.Top, rect.Right, rect.Bottom, null);
        Paint(cv, rect);
        cv.Restore();  // the light layer
        cv.Restore();  // the scale
    }

    private void Paint(ACanvas cv, RectF rect)
    {
        var size = Math.Min(rect.Width, rect.Height);
        double cx = rect.Center.X, cy = rect.Center.Y, bigR = size * _look.R;
        var s = ShapeNamed(_shape!);
        (double X, double Y, double Z, double K) At(V3 v)
        {
            var k = 2.8 / (2.8 - v.Z);
            return (cx + v.X * bigR * k, cy + v.Y * bigR * k, v.Z, k);
        }
        _heart += ((s.Sign ? 0 : s.Sound ? .4 : 1) - _heart) * .04;
        _iris += ((s.Eyes ? 1 : 0) - _iris) * .05;
        var busy = _env + (_state == "thinking" ? .4 : 0) + (_state == "listening" ? .25 + .25 * Math.Sin(_now * 2.1) : 0);
        _dim = _state == "offline" ? .5 : 1;
        var white = Rgb.White;
        Glow(cv, cx, cy, bigR * 1.35, _cols[0], (.35 + .2 * busy) * _look.Bloom, _cols[0], .1 * _look.Bloom, .5);
        var deep = At(new V3(.12 * Math.Sin(_yaw), -.12 * Math.Sin(_pitch), 0) * -_iris);
        if (_heart > .02)
        {
            Glow(cv, deep.X, deep.Y, bigR * (.32 - .12 * _iris + .04 * Math.Sin(_now * 1.7) + .08 * busy), white, (.55 + .3 * busy) * _heart, _cols[1].Mix(white, .5), .3 * _heart, .35);
        }
        Func<double, double> near = _flat || (_few && s.Sign) ? _ => 1
            : _few ? z => .12 + .88 * Smooth(Clamp((z + .7) / 1.2, 0, 1))
            : z => .3 + .7 * Clamp((z + 1) / 2, 0, 1);
        if (_full)
        {
            foreach (var m in _motes)
            {
                var a = m.A + _now * m.V;
                var q = At(new V3(Math.Cos(a) * m.R, m.Y + .05 * Math.Sin(_now * .5 + m.A), Math.Sin(a) * m.R));
                Disc(cv, q.X, q.Y, size * .0018 * m.S, _cols[2].Mix(white, .5), (.35 + .35 * Math.Sin(_now * 2 + m.A * 5)) * near(q.Z) * .7);
            }
        }
        void Line((double X, double Y) a, (double X, double Y) b, double w, Rgb col, double alpha)
        {
            Beam(cv, a.X, a.Y, b.X, b.Y, size * _look.Halo0 * w * (s.Bold ? 1.5 : 1), col, alpha * _look.Halo1);
            Beam(cv, a.X, a.Y, b.X, b.Y, size * _look.Line0 * w * (s.Bold ? (_flat ? 3 : 1.9) : 1), col, Math.Min(1, alpha * _look.Line1));
        }
        _hot.Clear();
        foreach (var p in _pulses)
        {
            _hot.Add(p.L);
        }
        foreach (var l in _links)
        {
            if (l.G <= 0)
            {
                continue;
            }
            var a = At(l.A.V);
            var b0 = At(l.B.V);
            var g = Smooth(Clamp(l.G, 0, 1));
            (double X, double Y, double Z) b = g < 1 ? (a.X + (b0.X - a.X) * g, a.Y + (b0.Y - a.Y) * g, a.Z + (b0.Z - a.Z) * g) : (b0.X, b0.Y, b0.Z);
            var young = g < 1 ? 1 : 0;
            var h = _hot.Contains(l) ? 1 : l.A.Amp * l.B.Amp * .45;
            var col = _cols[1].Mix(white, Math.Min(.9, (s.Bold ? .12 : _look.White) + h * (s.Bold ? .25 : .45) + young * .3));
            Line((a.X, a.Y), (b.X, b.Y), 1 + h * .6, col, near((a.Z + b.Z) / 2) * Math.Min(1, l.A.Grow + .2) * (1 + h * 1.1 + young * .6));
            if (young == 1 && l.Cut == 0)
            {
                Glow(cv, b.X, b.Y, size * .006, white, .6, _cols[1], .3, .35);   // the growing tip
            }
        }
        foreach (var n in _nodes)
        {
            var (x, y, z, k) = At(n.V);
            var a = near(z) * Clamp(n.Grow * 1.5, 0, 1);
            var fresh = n.Grow > 0 ? Clamp(1 - (_now - n.Born - .1) / .9, 0, 1) : 0;
            var f = Math.Max(n.Flash, fresh * .4);
            var col = _cols[n.Hue].Mix(white, .15 + f * .4);
            var r = size * _look.Dot * (s.Bold ? (_flat ? 2.5 : 1.25) : 1) * n.Size * (n.IsRim ? .72 : n.Waving ? .9 : 1) * k * (.4 + .6 * n.Grow) * (1 + f * .7) * (1 + .15 * Math.Sin(_now * 3 + n.Phase));
            var solid = _flat && s.Bold;
            if (!solid)
            {
                Glow(cv, x, y, r * (_few ? 2.4 : 4.5), col, (.45 + .4 * f) * a, col, (.16 + .2 * f) * a, .3);
            }
            Disc(cv, x, y, r * .6, col.Mix(white, solid ? .1 : .7), Clamp((.75 + .25 * f) * a, 0, 1));
        }
        foreach (var t in _twigs)
        {
            var reach = Math.Sin(Math.Min(1, t.T * 1.15) * Math.PI) * t.Len;
            var u = t.N.V.Unit;
            var a = At(t.N.V);
            var mid = t.N.V + (u + t.Bend * .4) * (reach * .6);
            var m = At(mid);
            var al = Math.Max(.25, near(mid.Z));
            var col = _cols[2].Mix(white, .35);
            Line((a.X, a.Y), (m.X, m.Y), .9, col, al);
            foreach (var fork in t.Fork)
            {
                var e = At(mid + (u + fork) * (reach * .42));
                Line((m.X, m.Y), (e.X, e.Y), .8, col, al * .85);
                Glow(cv, e.X, e.Y, size * .007, white, .75 * al, col, .35 * al, .35);
            }
            Disc(cv, m.X, m.Y, size * .0026, white, al * .8);
        }
        foreach (var p in _pulses)
        {
            var a = At(p.From.V);
            var b = At(p.To.V);
            var al = near((a.Z + b.Z) / 2);
            for (var k = 0; k < 4; k++)
            {
                var f = Math.Max(0, p.T - k * .12);
                Glow(cv, a.X + (b.X - a.X) * f, a.Y + (b.Y - a.Y) * f, size * (_few ? .05 : .0095) * (1 - k * .18), white, (.85 - k * .18) * al, _cols[2], (.45 - k * .1) * al, .35);
            }
        }
    }

    // ---------- the Android canvas ----------

    /// <summary>The Android canvas under MAUI's wrapper.</summary>
    private static ACanvas? Native(ICanvas canvas)
    {
        while (canvas is ScalingCanvas scaling)
        {
            canvas = scaling.ParentCanvas;
        }
        return (canvas as PlatformCanvas)?.Canvas;
    }

    /// <summary>A radial glow: colour 0 at the centre, colour 1 at the stop, nothing at the rim.</summary>
    private void Glow(ACanvas cv, double x, double y, double r, Rgb c0, double a0, Rgb c1, double a1, double stop)
    {
        if (r <= 0 || a0 + a1 <= 0)
        {
            return;
        }
        _gc[0] = c0.Argb(a0 * _dim);
        _gc[1] = c1.Argb(a1 * _dim);
        _gc[2] = c1.Argb(0);
        _gs[0] = 0;
        _gs[1] = (float)stop;
        _gs[2] = 1;
        using var shader = new Android.Graphics.RadialGradient((float)x, (float)y, (float)r, _gc, _gs, Android.Graphics.Shader.TileMode.Clamp!);
        _grad.SetShader(shader);
        cv.DrawCircle((float)x, (float)y, (float)r, _grad);
        _grad.SetShader(null);
    }

    private void Disc(ACanvas cv, double x, double y, double r, Rgb c, double alpha)
    {
        if (r <= 0 || alpha <= 0)
        {
            return;
        }
        _fill.Color = new AColor(c.Argb(alpha * _dim));
        cv.DrawCircle((float)x, (float)y, (float)r, _fill);
    }

    private void Beam(ACanvas cv, double x1, double y1, double x2, double y2, double width, Rgb c, double alpha)
    {
        if (alpha <= 0)
        {
            return;
        }
        _stroke.Color = new AColor(c.Argb(alpha * _dim));
        _stroke.StrokeWidth = (float)width;
        cv.DrawLine((float)x1, (float)y1, (float)x2, (float)y2, _stroke);
    }

    // ---------- small types ----------

    /// <summary>The page's seeded random numbers: Park-Miller, s = s * 16807 mod (2^31 - 1).</summary>
    private sealed class Lehmer(long seed)
    {
        private long _s = seed;

        public double Next()
        {
            _s = _s * 16807 % 2147483647;
            return _s / 2147483647.0;
        }
    }

    private readonly record struct Wave(double X, int S);

    private sealed class Shape
    {
        public V3[] Pts = [];
        public List<(int A, int B)> Edges = [];
        public double[] Order = [];
        public double?[] Lid = [];
        public Wave?[]? Wave;
        public bool Turn, Eyes, Sign, Sound, Front, Bold;
        public double Pupil;
    }

    private sealed class Node
    {
        public V3 P, V, From, To;
        public double T0, Dur, Size, Grow, Born, Flash, Phase, Depth, Amp;
        public int Hue;
        public Node? Parent, Into;
        public bool Gone, IsRim, Waving;
        public Wave? Wave;
        public double? Lid;
    }

    private sealed class Link
    {
        public required Node A, B;
        public double G, T0, Cut, Dur;
        public bool Split;
    }

    private sealed class Pulse
    {
        public required Link L;
        public required Node From, To;
        public double T, Dur;
        public int Depth;
    }

    private sealed class Twig
    {
        public required Node N;
        public double T, Dur, Len;
        public V3 Bend;
        public V3[] Fork = [];
    }

    private sealed record Mote(double A, double R, double Y, double V, double S);

    private readonly record struct V3(double X, double Y, double Z)
    {
        public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
        public V3 Unit => Length is var l and > 0 ? this / l : this;
        public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static V3 operator *(V3 a, double k) => new(a.X * k, a.Y * k, a.Z * k);
        public static V3 operator /(V3 a, double k) => new(a.X / k, a.Y / k, a.Z / k);
        public static double Dist(V3 a, V3 b) => (a - b).Length;
        public static double Dot(V3 a, V3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        public static V3 Lerp(V3 a, V3 b, double f) => a + (b - a) * f;
    }

    /// <summary>A colour in 0..255 channels, like the page's arrays.</summary>
    private readonly record struct Rgb(double R, double G, double B)
    {
        public static readonly Rgb White = new(255, 255, 255);

        public static Rgb Parse(string hex) => new(
            Convert.ToInt32(hex[1..3], 16), Convert.ToInt32(hex[3..5], 16), Convert.ToInt32(hex[5..7], 16));

        public Rgb Mix(Rgb o, double k) => new(R + (o.R - R) * k, G + (o.G - G) * k, B + (o.B - B) * k);

        /// <summary>As the page's rgba(): channels floored, alpha clamped to 0..1.</summary>
        public int Argb(double alpha)
        {
            var a = (int)Math.Round(Math.Clamp(alpha, 0, 1) * 255);
            return (a << 24) | ((int)R << 16) | ((int)G << 8) | (int)B;
        }
    }
}
