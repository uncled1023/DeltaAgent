using Microsoft.Maui.Graphics.Platform;
using ACanvas = Android.Graphics.Canvas;
using AColor = Android.Graphics.Color;
using APaint = Android.Graphics.Paint;

namespace Delta.Phone;

/// <summary>What Delta is doing, shown by the orb's shape, colour and motion.</summary>
public enum OrbState
{
    Idle,        // a brain-like sphere, the odd signal
    Listening,   // a slow breath travelling round the sphere, signals flowing inward
    Thinking,    // crystal forms, cascades of signals
    Speaking,    // a level meter: sound shoots the outer layers out, they fall back on their own
    Happy,       // a soft bounce and a burst of firing (done, saved, sent)
    Concerned,   // amber: something needs you
    Offline,     // grey and slow, no firing: Delta can't be reached
    Error,       // red flicker, then back to idle
}

/// <summary>
/// Delta's orb in the app: a <see cref="GraphicsView"/> that animates an <see cref="OrbRenderer"/>
/// while it's on screen. Set <see cref="State"/>; while listening, feed the microphone level (0..1)
/// to <see cref="Level"/>. <c>animated: false</c> draws a still orb.
/// </summary>
public sealed class DeltaOrb : GraphicsView
{
    private readonly OrbRenderer _renderer = new();
    private IDispatcherTimer? _timer;

    public DeltaOrb(double size = 48, bool animated = true)
    {
        Drawable = _renderer;
        WidthRequest = size;
        HeightRequest = size;
        BackgroundColor = Colors.Transparent;
        Animated = animated;
        _renderer.Time = OrbRenderer.Now;
        Loaded += (_, _) => StartTimer();
        Unloaded += (_, _) => StopTimer();
    }

    public bool Animated { get; }

    public OrbState State
    {
        get => _renderer.State;
        set
        {
            _renderer.State = value;
            if (!Animated)
            {
                Invalidate();
            }
        }
    }

    /// <summary>Microphone level, 0..1, while listening.</summary>
    public float Level
    {
        set => _renderer.TargetLevel = Math.Clamp(value, 0f, 1f);
    }

    private void StartTimer()
    {
        if (!Animated || _timer is not null || Dispatcher is null)
        {
            Invalidate();
            return;
        }
        _timer = Dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(16);
        _timer.Tick += (_, _) =>
        {
            _renderer.Time = OrbRenderer.Now;
            Invalidate();
        };
        _timer.Start();
    }

    private void StopTimer()
    {
        _timer?.Stop();
        _timer = null;
    }
}

/// <summary>
/// Draws Delta's orb, a neural network of light, exactly as designed in docs/design/orb-network.html
/// (a line-for-line port: same seeded randomness, shapes, wiring, motion and compositing).
/// 160 nodes fill the whole shape, inside and out, each wired to its nearest neighbours; signals
/// travel the connections and nodes flash as they arrive; everything is light, added together
/// (the mockup's 'lighter' compositing, done here with an offscreen layer and PorterDuff ADD, since
/// MAUI Graphics ignores blend modes on Android). Used by <see cref="DeltaOrb"/> and by the
/// assistant overlay. Set <see cref="Time"/> to <see cref="Now"/> before each frame.
/// </summary>
public sealed class OrbRenderer : IDrawable
{
    private static readonly DateTime Start = DateTime.UtcNow;

    /// <summary>Seconds since the app started: the animation clock.</summary>
    public static float Now => (float)(DateTime.UtcNow - Start).TotalSeconds;

    /// <summary>How much bigger an orb's canvas is than its nominal size: room for its light.</summary>
    public const float Room = 1.5f;

    private const int N = 160;

    // ---- the mockup's seeded random numbers (Park-Miller, seed 7), in the same order ----
    private readonly Lehmer _rand = new(7);
    private readonly Shape[] _shapes;  // 0 sphere, 1 octahedron, 2 cube
    private readonly Node[] _nodes = new Node[N];
    private readonly Mote[] _motes = new Mote[34];
    private readonly Dictionary<long, Edge> _edges = [];
    private readonly List<Pulse> _pulses = [];
    private readonly List<Edge> _out = [];
    private readonly List<long> _dead = [];
    private readonly float[] _envHist = new float[90];
    private int _envCount, _envHead;

    private OrbState _state = OrbState.Idle;
    private int _shape;
    private double _now, _last = double.NaN, _since, _crystalAt, _sylNext, _sylTarget;
    private double _tilt = .38, _spin = .22, _angle, _wListen, _wSpeak, _voice, _env;
    private Rgb[] _cols = Palette(OrbState.Idle);
    private readonly P[] _p = new P[N];

    // native drawing
    private readonly APaint _fill, _grad, _stroke;
    private readonly int[] _gc = new int[3];
    private readonly float[] _gs = new float[3];

    public float Time;
    public float TargetLevel;
    /// <summary>Kept for callers; the renderer tracks when the state changed itself.</summary>
    public float StateSince;

    public OrbRenderer()
    {
        _shapes = [Build(Sphere()), Build(Octahedron()), Build(Cube())];
        var pts = _shapes[0].Pts;
        for (var i = 0; i < N; i++)
        {
            var n = new Node { Base = pts[i], From = pts[i], To = pts[i], Hue = i % 4 };
            n.Size = .65 + _rand.Next() * .7;
            n.Phase = _rand.Next() * 6.283;
            n.Depth = .6 + _rand.Next() * .6;
            n.Grav = .75 + _rand.Next() * .45;
            _rand.Next();  // the mockup's per-node frequency (for extras that were tried and dropped)
            _nodes[i] = n;
        }
        foreach (var (a, b) in _shapes[0].Edges)
        {
            _edges[Key(a, b)] = new Edge(a, b) { S = 1, Target = 1 };
        }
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
    }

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
            _since = _now;
            if (value == OrbState.Thinking)
            {
                _crystalAt = _now;
                SetShape(1);
            }
            else
            {
                SetShape(0);
            }
            if (value == OrbState.Happy)
            {
                for (var i = 0; i < 8; i++)
                {
                    Fire((int)(_rand.Next() * N), 0, 1.3, 1);
                }
            }
        }
    }

    // ---- simulation (step() in the mockup) ----------------------------------------------

    private void SetShape(int shape)
    {
        if (shape == _shape)
        {
            return;
        }
        _shape = shape;
        var pts = _shapes[shape].Pts;
        for (var i = 0; i < N; i++)
        {
            var n = _nodes[i];
            n.From = n.Base;
            n.To = pts[i];
            var sweep = (Math.Atan2(pts[i].Z, pts[i].X) + Math.PI) / (2 * Math.PI);  // a wave around the shape
            n.T0 = _now + sweep * .7 + _rand.Next() * .15;
            n.Dur = 1.5 + _rand.Next() * .5;
        }
        foreach (var e in _edges.Values)
        {
            e.Target = 0;
        }
        foreach (var (a, b) in _shapes[shape].Edges)
        {
            var key = Key(a, b);
            if (!_edges.TryGetValue(key, out var e))
            {
                _edges[key] = e = new Edge(a, b);
            }
            e.Target = 1;
        }
    }

    /// <summary>A signal from a node along one of its connections; dir &gt; 0 prefers outward, &lt; 0 inward.</summary>
    private void Fire(int from, int depth, double speed = 1, int dir = 0)
    {
        _out.Clear();
        foreach (var x in _edges.Values)
        {
            if (x.S > .5 && (x.A == from || x.B == from))
            {
                _out.Add(x);
            }
        }
        if (_out.Count == 0)
        {
            return;
        }
        var e = _out[(int)(_rand.Next() * _out.Count)];
        if (dir != 0)
        {
            var alt = _out[(int)(_rand.Next() * _out.Count)];
            double Gain(Edge x) => dir * (_nodes[x.A == from ? x.B : x.A].Base.Length - _nodes[from].Base.Length);
            if (Gain(alt) > Gain(e))
            {
                e = alt;
            }
        }
        _pulses.Add(new Pulse(e, from, e.A == from ? e.B : e.A, (.32 + _rand.Next() * .3) / speed, depth, dir));
    }

    private void Step(double dt)
    {
        var listening = _state == OrbState.Listening;
        var speaking = _state == OrbState.Speaking;

        // the voice: you (the microphone, while listening) or Delta (speaking), syllable by syllable
        _voice = listening ? _voice + (TargetLevel - _voice) * .2 : _voice * .9;
        if (speaking && _now >= _sylNext)
        {
            if (_rand.Next() < .14)
            {
                _sylTarget = 0;
                _sylNext = _now + .25 + _rand.Next() * .3;
            }
            else
            {
                _sylTarget = .35 + .65 * _rand.Next();
                _sylNext = _now + .13 + _rand.Next() * .17;
                for (var i = 0; i < 2; i++)
                {
                    var src = -1;
                    for (var j = 0; j < N; j++)
                    {
                        if (j == (int)(_rand.Next() * N) && _nodes[j].Base.Length < .6)
                        {
                            src = j;
                            break;
                        }
                    }
                    Fire(src >= 0 ? src : (int)(_rand.Next() * N), 0, 1.2, 1);
                }
            }
        }
        if (!speaking)
        {
            _sylTarget = 0;
        }
        _env += (_sylTarget - _env) * (_sylTarget > _env ? .45 : .2);  // sharp onsets; the nodes fall back on their own
        _envHist[_envHead] = (float)_env;
        _envHead = (_envHead + 1) % _envHist.Length;
        _envCount = Math.Min(_envCount + 1, _envHist.Length);

        // everything eases: colours, angle, spin, and how much listening/speaking motion applies
        var pal = Palette(_state);
        for (var i = 0; i < 4; i++)
        {
            _cols[i] = _cols[i].Mix(pal[i], .025);
        }
        _tilt += ((_shape == 1 ? .55 : _shape == 2 ? .6 : .38) - _tilt) * .02;
        _spin += (Spin(_state) - _spin) * .02;
        _angle += _spin * dt;
        _wListen += ((listening ? 1 : 0) - _wListen) * .03;
        _wSpeak += ((speaking ? 1 : 0) - _wSpeak) * .03;

        if (_state == OrbState.Thinking && _now - _crystalAt > 3.4)
        {
            _crystalAt = _now;
            SetShape(_shape == 1 ? 2 : 1);
        }

        for (var i = 0; i < N; i++)
        {
            var n = _nodes[i];
            var f = n.T0 > _now ? 0 : Math.Min(1, (_now - n.T0) / n.Dur);
            n.Base = n.From + (n.To - n.From) * Ease(f);
            n.Flash = Math.Max(0, n.Flash - dt * 1.6);
            // speaking: the voice starts near the centre and reaches the outer layers ~0.2 s later; the
            // outside moves a lot, the inside barely. Like a level meter: sound shoots it up at once, then
            // it falls back on its own with gravity; it never gets pulled below rest. Compressed, so
            // normal talk moves it visibly and the loudest bursts don't balloon.
            var r = n.Base.Length;
            var lag = (int)Math.Round(r * 13);
            var heard = _envCount == 0 ? 0 : Hist(Math.Min(lag, _envCount - 1));
            var u = n.Base / (r == 0 ? 1 : r);
            var lat = Math.Asin(Math.Clamp(u.Y, -1, 1));
            var lon = Math.Atan2(u.Z, u.X);
            var band = .5 + .5 * Math.Sin(lat * 4 + _now * 5) * Math.Sin(lon * 3 - _now * 3);
            var lvl = Math.Pow(heard, .55);
            var target = _wSpeak * Math.Pow(r, 1.8) * n.Depth * (.26 * lvl + .08 * heard * band);
            if (target > n.Ex)
            {
                n.Ex += (target - n.Ex) * Math.Min(1, 28 * dt);
                n.Exv = 0;
            }
            else
            {
                n.Exv += n.Grav * dt;
                n.Ex = Math.Max(Math.Max(0, target), n.Ex - n.Exv * dt);
                if (n.Ex <= target)
                {
                    n.Exv = 0;
                }
            }
        }
        _dead.Clear();
        foreach (var (key, e) in _edges)
        {
            e.S += (e.Target - e.S) * .025;
            e.Heat = Math.Max(0, e.Heat - dt * 2.5);
            if (e.Target == 0 && e.S < .02)
            {
                _dead.Add(key);
            }
        }
        foreach (var key in _dead)
        {
            _edges.Remove(key);
        }

        // firing
        var rate = _state switch
        {
            OrbState.Idle => .8,
            OrbState.Listening => 2.5 + 5 * _voice,
            OrbState.Thinking => 12,
            OrbState.Speaking => 3 + 4 * _env,
            OrbState.Happy => 2,
            OrbState.Offline => 0,
            _ => 1,
        };
        if (_rand.Next() < rate * dt)
        {
            var src = (int)(_rand.Next() * N);
            for (var i = 0; listening && i < 4 && _nodes[src].Base.Length < .85; i++)
            {
                src = (int)(_rand.Next() * N);
            }
            Fire(src, 0, 1, listening ? -1 : 0);
        }
        if (_state == OrbState.Thinking && _rand.Next() < dt * 1.1)
        {
            var c = (int)(_rand.Next() * N);
            for (var i = 0; i < 5; i++)
            {
                Fire(c, 0, 1.3);
            }
        }
        for (var i = _pulses.Count - 1; i >= 0; i--)
        {
            var p = _pulses[i];
            p.T += dt / p.Dur;
            p.Edge.Heat = 1;
            if (p.T < 1)
            {
                continue;
            }
            _pulses.RemoveAt(i);
            var n = _nodes[p.To];
            n.Flash = 1;
            n.Hue = (n.Hue + 1) % 4;
            var spread = _state switch
            {
                OrbState.Thinking => .75,
                OrbState.Listening => .4 + .4 * _voice,
                OrbState.Speaking => .6,
                _ => .35,
            };
            if (p.Depth < 4 && _rand.Next() < spread)
            {
                Fire(p.To, p.Depth + 1, 1, p.Dir);
            }
            if (p.Depth < 3 && _rand.Next() < spread * .4)
            {
                Fire(p.To, p.Depth + 1, 1, p.Dir);
            }
        }
    }

    /// <summary>The voice envelope <paramref name="back"/> frames ago.</summary>
    private float Hist(int back) => _envHist[((_envHead - 1 - back) % _envHist.Length + _envHist.Length) % _envHist.Length];

    /// <summary>Where a node is drawn this frame: its place in the shape, plus drift, ripples, and the state's motion.</summary>
    private Vec Shown(Node n, int i)
    {
        var b = n.Base;
        var r = b.Length;
        if (r == 0)
        {
            r = 1e-6;
        }
        var u = b / r;
        var lat = Math.Asin(Math.Clamp(u.Y, -1, 1));
        var lon = Math.Atan2(u.Z, u.X);
        // always alive: slow ripples over the surface and a little drift of its own
        var k = 1 + .012 * Math.Sin(_now * 1.1) + .022 * Math.Sin(lon * 3 + lat * 2 - _now * 1.4) * r;
        // listening: a slow breath that travels round the sphere as a wave, the inside lagging the surface,
        // each node with its own slight timing and depth, so it breathes rather than scales
        k += _wListen * (.05 * Math.Sin(_now * 2.1 - (1 - r) * 1.2 + n.Phase * .2)
            + .035 * n.Depth * Math.Sin(_now * 2.1 - lon * .9 - (1 - r) * 2.4 + n.Phase * .35));
        // speaking: settles a bit smaller (room to burst), light shimmer
        k += _wSpeak * (.012 * Math.Sin(_now * 4.3 + n.Phase) - .1);
        if (_state == OrbState.Happy)
        {
            k += .08 * Math.Exp(-(_now - _since) * 2.2) * Math.Abs(Math.Sin((_now - _since) * 7));
        }
        if (_state == OrbState.Error)
        {
            k += .03 * Math.Sin(_now * 22) * Math.Exp(-(_now - _since) * 2);
        }
        const double D = .02;
        var x = n.Ex;  // the node's own speaking offset, outward from the centre
        return new Vec(
            b.X * k + u.X * x + D * Math.Sin(_now * .9 + i * 1.7),
            b.Y * k + u.Y * x + D * Math.Sin(_now * 1.1 + i * 2.3),
            b.Z * k + u.Z * x + D * Math.Sin(_now * .8 + i * 3.1));
    }

    // ---- drawing (render() in the mockup) -------------------------------------------------

    public void Draw(ICanvas canvas, RectF rect)
    {
        _now = Time;
        if (double.IsNaN(_last))
        {
            _last = _now - .016;
        }
        var dt = Math.Min(.05, _now - _last);
        _last = _now;
        if (dt > 0)
        {
            Step(dt);
        }

        var cv = Native(canvas);
        if (cv is null)
        {
            return;
        }
        var s = Math.Min(rect.Width, rect.Height);
        var detail = s >= 90;
        var cx = rect.Center.X;
        var cy = rect.Center.Y;
        var R = s * (detail ? .3 : .36);
        var c0 = _cols[0];
        var c1 = _cols[1];
        var c2 = _cols[2];
        var dim = _state == OrbState.Offline ? .45 : 1;
        var activity = .5 * _wListen * (.5 + .5 * Math.Sin(_now * 2.1)) + _env * _wSpeak + (_state == OrbState.Thinking ? .4 : 0);

        // MAUI gives sizes in device-independent units, but the Android canvas under it is in pixels:
        // scale it to match (unless something already did, which the clip's size gives away).
        cv.Save();
        var clip = cv.ClipBounds;
        var density = Android.App.Application.Context.Resources?.DisplayMetrics?.Density ?? 1f;
        if (clip.Width() > rect.Width * 1.5f)
        {
            cv.Scale(density, density);
        }

        // everything below adds light together in its own layer, then the layer sits on the page
        cv.SaveLayer(rect.Left, rect.Top, rect.Right, rect.Bottom, null);

        // bloom and a white-hot heart
        Gradient(cv, cx, cy, R * 1.35, .5, c0, (.35 + .2 * activity) * dim, c0, .1 * dim, c0);
        var hr = R * (.32 + .06 * Math.Sin(_now * 1.7) + .12 * activity);
        Gradient(cv, cx, cy, hr, .35, Rgb.White, (.55 + .3 * activity) * dim, c1.Mix(Rgb.White, .5), .3 * dim, c1);

        var ay = _angle;
        var ax = _tilt + .08 * Math.Sin(_now * .4);
        double cosY = Math.Cos(ay), sinY = Math.Sin(ay), cosX = Math.Cos(ax), sinX = Math.Sin(ax);
        P Project(Vec v)
        {
            var x1 = v.X * cosY + v.Z * sinY;
            var z1 = -v.X * sinY + v.Z * cosY;
            var y2 = v.Y * cosX - z1 * sinX;
            var z2 = v.Y * sinX + z1 * cosX;
            var k = 2.8 / (2.8 - z2);
            return new P(cx + x1 * R * k, cy + y2 * R * k, z2, k);
        }
        for (var i = 0; i < N; i++)
        {
            _p[i] = Project(Shown(_nodes[i], i));
        }
        static double DepthA(double z) => .3 + .7 * (z + 1) / 2;

        // motes drifting around it
        if (detail)
        {
            foreach (var m in _motes)
            {
                var a = m.A + _now * m.V;
                var p = Project(new Vec(Math.Cos(a) * m.R, m.Y + .05 * Math.Sin(_now * .5 + m.A), Math.Sin(a) * m.R));
                var tw = .35 + .35 * Math.Sin(_now * 2 + m.A * 5);
                Circle(cv, p.X, p.Y, s * .0018 * m.S, c2.Mix(Rgb.White, .5), tw * DepthA(p.Z) * .7 * dim);
            }
        }

        // beams: a soft wide glow with a bright thin core
        foreach (var e in _edges.Values)
        {
            var a = _p[e.A];
            var b = _p[e.B];
            var z = (a.Z + b.Z) / 2;
            var baseA = e.S * DepthA(z);
            var hot = e.Heat * e.S;
            var col = c1.Mix(Rgb.White, .25 + hot * .55);
            if (detail)
            {
                Line(cv, a, b, s * .007 * (1 + hot), col, (baseA * .1 + hot * .25) * dim);
            }
            Line(cv, a, b, s * (detail ? .0016 : .006) * (1 + hot * .6), col, (baseA * (detail ? .32 : .5) + hot * .6) * dim);
        }

        // nodes of light: a coloured halo and a white-hot centre
        for (var i = 0; i < N; i++)
        {
            var n = _nodes[i];
            var p = _p[i];
            var col = _cols[n.Hue].Mix(Rgb.White, .15 + n.Flash * .4);
            var a = DepthA(p.Z) * dim;
            var r = s * (detail ? .0055 : .014) * n.Size * p.K * (1 + n.Flash * .7) * (1 + .15 * Math.Sin(_now * 3 + i));
            if (detail)
            {
                Gradient(cv, p.X, p.Y, r * 4.5, .3, col, (.45 + .4 * n.Flash) * a, col, (.16 + .2 * n.Flash) * a, col);
            }
            Circle(cv, p.X, p.Y, r * .6, col.Mix(Rgb.White, .7), (.75 + .25 * n.Flash) * a);
        }

        // signals in flight: white-hot sparks with a coloured tail
        foreach (var p in _pulses)
        {
            var a = _p[p.From];
            var b = _p[p.To];
            for (var k = 0; k < (detail ? 5 : 2); k++)
            {
                var f = Math.Max(0, p.T - k * .06);
                var x = a.X + (b.X - a.X) * f;
                var y = a.Y + (b.Y - a.Y) * f;
                var r = s * (detail ? .005 : .02) * (1 - k * .17);
                Gradient(cv, x, y, r * 2.4, .35, Rgb.White, (.9 - k * .16) * dim, c2.Mix(Rgb.White, .3), (.55 - k * .1) * dim, c2);
            }
        }
        cv.Restore();  // the light layer
        cv.Restore();  // the scale
    }

    /// <summary>The Android canvas under MAUI's wrapper (already scaled to device-independent units).</summary>
    private static ACanvas? Native(ICanvas canvas)
    {
        while (canvas is ScalingCanvas scaling)
        {
            canvas = scaling.ParentCanvas;
        }
        return (canvas as PlatformCanvas)?.Canvas;
    }

    /// <summary>A radial gradient circle with stops at 0, <paramref name="mid"/> and 1 (the last fully transparent).</summary>
    private void Gradient(ACanvas cv, double x, double y, double r, double mid, Rgb a, double aa, Rgb b, double ba, Rgb c)
    {
        if (r <= 0)
        {
            return;
        }
        _gc[0] = a.Argb(aa);
        _gc[1] = b.Argb(ba);
        _gc[2] = c.Argb(0);
        _gs[0] = 0;
        _gs[1] = (float)mid;
        _gs[2] = 1;
        using var shader = new Android.Graphics.RadialGradient((float)x, (float)y, (float)r, _gc, _gs, Android.Graphics.Shader.TileMode.Clamp!);
        _grad.SetShader(shader);
        cv.DrawCircle((float)x, (float)y, (float)r, _grad);
        _grad.SetShader(null);
    }

    private void Circle(ACanvas cv, double x, double y, double r, Rgb c, double alpha)
    {
        if (r <= 0 || alpha <= 0)
        {
            return;
        }
        _fill.Color = new AColor(c.Argb(alpha));
        cv.DrawCircle((float)x, (float)y, (float)r, _fill);
    }

    private void Line(ACanvas cv, P a, P b, double width, Rgb c, double alpha)
    {
        if (alpha <= 0)
        {
            return;
        }
        _stroke.Color = new AColor(c.Argb(alpha));
        _stroke.StrokeWidth = (float)width;
        cv.DrawLine((float)a.X, (float)a.Y, (float)b.X, (float)b.Y, _stroke);
    }

    private static double Ease(double f) => f < .5 ? 4 * f * f * f : 1 - Math.Pow(-2 * f + 2, 3) / 2;

    private static double Spin(OrbState state) => state switch
    {
        OrbState.Listening => .22,
        OrbState.Thinking => .5,
        OrbState.Speaking => .3,
        OrbState.Happy => .25,
        OrbState.Offline => .06,
        _ => .2,
    };

    /// <summary>Saturated jewel tones per state (the first five are the mockup's).</summary>
    private static Rgb[] Palette(OrbState state) => (state switch
    {
        OrbState.Listening => new[] { "#0b7285", "#1098ad", "#3b5bdb", "#0ca678" },
        OrbState.Thinking => new[] { "#6741d9", "#9c36b5", "#d6336c", "#4263eb" },
        OrbState.Speaking => new[] { "#364fc7", "#1c7ed6", "#7048e8", "#0c8599" },
        OrbState.Happy => new[] { "#087f5b", "#0ca678", "#1098ad", "#5c940d" },
        OrbState.Concerned => new[] { "#d9480f", "#f08c00", "#fab005", "#e8590c" },
        OrbState.Offline => new[] { "#495057", "#868e96", "#adb5bd", "#6c757d" },
        OrbState.Error => new[] { "#c92a2a", "#e03131", "#f76707", "#d6336c" },
        _ => new[] { "#3b5bdb", "#7048e8", "#1098ad", "#ae3ec9" },
    }).Select(Rgb.Parse).ToArray();

    // ---- shapes (built with the mockup's random sequence) ------------------------------------

    private List<Vec> Fib(int n, double r)
    {
        var p = new List<Vec>(n);
        var g = Math.PI * (3 - Math.Sqrt(5));
        for (var i = 0; i < n; i++)
        {
            var y = 1 - i / (double)(n - 1) * 2;
            var rr = Math.Sqrt(1 - y * y);
            var th = g * i;
            p.Add(new Vec(Math.Cos(th) * rr * r, y * r, Math.Sin(th) * rr * r));
        }
        return p;
    }

    private Vec InBall(double r0, double r1)
    {
        while (true)
        {
            var v = new Vec(_rand.Next() * 2 - 1, _rand.Next() * 2 - 1, _rand.Next() * 2 - 1);
            var d = v.Length;
            if (d > 1 || d < .05)
            {
                continue;
            }
            var r = r0 + (r1 - r0) * Math.Cbrt(_rand.Next());
            return v / d * r;
        }
    }

    private List<Vec> Sphere()
    {
        var p = Fib(96, 1);
        p.AddRange(Fib(36, .62));
        for (var i = 0; i < 28; i++)
        {
            p.Add(InBall(.1, .4));
        }
        return p;
    }

    private List<Vec> Octahedron()
    {
        Vec[] v = [new(1, 0, 0), new(-1, 0, 0), new(0, 1, 0), new(0, -1, 0), new(0, 0, 1), new(0, 0, -1)];
        var p = new List<Vec>();
        for (var a = 0; a < 6; a++)
        {
            for (var b = a + 1; b < 6; b++)
            {
                if (Math.Abs(v[a].X * v[b].X + v[a].Y * v[b].Y + v[a].Z * v[b].Z) < .1)
                {
                    for (var k = 0; k < 8; k++)
                    {
                        p.Add(v[a] + (v[b] - v[a]) * (k / 8.0));
                    }
                }
            }
        }
        for (var i = 0; i < 6; i++)
        {
            for (var k = 1; k <= 6; k++)
            {
                p.Add(v[i] * (k / 7.0));
            }
        }
        while (p.Count < N)
        {
            p.Add(InBall(.1, .55));
        }
        return p.Take(N).ToList();
    }

    private List<Vec> Cube()
    {
        const int G = 5;
        var p = new List<Vec>();
        for (var i = 0; i < G; i++)
        {
            for (var j = 0; j < G; j++)
            {
                for (var k = 0; k < G; k++)
                {
                    var onEdge = (i is 0 or G - 1 ? 1 : 0) + (j is 0 or G - 1 ? 1 : 0) + (k is 0 or G - 1 ? 1 : 0) >= 2;
                    if (onEdge || (i + j + k) % 3 == 0)
                    {
                        p.Add(new Vec((i / (double)(G - 1) * 2 - 1) * .68, (j / (double)(G - 1) * 2 - 1) * .68, (k / (double)(G - 1) * 2 - 1) * .68));
                    }
                }
            }
        }
        while (p.Count < N)
        {
            p.Add(InBall(.05, .45));
        }
        return p.Take(N).ToList();
    }

    /// <summary>Sorts the points the same way for every shape (so nodes travel coherent paths) and wires each to its 3 nearest.</summary>
    private Shape Build(List<Vec> list)
    {
        while (list.Count < N)
        {
            list.Add(InBall(.1, .5));
        }
        var pts = list.Take(N).OrderBy(p => Math.Atan2(p.Z, p.X)).ThenBy(p => p.Y).ToArray();
        var edges = new List<(int, int)>();
        var seen = new HashSet<long>();
        for (var i = 0; i < N; i++)
        {
            var near = Enumerable.Range(0, N).Where(j => j != i).Select(j => (D: (pts[i] - pts[j]).Length, J: j)).OrderBy(x => x.D).Take(3);
            foreach (var (d, j) in near)
            {
                var (a, b) = i < j ? (i, j) : (j, i);
                if (d < .62 && seen.Add(Key(a, b)))
                {
                    edges.Add((a, b));
                }
            }
        }
        return new Shape(pts, edges);
    }

    private static long Key(int a, int b) => ((long)a << 16) | (uint)b;

    // ---- small types --------------------------------------------------------------------------

    /// <summary>The mockup's random numbers: Park-Miller, s = s * 16807 mod (2^31 - 1).</summary>
    private sealed class Lehmer(long seed)
    {
        private long _s = seed;

        public double Next()
        {
            _s = _s * 16807 % 2147483647;
            return _s / 2147483647.0;
        }
    }

    private sealed record Shape(Vec[] Pts, List<(int A, int B)> Edges);

    private sealed class Node
    {
        public Vec Base, From, To;
        public double T0, Dur = 1, Size, Flash, Phase, Depth, Ex, Exv, Grav;
        public int Hue;
    }

    private sealed record Mote(double A, double R, double Y, double V, double S);

    private sealed class Edge(int a, int b)
    {
        public readonly int A = a, B = b;
        public double S, Target, Heat;
    }

    private sealed class Pulse(Edge edge, int from, int to, double dur, int depth, int dir)
    {
        public readonly Edge Edge = edge;
        public readonly int From = from, To = to, Depth = depth, Dir = dir;
        public readonly double Dur = dur;
        public double T;
    }

    private readonly record struct P(double X, double Y, double Z, double K);

    private readonly record struct Vec(double X, double Y, double Z)
    {
        public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
        public static Vec operator +(Vec a, Vec b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Vec operator -(Vec a, Vec b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vec operator *(Vec a, double k) => new(a.X * k, a.Y * k, a.Z * k);
        public static Vec operator /(Vec a, double k) => new(a.X / k, a.Y / k, a.Z / k);
    }

    /// <summary>A colour in 0..255 channels, like the mockup's arrays.</summary>
    private readonly record struct Rgb(double R, double G, double B)
    {
        public static readonly Rgb White = new(255, 255, 255);

        public static Rgb Parse(string hex) => new(
            Convert.ToInt32(hex[1..3], 16), Convert.ToInt32(hex[3..5], 16), Convert.ToInt32(hex[5..7], 16));

        public Rgb Mix(Rgb o, double k) => new(R + (o.R - R) * k, G + (o.G - G) * k, B + (o.B - B) * k);

        /// <summary>As the mockup's rgba(): channels floored, alpha clamped to 0..1.</summary>
        public int Argb(double alpha)
        {
            var a = (int)Math.Round(Math.Clamp(alpha, 0, 1) * 255);
            return (a << 24) | ((int)R << 16) | ((int)G << 8) | (int)B;
        }
    }
}
