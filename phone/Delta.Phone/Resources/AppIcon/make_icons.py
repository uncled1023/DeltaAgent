"""
Renders Delta's orb (idle) as the app's icons: a Python port of OrbRenderer in DeltaOrb.cs, same
seeded node layout, palette and light model (everything added together in one layer), frozen at one
frame. Writes the Android launcher icons (adaptive + monochrome + legacy), the splash image, and the
watch's launcher icon.

    python -I make_icons.py            # from anywhere; paths are relative to this file

Needs numpy and Pillow. Re-run it if the orb's look changes.
"""
import math
import os
import sys

import numpy as np
from PIL import Image, ImageDraw

HERE = os.path.dirname(os.path.abspath(__file__))
PHONE = os.path.normpath(os.path.join(HERE, "..", ".."))
RES = os.path.join(PHONE, "Platforms", "Android", "Resources")
REPO = os.path.normpath(os.path.join(PHONE, "..", ".."))
WATCH_ICON = os.path.join(REPO, "watch", "resources", "drawables", "launcher_icon.png")

N = 160
PAGE = (0x0C, 0x10, 0x24)          # DeltaTheme.Page (dark)
PAGE_LIFT = (0x1B, 0x21, 0x48)     # DeltaTheme.Surface (dark): the light behind the orb
IDLE = ["#3b5bdb", "#7048e8", "#1098ad", "#ae3ec9"]
WHITE = (255.0, 255.0, 255.0)


# ---- the renderer's seeded geometry (same random sequence as OrbRenderer) ---------------------

class Lehmer:
    def __init__(self, seed):
        self.s = seed

    def next(self):
        self.s = self.s * 16807 % 2147483647
        return self.s / 2147483647.0


rand = Lehmer(7)


def fib(n, r):
    g = math.pi * (3 - math.sqrt(5))
    out = []
    for i in range(n):
        y = 1 - i / (n - 1) * 2
        rr = math.sqrt(1 - y * y)
        th = g * i
        out.append((math.cos(th) * rr * r, y * r, math.sin(th) * rr * r))
    return out


def in_ball(r0, r1):
    while True:
        v = (rand.next() * 2 - 1, rand.next() * 2 - 1, rand.next() * 2 - 1)
        d = math.sqrt(sum(c * c for c in v))
        if d > 1 or d < .05:
            continue
        r = r0 + (r1 - r0) * (rand.next() ** (1 / 3))
        return tuple(c / d * r for c in v)


def sphere():
    p = fib(96, 1) + fib(36, .62)
    for _ in range(28):
        p.append(in_ball(.1, .4))
    return p


def octahedron():
    v = [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)]
    p = []
    for a in range(6):
        for b in range(a + 1, 6):
            if abs(sum(v[a][k] * v[b][k] for k in range(3))) < .1:
                for k in range(8):
                    p.append(tuple(v[a][c] + (v[b][c] - v[a][c]) * (k / 8) for c in range(3)))
    for i in range(6):
        for k in range(1, 7):
            p.append(tuple(c * (k / 7) for c in v[i]))
    while len(p) < N:
        p.append(in_ball(.1, .55))
    return p[:N]


def cube():
    G = 5
    p = []
    for i in range(G):
        for j in range(G):
            for k in range(G):
                on_edge = (i in (0, G - 1)) + (j in (0, G - 1)) + (k in (0, G - 1)) >= 2
                if on_edge or (i + j + k) % 3 == 0:
                    p.append(tuple((x / (G - 1) * 2 - 1) * .68 for x in (i, j, k)))
    while len(p) < N:
        p.append(in_ball(.05, .45))
    return p[:N]


def build(lst):
    while len(lst) < N:
        lst.append(in_ball(.1, .5))
    pts = sorted(lst[:N], key=lambda p: (math.atan2(p[2], p[0]), p[1]))
    edges, seen = [], set()
    for i in range(N):
        near = sorted(((math.dist(pts[i], pts[j]), j) for j in range(N) if j != i), key=lambda x: x[0])[:3]
        for d, j in near:
            a, b = (i, j) if i < j else (j, i)
            if d < .62 and (a, b) not in seen:
                seen.add((a, b))
                edges.append((a, b))
    return pts, edges


shapes = [build(sphere()), build(octahedron()), build(cube())]
pts, sphere_edges = shapes[0]
nodes = []
for i in range(N):
    n = {"base": pts[i], "hue": i % 4, "flash": 0.0}
    n["size"] = .65 + rand.next() * .7
    n["phase"] = rand.next() * 6.283
    n["depth"] = .6 + rand.next() * .6
    n["grav"] = .75 + rand.next() * .45
    rand.next()
    nodes.append(n)
edges = [{"a": a, "b": b, "heat": 0.0} for a, b in sphere_edges]
motes = []
for _ in range(34):
    motes.append((rand.next() * 6.283, 1.05 + rand.next() * .7, rand.next() * 1.6 - .8,
                  .05 + rand.next() * .12, .4 + rand.next() * .8))


# ---- idle simulation (Step() with the idle state's values) -------------------------------------

pulses = []


def length(v):
    return math.sqrt(v[0] ** 2 + v[1] ** 2 + v[2] ** 2)


def fire(src, depth, speed=1.0):
    out = [e for e in edges if e["a"] == src or e["b"] == src]
    if not out:
        return
    e = out[int(rand.next() * len(out))]
    pulses.append({"e": e, "from": src, "to": e["b"] if e["a"] == src else e["a"],
                   "dur": (.32 + rand.next() * .3) / speed, "depth": depth, "t": 0.0})


def step(dt):
    for n in nodes:
        n["flash"] = max(0, n["flash"] - dt * 1.6)
    for e in edges:
        e["heat"] = max(0, e["heat"] - dt * 2.5)
    if rand.next() < .8 * dt:
        fire(int(rand.next() * N), 0)
    for p in list(reversed(pulses)):
        p["t"] += dt / p["dur"]
        p["e"]["heat"] = 1
        if p["t"] < 1:
            continue
        pulses.remove(p)
        n = nodes[p["to"]]
        n["flash"] = 1
        n["hue"] = (n["hue"] + 1) % 4
        if p["depth"] < 4 and rand.next() < .35:
            fire(p["to"], p["depth"] + 1)
        if p["depth"] < 3 and rand.next() < .35 * .4:
            fire(p["to"], p["depth"] + 1)


# ---- drawing: premultiplied light, added together and clamped (PorterDuff ADD in a layer) -------

def parse(h):
    return (int(h[1:3], 16), int(h[3:5], 16), int(h[5:7], 16))


def mix(c, o, k):
    return tuple(c[i] + (o[i] - c[i]) * k for i in range(3))


class Light:
    def __init__(self, size):
        self.size = size
        self.buf = np.zeros((size, size, 4), np.float64)  # premultiplied RGBA, 0..1
        self.yy, self.xx = np.mgrid[0:size, 0:size].astype(np.float64) + .5

    def _box(self, x0, y0, x1, y1):
        s = self.size
        x0, y0 = max(0, int(math.floor(x0))), max(0, int(math.floor(y0)))
        x1, y1 = min(s, int(math.ceil(x1)) + 1), min(s, int(math.ceil(y1)) + 1)
        return (slice(y0, y1), slice(x0, x1)) if x1 > x0 and y1 > y0 else None

    def _add(self, box, rgb, alpha):
        # rgb: (...,3) 0..255 unpremultiplied (floored, as Rgb.Argb does); alpha: (...) 0..1
        a = np.clip(alpha, 0, 1)
        self.buf[box][..., :3] += np.floor(rgb) / 255.0 * a[..., None]
        self.buf[box][..., 3] += a

    def gradient(self, x, y, r, mid, a, aa, b, ba, c):
        if r <= 0:
            return
        box = self._box(x - r, y - r, x + r, y + r)
        if box is None:
            return
        d = np.hypot(self.xx[box] - x, self.yy[box] - y)
        t = d / r
        cov = np.clip(r - d + .5, 0, 1)
        aa, ba = min(max(aa, 0), 1), min(max(ba, 0), 1)
        A = np.array([*a, aa]); B = np.array([*b, ba]); C = np.array([*c, 0.0])
        f1 = np.clip(t / mid, 0, 1)[..., None]
        f2 = np.clip((t - mid) / (1 - mid), 0, 1)[..., None]
        col = np.where((t < mid)[..., None], A + (B - A) * f1, B + (C - B) * f2)
        self._add(box, col[..., :3], col[..., 3] * cov)

    def circle(self, x, y, r, c, alpha):
        if r <= 0 or alpha <= 0:
            return
        box = self._box(x - r - 1, y - r - 1, x + r + 1, y + r + 1)
        if box is None:
            return
        d = np.hypot(self.xx[box] - x, self.yy[box] - y)
        cov = np.clip(r - d + .5, 0, 1)
        self._add(box, np.broadcast_to(np.array(c), cov.shape + (3,)), min(alpha, 1) * cov)

    def line(self, a, b, w, c, alpha):
        if alpha <= 0:
            return
        h = w / 2 + 1
        box = self._box(min(a[0], b[0]) - h, min(a[1], b[1]) - h, max(a[0], b[0]) + h, max(a[1], b[1]) + h)
        if box is None:
            return
        px, py = self.xx[box] - a[0], self.yy[box] - a[1]
        dx, dy = b[0] - a[0], b[1] - a[1]
        ll = dx * dx + dy * dy
        t = np.clip((px * dx + py * dy) / ll, 0, 1) if ll > 0 else 0
        d = np.hypot(px - t * dx, py - t * dy)
        cov = np.clip(w / 2 - d + .5, 0, 1)  # round caps fall out of the segment distance
        self._add(box, np.broadcast_to(np.array(c), cov.shape + (3,)), min(alpha, 1) * cov)

    def rgba(self):
        """Straight-alpha RGBA 0..255 of the light layer on its own (transparent where there's none)."""
        b = np.clip(self.buf, 0, 1)
        a = b[..., 3:4]
        rgb = np.where(a > 0, b[..., :3] / np.maximum(a, 1e-9), 0)
        return Image.fromarray(np.round(np.concatenate([np.clip(rgb, 0, 1), a], -1) * 255).astype(np.uint8), "RGBA")


def project_all(now, cx, cy, R):
    ay = .2 * now
    ax = .38 + .08 * math.sin(now * .4)
    cy_, sy, cx_, sx = math.cos(ay), math.sin(ay), math.cos(ax), math.sin(ax)

    def project(v):
        x1 = v[0] * cy_ + v[2] * sy
        z1 = -v[0] * sy + v[2] * cy_
        y2 = v[1] * cx_ - z1 * sx
        z2 = v[1] * sx + z1 * cx_
        k = 2.8 / (2.8 - z2)
        return (cx + x1 * R * k, cy + y2 * R * k, z2, k)

    out = []
    for i, n in enumerate(nodes):
        b = n["base"]
        r = length(b) or 1e-6
        u = tuple(c / r for c in b)
        lat = math.asin(max(-1, min(1, u[1])))
        lon = math.atan2(u[2], u[0])
        k = 1 + .012 * math.sin(now * 1.1) + .022 * math.sin(lon * 3 + lat * 2 - now * 1.4) * r
        D = .02
        v = (b[0] * k + D * math.sin(now * .9 + i * 1.7),
             b[1] * k + D * math.sin(now * 1.1 + i * 2.3),
             b[2] * k + D * math.sin(now * .8 + i * 3.1))
        out.append(project(v))
    return out, project


def depth_a(z):
    return .3 + .7 * (z + 1) / 2


def render_orb(size, now, R_frac, detail=True, sparks=True, bold=1.0):
    """The orb's light layer, as Draw() would paint it in a view of `size` px with radius R = size * R_frac.
    `bold` thickens beams and nodes, for rasters so small a pixel is wider than a beam."""
    L = Light(size)
    s = size
    cx = cy = size / 2
    R = s * R_frac
    cols = [parse(h) for h in IDLE]
    c0, c1, c2 = cols[0], cols[1], cols[2]
    L.gradient(cx, cy, R * 1.35, .5, c0, .35, c0, .1, c0)
    hr = R * (.32 + .06 * math.sin(now * 1.7))
    L.gradient(cx, cy, hr, .35, WHITE, .55, mix(c1, WHITE, .5), .3, c1)
    P, project = project_all(now, cx, cy, R)
    # sizes in the renderer are fractions of the view; ours is R_frac/0.3 (detail) of a view
    sv = R / (.3 if detail else .36)
    if detail:
        for (ma, mr, my, mv, ms) in motes:
            a = ma + now * mv
            p = project((math.cos(a) * mr, my + .05 * math.sin(now * .5 + ma), math.sin(a) * mr))
            tw = .35 + .35 * math.sin(now * 2 + ma * 5)
            L.circle(p[0], p[1], sv * .0018 * ms, mix(c2, WHITE, .5), tw * depth_a(p[2]) * .7)
    for e in edges:
        a, b = P[e["a"]], P[e["b"]]
        z = (a[2] + b[2]) / 2
        base_a = depth_a(z)
        hot = e["heat"]
        col = mix(c1, WHITE, .25 + hot * .55)
        if detail:
            L.line(a, b, sv * .007 * (1 + hot), col, base_a * .1 + hot * .25)
        L.line(a, b, bold * sv * (.0016 if detail else .006) * (1 + hot * .6), col, base_a * (.32 if detail else .5) + hot * .6)
    for i, n in enumerate(nodes):
        p = P[i]
        col = mix(cols[n["hue"]], WHITE, .15 + n["flash"] * .4)
        a = depth_a(p[2])
        r = bold ** .7 * sv * (.0055 if detail else .014) * n["size"] * p[3] * (1 + n["flash"] * .7) * (1 + .15 * math.sin(now * 3 + i))
        if detail:
            L.gradient(p[0], p[1], r * 4.5, .3, col, (.45 + .4 * n["flash"]) * a, col, (.16 + .2 * n["flash"]) * a, col)
        L.circle(p[0], p[1], r * .6, mix(col, WHITE, .7), (.75 + .25 * n["flash"]) * a)
    for pu in (pulses if sparks else []):
        a, b = P[pu["from"]], P[pu["to"]]
        for k in range(5 if detail else 2):
            f = max(0, pu["t"] - k * .06)
            x = a[0] + (b[0] - a[0]) * f
            y = a[1] + (b[1] - a[1]) * f
            r = sv * (.005 if detail else .02) * (1 - k * .17)
            L.gradient(x, y, r * 2.4, .35, WHITE, .9 - k * .16, mix(c2, WHITE, .3), .55 - k * .1, c2)
    return L.rgba(), P


def render_mono(size, now, R_frac):
    """Themed-icon silhouette: the orb's network as solid line art (Android tints it; only alpha counts)."""
    img = Image.new("L", (size, size), 0)
    dr = ImageDraw.Draw(img)
    cx = cy = size / 2
    R = size * R_frac
    P, _ = project_all(now, cx, cy, R)
    for e in edges:
        a, b = P[e["a"]], P[e["b"]]
        z = (a[2] + b[2]) / 2
        alpha = int(255 * min(1, .25 + .85 * (z + 1) / 2))
        dr.line([a[0], a[1], b[0], b[1]], fill=alpha, width=max(1, round(R * .022)))
    for i, n in enumerate(nodes):
        p = P[i]
        r = R * .03 * n["size"] * p[3]
        alpha = int(255 * min(1, .35 + .8 * (p[2] + 1) / 2))
        dr.ellipse([p[0] - r, p[1] - r, p[0] + r, p[1] + r], fill=alpha)
    out = Image.new("RGBA", (size, size), (255, 255, 255, 0))
    out.putalpha(img)
    return out


def background(size):
    """The page under the orb: DeltaTheme's dark page with a soft lift of light behind it."""
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float64) + .5
    d = np.hypot(xx - size / 2, yy - size / 2) / (size / 2)
    t = np.clip(1 - d / 1.1, 0, 1) ** 1.6
    rgb = np.array(PAGE) + (np.array(PAGE_LIFT) - np.array(PAGE)) * t[..., None]
    return Image.fromarray(np.round(rgb).astype(np.uint8), "RGB").convert("RGBA")


def over(bg, fg):
    out = bg.copy()
    out.alpha_composite(fg)
    return out


def masked(img, shape):
    s = img.size[0]
    m = Image.new("L", (s * 4, s * 4), 0)
    d = ImageDraw.Draw(m)
    if shape == "circle":
        d.ellipse([0, 0, s * 4 - 1, s * 4 - 1], fill=255)
    else:
        d.rounded_rectangle([0, 0, s * 4 - 1, s * 4 - 1], radius=s * 4 * .2, fill=255)
    m = m.resize((s, s), Image.LANCZOS)
    out = img.copy()
    out.putalpha(Image.fromarray((np.asarray(img.getchannel("A"), np.float64) * np.asarray(m) / 255).astype(np.uint8)))
    return out


def save(img, path, size):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    img.resize((size, size), Image.LANCZOS).save(path, optimize=True)
    print("wrote", os.path.relpath(path, REPO), f"{size}x{size}")


def main():
    # a frame of idle life: run the idle simulation a while, with a few signals in flight
    dt = 1 / 60
    for _ in range(int(9.0 / dt)):
        step(dt)
    for src in (11, 57, 103):
        fire(src, 0)
    for _ in range(14):
        step(dt)
    now = 9.0 + 14 * dt

    M = 1728  # master size: 432 px (xxxhdpi 108 dp) x 4
    # adaptive foreground: 108 dp canvas, launchers show the middle ~72 dp; keep the sphere ~50 dp across
    # (the renderer's small-size style: an icon is under 90 px, like the app's own 48 dp orb)
    fg, _ = render_orb(M, now, .19, detail=False, sparks=False)
    mono = render_mono(M, now, .19)
    bg = background(M)
    # legacy (pre-adaptive) and round icons are 48 dp: the same art, cropped to the visible 72/108
    crop = int(M * (18 / 108))
    full = over(bg, fg).crop((crop, crop, M - crop, M - crop))

    densities = {"mdpi": 1, "hdpi": 1.5, "xhdpi": 2, "xxhdpi": 3, "xxxhdpi": 4}
    for name, k in densities.items():
        d = os.path.join(RES, f"mipmap-{name}")
        save(fg, os.path.join(d, "appicon_foreground.png"), round(108 * k))
        save(bg, os.path.join(d, "appicon_background.png"), round(108 * k))
        save(mono, os.path.join(d, "appicon_monochrome.png"), round(108 * k))
        save(masked(full, "square"), os.path.join(d, "appicon.png"), round(48 * k))
        save(masked(full, "circle"), os.path.join(d, "appicon_round.png"), round(48 * k))

    # splash (Android 12+ scales it to 240 dp and shows the middle 160 dp circle): the orb, glow inside that
    splash, _ = render_orb(M, now, .24, sparks=False)
    splash_path = os.path.join(HERE, "..", "Splash", "splash.png")
    save(splash, os.path.normpath(splash_path), 456)

    # watch launcher (fr955: 40x40, on black): the renderer's small-size style, sphere filling it
    small, _ = render_orb(M, now, .4, detail=False, sparks=False, bold=2.2)
    save(small, WATCH_ICON, 40)

    # a preview sheet for eyeballing
    sheet = Image.new("RGBA", (4 * 220, 300), (40, 40, 40, 255))
    sheet.paste(masked(full, "circle").resize((144, 144), Image.LANCZOS), (10, 225))
    sheet.paste(masked(full, "circle").resize((48, 48), Image.LANCZOS), (170, 240))
    sheet.paste(over(Image.new("RGBA", (M, M), (0, 0, 0, 255)), small).resize((40, 40), Image.LANCZOS), (690, 240))
    sheet.paste(splash.resize((70, 70), Image.LANCZOS), (450, 225), splash.resize((70, 70), Image.LANCZOS))
    sheet.paste(masked(full, "circle").resize((200, 200), Image.LANCZOS), (10, 10))
    sheet.paste(masked(full, "square").resize((200, 200), Image.LANCZOS), (230, 10))
    mono_prev = over(Image.new("RGBA", (M, M), (30, 40, 60, 255)), mono).crop((crop, crop, M - crop, M - crop))
    sheet.paste(masked(mono_prev, "circle").resize((200, 200), Image.LANCZOS), (450, 10))
    sheet.paste(over(Image.new("RGBA", (M, M), (0, 0, 0, 255)), small).resize((200, 200), Image.NEAREST), (670, 10))
    if len(sys.argv) > 1:
        sheet.save(sys.argv[1])
        print("preview", sys.argv[1])


if __name__ == "__main__":
    main()
