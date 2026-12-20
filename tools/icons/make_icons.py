"""
Renders Delta as the apps' icons, drawn by the website's own src/Interfaces/Web/js/shapes.js (the look in
docs/design/README.md, "Its shapes") in a headless Edge or Chrome. Every icon is the same: the resting orb with the
corner-size network, frozen at one frame (resting, the smaller networks read as lumpy polyhedra rather than an orb, and
the full one is too fine; chosen 2026-12-19). Writes the Android launcher icons (adaptive + monochrome + legacy; the
Today widget shows the round one), the splash image, the watch's launcher icon, the desktop app's icon, and the web icon.

    python -I tools/icons/make_icons.py [preview.png]      # from anywhere; paths are relative to this file

Needs Pillow and numpy, and Microsoft Edge or Google Chrome. Re-run it when the look changes.
"""
import base64
import io
import json
import os
import shutil
import struct
import subprocess
import sys
import tempfile

import numpy as np
from PIL import Image, ImageDraw

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.normpath(os.path.join(HERE, "..", ".."))
PHONE = os.path.join(REPO, "src", "Interfaces", "Phone", "Delta.Phone")
RES = os.path.join(PHONE, "Platforms", "Android", "Resources")
SHAPES = os.path.join(REPO, "src", "Interfaces", "Web", "js", "shapes.js")
WATCH_ICON = os.path.join(REPO, "src", "Interfaces", "Watch", "resources", "drawables", "launcher_icon.png")
DESKTOP_ICON = os.path.join(REPO, "src", "Interfaces", "Desktop", "Delta.Desktop", "delta.ico")
WEB_ICON = os.path.join(REPO, "src", "Interfaces", "Web", "img", "delta.png")
SPLASH_ICON = os.path.join(PHONE, "Resources", "Splash", "splash.png")

PAGE = (0x0C, 0x10, 0x24)          # DeltaTheme.Page (dark), the website's dark
PAGE_LIFT = (0x1B, 0x21, 0x48)     # DeltaTheme.Surface (dark): the light behind the orb
RADIUS = {"full": .3, "corner": .35, "watch": .41, "taskbar": .43}   # shapes.js LOOK[size].R: the orb's radius / its canvas
STATE, SECONDS = "rest", 9.0       # resting, a few seconds in: breathing, a signal or two in flight
NETWORK = "corner"                 # the same network in every icon, whatever its size

M = 1728  # master size of the adaptive icon: 432 px (xxxhdpi 108 dp) x 4


# ---- drawing with shapes.js ---------------------------------------------------------------------------------------

PAGE_HTML = """<!doctype html><html><body><pre id="out"></pre><script>
%s
const out = {};
for (const job of %s) {
  const canvas = document.createElement('canvas');
  canvas.width = canvas.height = job.px;
  canvas.getContext('2d');   // a 2D canvas, so no graphics card is needed (shapes.js draws the same either way)
  const net = createNetwork(canvas, { size: job.size });
  net.setState(job.state);
  for (let i = 0; i < Math.round(job.seconds * 60); i++) { net.input([0, 0], 0); net.advance(1 / 60); }
  net.render(job.bare);
  out[job.name] = canvas.toDataURL('image/png');
}
document.getElementById('out').textContent = JSON.stringify(out);
</script></body></html>"""


def browser():
    for path in (shutil.which("msedge"), shutil.which("chrome"), shutil.which("google-chrome"), shutil.which("chromium"),
                 r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                 r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
                 r"C:\Program Files\Google\Chrome\Application\chrome.exe"):
        if path and os.path.exists(path):
            return path
    sys.exit("Needs Microsoft Edge or Google Chrome to draw the icons.")


def draw(jobs):
    """Each job ({name, size, px, bare}) drawn by shapes.js on a canvas px across: name -> RGBA image."""
    with open(SHAPES, encoding="utf-8") as f:
        source = f.read().replace("export function createNetwork", "function createNetwork")
    jobs = [{"state": STATE, "size": NETWORK, "seconds": SECONDS, "bare": False, **j} for j in jobs]
    with tempfile.TemporaryDirectory() as tmp:
        page = os.path.join(tmp, "icons.html")
        with open(page, "w", encoding="utf-8") as f:
            f.write(PAGE_HTML % (source, json.dumps(jobs)))
        run = subprocess.run([browser(), "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
                              f"--user-data-dir={os.path.join(tmp, 'profile')}", "--dump-dom", "file:///" + page.replace("\\", "/")],
                             capture_output=True, text=True, encoding="utf-8", timeout=180)
    dom = run.stdout
    start, end = dom.find('<pre id="out">'), dom.find("</pre>")
    if start < 0 or end < 0 or end - start < 20:
        sys.exit("The browser drew nothing:\n" + run.stderr[-2000:])
    out = json.loads(dom[start + len('<pre id="out">'):end].replace("&quot;", '"').replace("&amp;", "&"))
    return {k: Image.open(io.BytesIO(base64.b64decode(v.split(",", 1)[1]))).convert("RGBA") for k, v in out.items()}


def canvas_for(size, radius):
    """How big a canvas shapes.js needs to draw `size`'s network with an orb of `radius` px."""
    return round(radius / RADIUS[size])


def centred(img, px):
    out = Image.new("RGBA", (px, px), (0, 0, 0, 0))
    out.paste(img, ((px - img.size[0]) // 2, (px - img.size[1]) // 2))
    return out


# ---- composing ------------------------------------------------------------------------------------------------------

def background(size):
    """The page under the orb: DeltaTheme's dark page with a soft lift of light behind it."""
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float64) + .5
    d = np.hypot(xx - size / 2, yy - size / 2) / (size / 2)
    t = np.clip(1 - d / 1.1, 0, 1) ** 1.6
    rgb = np.array(PAGE) + (np.array(PAGE_LIFT) - np.array(PAGE)) * t[..., None]
    return Image.fromarray(np.round(rgb).astype(np.uint8), "RGB").convert("RGBA")


def disc(size):
    """The dark disc the desktop app puts behind it where the ground may be light (orb.js, ground()): solid to 0.46 of
    the way out, fading to nothing at the edge."""
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float64) + .5
    t = np.clip((np.hypot(xx - size / 2, yy - size / 2) / size - .3) / .2, 0, 1)
    a = np.where(t < .8, .95, .95 * (1 - (t - .8) / .2))
    rgba = np.zeros((size, size, 4), np.uint8)
    rgba[..., :3] = PAGE
    rgba[..., 3] = np.round(np.clip(a, 0, 1) * 255)
    return Image.fromarray(rgba, "RGBA")


def silhouette(bare):
    """Themed-icon silhouette: the network's links and neurons alone, as solid line art (Android tints it; only alpha counts)."""
    a = np.asarray(bare.getchannel("A"), np.float64) / 255
    out = Image.new("RGBA", bare.size, (255, 255, 255, 0))
    out.putalpha(Image.fromarray(np.round(np.clip(a * 1.8, 0, 1) * 255).astype(np.uint8)))
    return out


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


def save_ico(images, path):
    """A Windows icon with one PNG per size (each drawn with that size's network)."""
    entries, blobs = [], []
    offset = 6 + 16 * len(images)
    for img in images:
        buf = io.BytesIO()
        img.save(buf, "PNG", optimize=True)
        blob = buf.getvalue()
        w = img.size[0]
        entries.append(struct.pack("<BBBBHHII", w % 256, w % 256, 0, 0, 1, 32, len(blob), offset))
        blobs.append(blob)
        offset += len(blob)
    with open(path, "wb") as f:
        f.write(struct.pack("<HHH", 0, 1, len(images)) + b"".join(entries) + b"".join(blobs))
    print("wrote", os.path.relpath(path, REPO), ", ".join(f"{i.size[0]}" for i in images))


# Desktop icon sizes.
DESKTOP = [16, 20, 24, 32, 48, 64, 256]


def main():
    # Launcher: on its 108 dp adaptive canvas the orb is ~50 dp across, a radius of 0.19 of the canvas. Splash: Android
    # 12+ shows a 240 dp circle of it; the orb a radius of 0.24.
    fg_px, splash_px = canvas_for(NETWORK, M * .19), canvas_for(NETWORK, M * .24)
    jobs = [
        {"name": "fg", "px": fg_px},
        {"name": "mono", "px": fg_px, "bare": True},
        {"name": "splash", "px": splash_px},
        # the watch's launcher: 40x40 on black, the orb filling it, drawn at 4x
        {"name": "watch", "px": canvas_for(NETWORK, 160 * .47)},
    ] + [{"name": f"ico{px}", "px": px * 4} for px in DESKTOP]
    art = draw(jobs)

    fg = centred(art["fg"], M)
    mono = centred(silhouette(art["mono"]), M)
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

    save(masked(full, "circle"), WEB_ICON, 192)

    splash = centred(art["splash"], M)
    save(splash, SPLASH_ICON, 456)

    small = centred(art["watch"], 160) if art["watch"].size[0] < 160 else art["watch"].crop(((art["watch"].size[0] - 160) // 2,) * 2 + ((art["watch"].size[0] + 160) // 2,) * 2)
    save(small, WATCH_ICON, 40)

    save_ico([over(disc(px * 4), art[f"ico{px}"]).resize((px, px), Image.LANCZOS) for px in DESKTOP], DESKTOP_ICON)

    # a preview sheet for eyeballing
    if len(sys.argv) > 1:
        sheet = Image.new("RGBA", (4 * 220, 470), (40, 40, 40, 255))
        sheet.paste(masked(full, "circle").resize((200, 200), Image.LANCZOS), (10, 10))
        sheet.paste(masked(full, "square").resize((200, 200), Image.LANCZOS), (230, 10))
        mono_prev = over(Image.new("RGBA", (M, M), (30, 40, 60, 255)), mono).crop((crop, crop, M - crop, M - crop))
        sheet.paste(masked(mono_prev, "circle").resize((200, 200), Image.LANCZOS), (450, 10))
        sheet.paste(over(Image.new("RGBA", (160, 160), (0, 0, 0, 255)), small).resize((200, 200), Image.NEAREST), (670, 10))
        sheet.paste(masked(full, "circle").resize((144, 144), Image.LANCZOS), (10, 225))
        sheet.paste(masked(full, "circle").resize((48, 48), Image.LANCZOS), (170, 240))
        sheet.paste(over(Image.new("RGBA", (M, M), (12, 16, 36, 255)), splash).resize((180, 180), Image.LANCZOS), (230, 225))
        sheet.paste(over(Image.new("RGBA", (160, 160), (0, 0, 0, 255)), small).resize((40, 40), Image.LANCZOS), (450, 240))
        x = 450
        for px in DESKTOP[:-1]:
            icon = over(disc(px * 4), art[f"ico{px}"]).resize((px, px), Image.LANCZOS)
            for y, ground in ((300, (32, 36, 48)), (380, (238, 240, 245))):
                sheet.paste(Image.new("RGBA", (px + 8, px + 8), ground + (255,)), (x - 4, y - 4))
                sheet.paste(icon, (x, y), icon)
            x += px + 14
        icon = over(disc(1024), art["ico256"]).resize((180, 180), Image.LANCZOS)
        sheet.paste(icon, (10, 280), icon)
        sheet.save(sys.argv[1])
        print("preview", sys.argv[1])


if __name__ == "__main__":
    main()
