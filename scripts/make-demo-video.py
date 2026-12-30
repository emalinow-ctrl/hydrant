#!/usr/bin/env python3
"""Render Hydrant's demo video: docs/demo.mp4 (60 fps) and docs/demo.gif.

Every number on screen comes from a real run of `scripts/demo.ps1` on
Windows 11: a 217-file store with a 2 GB file, reads into the middle of it,
and `hydrant torture --readers 64 --cancel-rate 0.35 --rounds 3 --seed 42`
(4,315 reads, 1,498 cancelled, 601 aborted, 0 mismatched files, 0.30 s).

Design rules: one typeface family plus its mono, one accent colour that only
ever means "bytes on disk", flat surfaces, one corner radius, ease-out motion
with no overshoot, and no glows, gradients or badges.

Usage: python3 scripts/make-demo-video.py [out-dir]
Needs Pillow, numpy and ffmpeg. Fonts are in scripts/demo-fonts (IBM Plex, OFL).
"""

import os
import random
import shutil
import subprocess
import sys
import tempfile

from PIL import Image, ImageDraw, ImageFont

OUT_W, OUT_H = 1280, 720
SS = 2                      # supersampling, so motion lands between pixels
W, H = OUT_W * SS, OUT_H * SS
FPS = 60

# A cool, dashboard-style dark theme in the spirit of .NET tooling. Two colours carry
# meaning and nothing else does: .NET purple for Hydrant at work (reads in flight, the
# app bar), and hydrant red only for bytes that are on disk.
BG = (19, 18, 26)
BAR = (25, 24, 34)
TEXT = (237, 236, 244)
MUTED = (146, 143, 165)
FAINT = (74, 71, 92)        # decoration only, never text
LINE = (44, 42, 58)
TRACK = (28, 27, 38)
PURPLE = (151, 128, 229)    # .NET purple, lightened for a dark background
ACCENT = (255, 51, 71)      # hydrant red; only used for bytes that are on disk
RADIUS = 6

HERE = os.path.dirname(os.path.abspath(__file__))
FONT_DIR = os.path.join(HERE, "demo-fonts")
_fonts = {}


def F(name, size):
    key = (name, size)
    if key not in _fonts:
        _fonts[key] = ImageFont.truetype(os.path.join(FONT_DIR, name + ".ttf"), int(size * SS))
    return _fonts[key]


SANS = "IBMPlexSans-Regular"
SANS_M = "IBMPlexSans-Medium"
SANS_SB = "IBMPlexSans-SemiBold"
MONO = "IBMPlexMono-Regular"
MONO_M = "IBMPlexMono-Medium"

GIB = 1024**3
FILE_SIZE = 2 * GIB
KB64 = 65536


# ------------------------------------------------------------ timing

def clamp(x, lo=0.0, hi=1.0):
    return max(lo, min(hi, x))


def ease(x):
    """Quintic ease-out: fast start, soft landing, no overshoot."""
    x = clamp(x)
    return 1 - (1 - x) ** 5


def ease_io(x):
    x = clamp(x)
    return 16 * x**5 if x < 0.5 else 1 - (-2 * x + 2) ** 5 / 2


def span(t, start, dur):
    return ease((t - start) / dur)


def mix(a, b, u):
    u = clamp(u)
    return tuple(round(a[i] + (b[i] - a[i]) * u) for i in range(3))


def fade(color, a):
    return mix(BG, color, a)


# ------------------------------------------------------------ drawing

class Canvas:
    def __init__(self):
        self.im = Image.new("RGB", (W, H), BG)
        self.d = ImageDraw.Draw(self.im)

    def text(self, x, y, s, font, size, color, a=1.0, anchor="la"):
        if a <= 0.004:
            return
        self.d.text((x * SS, y * SS), s, font=F(font, size), fill=fade(color, a), anchor=anchor)

    def width(self, s, font, size):
        return self.d.textlength(s, font=F(font, size)) / SS

    def rect(self, x0, y0, x1, y1, fill=None, outline=None, r=RADIUS, w=1):
        if x1 - x0 <= 0 or y1 - y0 <= 0:
            return
        self.d.rounded_rectangle([x0 * SS, y0 * SS, x1 * SS, y1 * SS], radius=r * SS,
                                 fill=fill, outline=outline, width=w * SS)

    def out(self):
        return self.im.resize((OUT_W, OUT_H), Image.LANCZOS)


_LOGO = {}


def logo(c, x, y, size, a):
    """Paste the Hydrant logo (docs/brand) at x, y with the given size and opacity."""
    if a <= 0.004:
        return
    px = int(size * SS)
    if px not in _LOGO:
        name = "hydrant-512.png" if size > 40 else "hydrant-48.png"
        src = Image.open(os.path.join(HERE, "..", "docs", "brand", name)).convert("RGBA")
        _LOGO[px] = src.resize((px, px), Image.LANCZOS)
    im = _LOGO[px]
    if a < 1:
        alpha = im.getchannel("A").point(lambda v: int(v * a))
        im = im.copy()
        im.putalpha(alpha)
    c.im.paste(im, (int(x * SS), int(y * SS)), im)


def fmt_bytes(n):
    if n < 512:
        return "0 B"
    if n < 1024**2:
        return f"{n / 1024:,.0f} KB"
    return f"{n / 1024**2:,.2f} MB"


def fmt_off(off):
    return f"{off / GIB:.2f} GB"


# ------------------------------------------------------------ script
# One continuous timeline. Times are in seconds.

M = 96                      # page margin
BAR_X0, BAR_X1 = M, OUT_W - M
BAR_Y, BAR_H = 250, 44

random.seed(5)
READS = [(1.6, GIB)]
_t = 2.35
for _ in range(17):
    READS.append((_t, random.randrange(0, FILE_SIZE // 4096) * 4096))
    _t += 0.105
FREE_AT = 4.55
PART1_OUT = 5.55            # file view leaves
PART2_IN = 5.75             # stress view arrives
RUN_START, RUN_LEN = 6.35, 1.8   # the 0.30 s run, shown 6x slower
PART2_OUT = 9.85
END_IN = 10.05
TOTAL = 12.6

LOG = [(1.0, "$ hydrant mount D:\\hydrant-store C:\\Hydrant", TEXT),
       (1.18, "  created 217 placeholders, 0 B downloaded", MUTED)]
for t0, off in READS:
    LOG.append((t0, f"  fetch  scrub-demo-2gb.bin  @ {fmt_off(off)}  +64 KB", MUTED))
LOG.append((FREE_AT, "$ hydrant dehydrate C:\\Hydrant\\media\\scrub-demo-2gb.bin", TEXT))
LOG.append((FREE_AT + 0.62, "  0 B on disk", MUTED))


def on_disk(t):
    n = 0.0
    for t0, _ in READS:
        n += KB64 * ease((t - t0) / 0.18)
    drain = ease_io((t - FREE_AT - 0.1) / 0.5)
    return n * (1 - drain)


def scene_file(c, t):
    a_in = span(t, 0.0, 0.45)
    a_out = 1 - ease_io((t - PART1_OUT) / 0.3)
    a = a_in * a_out
    if a <= 0:
        return
    dy = 14 * (1 - a_in) - 18 * (1 - a_out)

    c.text(M, 96 + dy, "scrub-demo-2gb.bin", SANS_SB, 40, TEXT, a)
    c.text(M, 152 + dy, "2.00 GB", MONO, 20, MUTED, a)
    x = M + c.width("2.00 GB", MONO, 20) + 28
    c.text(x, 152 + dy, "on disk", MONO, 20, MUTED, a)
    c.text(x + c.width("on disk ", MONO, 20), 152 + dy, fmt_bytes(on_disk(t)), MONO_M, 20,
           ACCENT, a)

    # The file, drawn left to right.
    grow = span(t, 0.25, 0.6)
    y = BAR_Y + dy
    c.rect(BAR_X0, y, BAR_X0 + (BAR_X1 - BAR_X0) * grow, y + BAR_H, fill=fade(TRACK, a),
           outline=fade(LINE, a))
    for i, lab in enumerate(["0", "512 MB", "1 GB", "1.5 GB", "2 GB"]):
        tx = BAR_X0 + (BAR_X1 - BAR_X0) * i / 4
        anchor = "la" if i == 0 else ("ra" if i == 4 else "ma")
        c.text(tx, y + BAR_H + 14, lab, MONO, 14, MUTED, a * span(t, 0.45 + 0.05 * i, 0.4),
               anchor=anchor)

    drain = ease_io((t - FREE_AT - 0.1) / 0.5)
    for t0, off in READS:
        if t < t0:
            continue
        g = ease((t - t0) / 0.18)
        bx = BAR_X0 + (BAR_X1 - BAR_X0) * off / FILE_SIZE
        h = (BAR_H - 8) * g * (1 - drain)
        if h > 0.2:
            c.rect(bx - 2, y + BAR_H - 4 - h, bx + 2, y + BAR_H - 4, fill=fade(ACCENT, a), r=1)

    # Log: newest line at the bottom, earlier lines ease upward.
    top, step, rows = 372, 30, 8
    shown = [(t0, s, col) for t0, s, col in LOG if t >= t0]
    if shown:
        slide = ease((t - shown[-1][0]) / 0.16)
        n = len(shown)
        for k, (t0, s, col) in enumerate(shown):
            if n <= rows:
                row = k                                   # still filling: lines stack down
            else:
                row = rows - 1 - ((n - 1 - k) - (1 - slide))   # full: older lines ease up
            if row < -0.99:
                continue
            la = a * ease((t - t0) / 0.16) * clamp(row + 1)
            c.text(M, top + row * step + dy, s, MONO, 18, col, la)


LANES = 64
CANCEL_RATE = 0.35
STATS = [("reads", 4315), ("cancelled", 1498), ("aborted", 601), ("mismatched files", 0)]

_rng = random.Random(42)
LANE_PLAN = []
for _ in range(LANES):
    plan, at = [], _rng.uniform(0, 0.06)
    while at < 1.0:
        dur = _rng.uniform(0.05, 0.11)
        cancel = _rng.random() < CANCEL_RATE
        stop = _rng.uniform(0.2, 0.8) if cancel else 1.0
        plan.append((at, dur, cancel, stop))
        at += dur * stop + _rng.uniform(0.005, 0.02)
    LANE_PLAN.append(plan)


def scene_stress(c, t):
    a_in = span(t, PART2_IN, 0.45)
    a_out = 1 - ease_io((t - PART2_OUT) / 0.3)
    a = a_in * a_out
    if a <= 0:
        return
    dy = 14 * (1 - a_in) - 18 * (1 - a_out)

    c.text(M, 72 + dy, "$ hydrant torture C:\\Hydrant --readers 64 --cancel-rate 0.35 --rounds 3",
           MONO, 18, TEXT, a)

    p = clamp((t - RUN_START) / RUN_LEN)
    lx0, lx1, ly0, lh, gap = M, 700, 128, 3, 2
    end_t = RUN_START + RUN_LEN
    for i, plan in enumerate(LANE_PLAN):
        y = ly0 + i * (lh + gap) + dy
        c.rect(lx0, y, lx1, y + lh, fill=fade(TRACK, a), r=0)
        if not (RUN_START <= t < end_t + 0.3):
            continue
        la = a * (1 - ease_io((t - end_t) / 0.3))   # settle instead of snapping off
        pp = min(p, 0.999)
        for at, dur, cancel, stop in plan:
            if pp < at:
                break
            q = clamp((pp - at) / dur)
            stopped = cancel and q >= stop
            if pp > at + dur * stop + (0.03 if cancel else 0.0):
                continue
            if stopped:
                linger = 1 - clamp((pp - at - dur * stop) / 0.03)
                c.rect(lx0, y, lx0 + (lx1 - lx0) * stop, y + lh,
                       fill=fade(FAINT, la * linger), r=0)
            else:
                c.rect(lx0, y, lx0 + (lx1 - lx0) * q, y + lh, fill=fade(PURPLE, la), r=0)

    sx = 780
    c.text(sx, 128 + dy, "elapsed", MONO, 14, MUTED, a)
    c.text(sx, 148 + dy, f"{0.30 * p:.2f} s", MONO_M, 30, TEXT, a)
    note = a * (1 - span(t, end_t, 0.4))
    c.text(sx + 130, 162 + dy, "shown 6x slower", MONO, 14, MUTED, note)
    for k, (lab, v) in enumerate(STATS):
        y = 222 + k * 56 + dy
        c.text(sx, y, lab, MONO, 14, MUTED, a)
        c.text(sx, y + 18, f"{round(v * ease_io(p)):,}", MONO_M, 26, TEXT, a)

    fin = span(t, end_t + 0.15, 0.45)
    c.text(M, 520 + dy + 10 * (1 - fin), "4,315 reads, a third of them cancelled midway.",
           SANS_M, 30, TEXT, a * fin)
    fin2 = span(t, end_t + 0.3, 0.45)
    c.text(M, 564 + dy + 10 * (1 - fin2), "Every file still matches its SHA-256.",
           SANS_M, 30, MUTED, a * fin2)


def scene_end(c, t):
    a = span(t, END_IN, 0.5)
    if a <= 0:
        return
    dy = 14 * (1 - a)
    logo(c, M - 6, 214 + dy, 84, a)
    c.text(M + 92, 210 + dy, "Hydrant", SANS_SB, 72, TEXT, a)
    b = span(t, END_IN + 0.12, 0.5)
    dyb = 14 * (1 - b)
    c.text(M, 318 + dyb, "Remote files as a normal Windows folder.", SANS, 30, TEXT, b)
    c.text(M, 362 + dyb,
           "Programs open them like any file. Only the bytes they read are downloaded.",
           SANS, 22, MUTED, b)
    e = span(t, END_IN + 0.28, 0.5)
    dye = 14 * (1 - e)
    cmd = "hydrant mount-hf openai-community/gpt2 C:\\Models\\gpt2"
    cw = c.width(cmd, MONO, 20)
    c.rect(M, 440 + dye, M + cw + 48, 492 + dye, fill=fade(TRACK, e), outline=fade(LINE, e))
    c.text(M + 24, 466 + dye, cmd, MONO, 20, TEXT, e, anchor="lm")
    c.text(M, 548 + dye, "github.com/emalinow-ctrl/hydrant   ·   built on .NET 11", MONO, 18, MUTED,
           span(t, END_IN + 0.45, 0.5))


def app_bar(c, t):
    """A thin top bar, like a dev dashboard's header, present for the whole take."""
    a = span(t, 0.0, 0.4)
    c.rect(0, 0, OUT_W, 44, fill=fade(BAR, a), r=0)
    c.rect(0, 43, OUT_W, 44, fill=fade(LINE, a), r=0)
    logo(c, M - 4, 9, 26, a)
    c.text(M + 30, 22, "Hydrant", SANS_SB, 16, TEXT, a, anchor="lm")
    if t < END_IN:
        view = "C:\\Hydrant\\media" if t < PART1_OUT + 0.1 else "torture"
        c.text(M + 30 + c.width("Hydrant", SANS_SB, 16) + 18, 22, view, MONO, 14, MUTED, a, anchor="lm")
    c.text(OUT_W - M, 22, "net11.0  ·  NativeAOT  ·  win-x64", MONO, 14, MUTED, a, anchor="rm")


def render(t):
    c = Canvas()
    app_bar(c, t)
    scene_file(c, t)
    scene_stress(c, t)
    scene_end(c, t)
    return c.out()


def main():
    out_dir = sys.argv[1] if len(sys.argv) > 1 else os.path.join(HERE, "..", "docs")
    tmp = tempfile.mkdtemp(prefix="hydrant-demo-")
    try:
        n = int(TOTAL * FPS)
        for i in range(n):
            render(i / FPS).save(os.path.join(tmp, f"f{i:05d}.png"), compress_level=1)
        src = os.path.join(tmp, "f%05d.png")
        mp4 = os.path.join(out_dir, "demo.mp4")
        gif = os.path.join(out_dir, "demo.gif")
        subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-framerate", str(FPS), "-i", src,
                        "-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "18", "-preset", "slow",
                        "-tune", "animation", "-r", str(FPS), "-movflags", "+faststart", mp4],
                       check=True)
        vf = ("fps=30,scale=960:-1:flags=lanczos,split[a][b];"
              "[a]palettegen=max_colors=128:stats_mode=full[p];"
              "[b][p]paletteuse=dither=none:diff_mode=rectangle")
        subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", mp4, "-vf", vf,
                        "-loop", "0", gif], check=True)
        print(f"{mp4}: {os.path.getsize(mp4):,} bytes; {gif}: {os.path.getsize(gif):,} bytes; "
              f"{n / FPS:.1f} s at {FPS} fps")
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    main()
