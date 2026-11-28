"""Cut the Conveyor Chef trailer from the auto-played recording.

Input : Trailer/raw/gameplay.mp4 + Trailer/raw/markers.json (Tools > Trailer > Record Gameplay Clips)
Output: Trailer/ConveyorChef_Trailer_16x9.mp4 (1920x1080) and Trailer/ConveyorChef_Trailer_9x16.mp4 (1080x1920)

Structure (like a mobile-game ad): hook card -> gameplay that gets harder, with a level counter,
captions and a tapping hand -> world map -> logo end card. Music from the game, plus the game's
own tap and level-complete sounds on every tap and win.

    python -I Tools/trailer/build_trailer.py [--only 9x16|16x9]
"""
import json
import os
import shutil
import subprocess
import sys
import wave

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
RAW = os.path.join(ROOT, "Trailer", "raw")
WORK = os.path.join(ROOT, "Trailer", "work")
OUT = os.path.join(ROOT, "Trailer")
GAME = os.path.join(ROOT, "Assets", "Project Data", "Game")
FPS = 30

FONT = os.path.join(GAME, "Fonts", "FredokaOne", "FredokaOne.ttf")
HERO_ART = os.path.join(ROOT, "Assets", "Art", "Logo.png")
END_LOGO = os.path.join(ROOT, "Assets", "Art", "Main Logo.png")
HAND = os.path.join(GAME, "Images", "Base", "Tutorial", "ui_pointer.png")
HAND_CLICK = os.path.join(GAME, "Images", "Base", "Tutorial", "ui_pointer_click.png")
MUSIC = os.path.join(GAME, "Audio", "Music", "cooking_funk_show.mp3")
SFX_TAP = os.path.join(GAME, "Audio", "Sounds", "character_click.wav")
SFX_WIN = os.path.join(GAME, "Audio", "Sounds", "level_complete.wav")
SFX_COIN = os.path.join(GAME, "Audio", "Sounds", "coin_appear.wav")

YELLOW = (255, 212, 40)
WHITE = (255, 255, 255)
OUTLINE = (60, 22, 8)
RED = (226, 38, 38)

# The story, in order: the chef starts in China, finishes it, unlocks Japan, travels on through
# Asia, then to new continents. Shot types:
#   hook     still art + caption
#   broll    a recorded screen (segment name prefix; nth = which one when it was recorded twice)
#   play     level N: where = start / mid / win, or power = the shot where that power-up is used
# Every gameplay shot carries the country's flag badge instead of a level number.
FLAG_DIR = os.path.join(GAME, "Images", "CountryComplete")
COUNTRIES = {0: ("china", "CHINA"), 1: ("japan", "JAPAN"), 2: ("india", "INDIA"), 3: ("south_korea", "SOUTH KOREA"),
             4: ("thailand", "THAILAND"), 5: ("usa", "USA"), 6: ("mexico", "MEXICO"), 15: ("italy", "ITALY"),
             16: ("france", "FRANCE"), 17: ("spain", "SPAIN"), 20: ("morocco", "MOROCCO")}
MONTAGE = "35 COUNTRIES TO COOK!"
STORY = [
    dict(type="hook", art=HERO_ART, dur=2.5, caption="CHEF'S DREAM: COOK THE WORLD!"),
    dict(type="broll", seg="worldmap_0", dur=2.5, caption="FIRST STOP: CHINA!"),
    dict(type="play", level=3, where="start", dur=4.5, caption="THE FIRST ORDERS ARRIVE!"),
    dict(type="play", level=25, power="hint", dur=5.0, caption="STUCK? GET A HINT!"),
    dict(type="broll", seg="complete_0", dur=3.5, offset=0.4, caption="RESTAURANT UNLOCKED!"),
    dict(type="broll", seg="countrymap_0", nth=2, dur=3.0, caption="NEXT STOP: JAPAN!"),
    dict(type="play", level=35, where="mid", dur=4.0, caption="NEW DISHES, BIGGER ORDERS!"),
    dict(type="play", level=60, power="shuffle", dur=4.5, caption="SHUFFLE THE BOARD!"),
    dict(type="play", level=80, power="undo", dur=4.0, caption="OOPS? UNDO IT!"),
    dict(type="play", level=115, power="extra", dur=4.0, caption="EXTRA PLATE!"),
    dict(type="play", level=140, where="start", dur=2.5, caption="SO MANY DISHES!"),
    dict(type="broll", seg="worldmap_1", dur=2.5, caption="NEW CONTINENTS UNLOCKED!"),
    dict(type="play", level=165, where="start", dur=1.6, caption=MONTAGE),
    dict(type="play", level=200, where="start", dur=1.6, caption=MONTAGE),
    dict(type="play", level=475, where="start", dur=1.6, caption=MONTAGE),
    dict(type="play", level=505, where="start", dur=1.6, caption=MONTAGE),
    dict(type="play", level=533, where="start", dur=1.6, caption=MONTAGE),
    dict(type="play", level=625, where="start", dur=1.6, caption=MONTAGE),
    dict(type="play", level=3, where="win", dur=3.5, caption="CAN YOU SERVE THEM ALL?"),
]
MAP_SECONDS = 4.0
END_SECONDS = 5.5
WIN_SCREEN = 4.5      # seconds the recorder keeps after a level ends (TrailerAutoPlayer)


def run(args, cwd=WORK):
    print(">", " ".join(a if " " not in a else '"%s"' % a for a in args[:12]), "..." if len(args) > 12 else "")
    subprocess.run(args, cwd=cwd, check=True)


# ------------------------------------------------------------------ graphics (PIL)

def font(size):
    return ImageFont.truetype(FONT, size)


def wrap2(text):
    """Split a caption into two balanced lines."""
    words = text.split()
    if len(words) < 2:
        return text
    best = min(range(1, len(words)), key=lambda i: abs(len(" ".join(words[:i])) - len(" ".join(words[i:]))))
    return " ".join(words[:best]) + "\n" + " ".join(words[best:])


def text_png(path, text, size, fill=WHITE, stroke=OUTLINE, stroke_w=None, shadow=True, max_w=None, band=False,
             wrap=False):
    """Chunky outlined game-style text, transparent PNG sized to fit (optionally on a dark band)."""
    def measure(t, f, sw):
        return ImageDraw.Draw(Image.new("RGBA", (1, 1))).multiline_textbbox((0, 0), t, font=f, stroke_width=sw,
                                                                            align="center", spacing=size // 8)
    stroke_w = stroke_w if stroke_w is not None else max(4, size // 9)
    f = font(size)
    if wrap and max_w and measure(text, f, stroke_w)[2] > max_w:
        text = wrap2(text)
    while max_w and measure(text, f, stroke_w)[2] > max_w and size > 20:
        size -= 4
        f = font(size)
        stroke_w = max(4, size // 9)
    l, t, r, b = (int(round(v)) for v in measure(text, f, stroke_w))
    pad = stroke_w + (34 if band else 16)
    w, h = r - l + pad * 2, b - t + pad * 2 + (10 if shadow else 0)
    img = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    if band:
        ImageDraw.Draw(img).rounded_rectangle((0, 4, w - 1, h - 1), radius=min(h // 2, 60), fill=(25, 12, 6, 170))
    if shadow:
        sh = Image.new("RGBA", (w, h), (0, 0, 0, 0))
        ImageDraw.Draw(sh).multiline_text((pad - l, pad - t + 10), text, font=f, fill=(0, 0, 0, 150), align="center",
                                          spacing=size // 8, stroke_width=stroke_w, stroke_fill=(0, 0, 0, 150))
        img = Image.alpha_composite(img, sh.filter(ImageFilter.GaussianBlur(6)))
    d = ImageDraw.Draw(img)
    d.multiline_text((pad - l, pad - t), text, font=f, fill=fill, align="center", spacing=size // 8,
                     stroke_width=stroke_w, stroke_fill=stroke)
    img.save(path)
    return img.size


def level_badge_png(path, level, scale=1.0):
    """'LEVEL' over a big number, like the counter in the reference ad."""
    s = scale
    top = font(int(54 * s))
    num = font(int(150 * s))
    sw1, sw2 = int(8 * s), int(14 * s)
    t1 = "LEVEL"
    t2 = str(level)
    b1 = top.getbbox(t1, stroke_width=sw1)
    b2 = num.getbbox(t2, stroke_width=sw2)
    w = max(b1[2] - b1[0], b2[2] - b2[0]) + int(40 * s)
    h = (b1[3] - b1[1]) + (b2[3] - b2[1]) + int(40 * s)
    img = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    x1 = (w - (b1[2] - b1[0])) // 2 - b1[0]
    d.text((x1, int(10 * s) - b1[1]), t1, font=top, fill=WHITE, stroke_width=sw1, stroke_fill=OUTLINE)
    x2 = (w - (b2[2] - b2[0])) // 2 - b2[0]
    y2 = int(10 * s) + (b1[3] - b1[1]) + int(6 * s) - b2[1]
    d.text((x2, y2), t2, font=num, fill=YELLOW, stroke_width=sw2, stroke_fill=OUTLINE)
    img.save(path)
    return img.size


def flag_coin(country, size):
    """The game's round flag coin; for countries without one, the same look drawn here."""
    key, _ = COUNTRIES[country]
    path = os.path.join(FLAG_DIR, "flag_%s.png" % key)
    if os.path.exists(path):
        return Image.open(path).convert("RGBA").resize((size, size), Image.LANCZOS)
    S = 512
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    inner = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(inner)
    vert = {"italy": [(0, 146, 70), (255, 255, 255), (206, 43, 55)],
            "france": [(0, 85, 164), (255, 255, 255), (239, 65, 53)],
            "mexico": [(0, 104, 71), (255, 255, 255), (206, 17, 38)]}
    if key in vert:
        for i, c in enumerate(vert[key]):
            d.rectangle((i * S // 3, 0, (i + 1) * S // 3, S), fill=c)
        if key == "mexico":
            d.ellipse((S * 0.42, S * 0.42, S * 0.58, S * 0.58), fill=(140, 90, 40))
    elif key == "spain":
        d.rectangle((0, 0, S, S), fill=(170, 21, 27))
        d.rectangle((0, S // 4, S, 3 * S // 4), fill=(241, 191, 0))
    elif key == "usa":
        for i in range(13):
            d.rectangle((0, i * S / 13, S, (i + 1) * S / 13), fill=(178, 34, 52) if i % 2 == 0 else (255, 255, 255))
        d.rectangle((0, 0, S * 0.5, S * 7 / 13), fill=(60, 59, 110))
        for r in range(4):
            for c in range(4):
                x, y = 30 + c * 55, 28 + r * 62
                d.ellipse((x, y, x + 16, y + 16), fill=(255, 255, 255))
    elif key == "morocco":
        import math
        d.rectangle((0, 0, S, S), fill=(193, 39, 45))
        pts = [(S / 2 + 120 * math.sin(math.radians(a * 144)), S / 2 - 120 * math.cos(math.radians(a * 144))) for a in range(5)]
        d.line(pts + [pts[0]], fill=(0, 98, 51), width=22)
    mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(mask).ellipse((40, 40, S - 40, S - 40), fill=255)
    gloss = Image.new("RGBA", (S, S), (255, 255, 255, 0))
    ImageDraw.Draw(gloss).ellipse((90, 60, S - 90, S // 2), fill=(255, 255, 255, 55))
    inner = Image.alpha_composite(inner, gloss)
    ImageDraw.Draw(img).ellipse((14, 14, S - 14, S - 14), fill=(120, 70, 10))
    ImageDraw.Draw(img).ellipse((22, 22, S - 22, S - 22), fill=(242, 190, 40))
    img.paste(inner, (0, 0), mask)
    # the game's coins have a margin around them: match it
    padded = Image.new("RGBA", (int(S * 1.22), int(S * 1.22)), (0, 0, 0, 0))
    padded.paste(img, ((padded.width - S) // 2, (padded.height - S) // 2), img)
    return padded.resize((size, size), Image.LANCZOS)


def country_badge_png(path, country, scale=1.0):
    """Where the chef is cooking: the flag coin with the country name under it."""
    coin = flag_coin(country, int(170 * scale))
    name = COUNTRIES[country][1]
    tmp = path + ".name.png"
    nw, nh = text_png(tmp, name, int(58 * scale), fill=YELLOW, shadow=False)
    label = Image.open(tmp)
    w = max(coin.width, nw)
    img = Image.new("RGBA", (w, coin.height + nh - int(12 * scale)), (0, 0, 0, 0))
    img.paste(coin, ((w - coin.width) // 2, 0), coin)
    img.alpha_composite(label, ((w - nw) // 2, coin.height - int(12 * scale)))
    img.save(path)
    os.remove(tmp)
    return img.size


def button_png(path, text, width):
    h = int(width * 0.27)
    img = Image.new("RGBA", (width + 20, h + 30), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle((10, 18, width + 10, h + 18), radius=h // 2, fill=(20, 110, 30))
    d.rounded_rectangle((10, 6, width + 10, h + 6), radius=h // 2, fill=(70, 200, 60), outline=WHITE, width=max(4, h // 18))
    f = font(int(h * 0.52))
    l, t, r, b = f.getbbox(text, stroke_width=4)
    d.text(((width + 20 - (r - l)) // 2 - l, 6 + (h - (b - t)) // 2 - t), text, font=f, fill=WHITE,
           stroke_width=4, stroke_fill=(20, 90, 20))
    img.save(path)
    return img.size


def blurred_cover(src, size, path, blur=28, darken=0.55):
    im = Image.open(src).convert("RGB")
    W, H = size
    k = max(W / im.width, H / im.height)
    im = im.resize((int(im.width * k) + 1, int(im.height * k) + 1), Image.LANCZOS)
    x, y = (im.width - W) // 2, (im.height - H) // 2
    im = im.crop((x, y, x + W, y + H)).filter(ImageFilter.GaussianBlur(blur))
    im = Image.eval(im, lambda v: int(v * darken))
    im.save(path)


# ------------------------------------------------------------------ hand motion

def hand_expr(taps, axis, scale, offset, tip):
    """Piecewise path for the hand: rests on a tap, glides to the next one just before it."""
    if not taps:
        return "-500"
    pts = [(t, (x if axis == "x" else y) * scale + offset - tip) for t, x, y in taps]
    expr = "%.1f" % pts[-1][1]
    for i in range(len(pts) - 1, 0, -1):
        t0, v0 = pts[i - 1]
        t1, v1 = pts[i]
        a = max(t0 + 0.05, t1 - 0.24)
        b = t1 - 0.03
        glide = "(%.1f+(%.1f)*(1-pow(1-(t-%.3f)/%.3f,2)))" % (v0, v1 - v0, a, max(0.01, b - a))
        expr = "if(lt(t,%.3f),%.1f,if(lt(t,%.3f),%s,%s))" % (a, v0, b, glide, expr)
    return expr


def click_enable(taps):
    if not taps:
        return "0"
    return "+".join("between(t,%.3f,%.3f)" % (t - 0.03, t + 0.12) for t, _, _ in taps)


# ------------------------------------------------------------------ clips

def encode_args():
    return ["-c:v", "libx264", "-preset", "medium", "-crf", "17", "-pix_fmt", "yuv420p", "-r", str(FPS), "-an"]


def gameplay_clip(out, fmt, src, t0, dur, taps, country, caption, idx):
    """One beat: recorded gameplay with the hand, the country badge and a caption."""
    W, H = (1080, 1920) if fmt == "v" else (1920, 1080)
    cap = "cap_%s_%d.png" % (fmt, idx)
    badge = "badge_%s_%d.png" % (fmt, idx)
    if fmt == "v":
        cw, ch = text_png(os.path.join(WORK, cap), caption, 88, max_w=1000, band=True)
        bw, bh = country_badge_png(os.path.join(WORK, badge), country, 0.85)
        gscale, gx, gy = 1.0, 0, 0
        # in the strip between the board and the power-up bar, clear of the dishes
        cap_x, cap_y = (W - cw) // 2, int(H * 0.815) - ch
        badge_x, badge_y = 24, int(H * 0.175)
        hand_w = 150
    else:
        cw, ch = text_png(os.path.join(WORK, cap), caption, 104, max_w=600, wrap=True)
        bw, bh = country_badge_png(os.path.join(WORK, badge), country, 1.3)
        gscale = H / 1920.0
        gw = int(round(1080 * gscale / 2)) * 2
        gx, gy = (W - gw) // 2, 0
        side = (W - gw) // 2
        badge_x, badge_y = (side - bw) // 2, (H - bh) // 2
        cap_x, cap_y = gx + gw + (side - cw) // 2, (H - ch) // 2
        hand_w = 96

    rel = [(t - t0, x, y) for t, x, y in taps if t0 - 0.3 <= t <= t0 + dur]
    tip = hand_w * 0.36                  # fingertip sits ~36% across the pointer image
    hx = hand_expr(rel, "x", 1080 * gscale, gx, tip)
    hy = hand_expr(rel, "y", 1920 * gscale, gy, 0)

    if fmt == "v":
        base = "[0:v]scale=1080:1920,setsar=1[g];[g]null[bg0];"
    else:
        gw = int(round(1080 * gscale / 2)) * 2
        base = ("[0:v]split[a][b];"
                "[a]scale=1920:-2,crop=1920:1080,gblur=sigma=28,eq=brightness=-0.12:saturation=1.2[bgb];"
                "[b]scale=%d:1080,setsar=1[fg];"
                "[bgb][fg]overlay=%d:0[bg0];" % (gw, gx))
    f = base
    f += "[1:v]scale=%d:-1[hand];[2:v]scale=%d:-1[handc];" % (hand_w, hand_w)
    f += "[bg0][hand]overlay=x='%s':y='%s':enable='not(%s)'[h1];" % (hx, hy, click_enable(rel))
    f += "[h1][handc]overlay=x='%s':y='%s':enable='%s'[h2];" % (hx, hy, click_enable(rel))
    # caption pops in after a beat; badge is there from the first frame
    f += "[3:v]format=rgba,fade=in:st=0.35:d=0.2:alpha=1[capf];"
    f += "[h2][capf]overlay=x=%d:y='%d+max(0,40*(1-(t-0.35)/0.2))'[h3];" % (cap_x, cap_y)
    f += "[4:v]format=rgba[bdg];"
    f += "[h3][bdg]overlay=%d:%d,fade=in:st=0:d=0.12:color=white[out]" % (badge_x, badge_y)

    script = os.path.join(WORK, "f_%s_%d.txt" % (fmt, idx))
    open(script, "w").write(f)
    run(["ffmpeg", "-y", "-v", "error", "-ss", "%.3f" % t0, "-t", "%.3f" % dur, "-i", src,
         "-loop", "1", "-i", "hand.png", "-loop", "1", "-i", "hand_click.png",
         "-loop", "1", "-i", cap, "-loop", "1", "-i", badge,
         "-/filter_complex", os.path.basename(script), "-map", "[out]", "-t", "%.3f" % dur]
        + encode_args() + [out])


def still_clip(out, fmt, image, dur, caption=None, zoom_from=1.0, zoom_to=1.08, card=False):
    """Hook / end card: art over its own blurred copy, slow push-in, optional caption or button."""
    W, H = (1080, 1920) if fmt == "v" else (1920, 1080)
    tag = os.path.splitext(os.path.basename(out))[0]
    bg = tag + "_bg.png"
    if card:
        # the logo art is drawn on black with a coloured glow: black lets it blend seamlessly
        Image.new("RGB", (W, H), (0, 0, 0)).save(os.path.join(WORK, bg))
    else:
        blurred_cover(image, (W, H), os.path.join(WORK, bg))
    art = Image.open(image).convert("RGBA")
    max_w, max_h = (int(W * 0.94), int(H * 0.55)) if fmt == "v" else (int(W * 0.62), int(H * 0.80))
    if card:
        max_w, max_h = (int(W * 1.15), int(H * 0.60)) if fmt == "v" else (int(W * 0.80), int(H * 0.86))
    k = min(max_w / art.width, max_h / art.height)
    art = art.resize((int(art.width * k), int(art.height * k)), Image.LANCZOS)
    mask = Image.new("L", art.size, 0)
    if card:
        # the logo sits on black: feather its edges into the background instead of a hard box
        mx, my = int(art.width * 0.10), int(art.height * 0.10)
        ImageDraw.Draw(mask).ellipse((-mx, -my, art.width + mx, art.height + my), fill=255)
        mask = mask.filter(ImageFilter.GaussianBlur(min(art.size) * 0.08))
    else:
        # soft rounded corners so the square art sits on the blur like a card
        ImageDraw.Draw(mask).rounded_rectangle((0, 0, art.width, art.height), radius=int(min(art.size) * 0.06), fill=255)
    art.putalpha(mask)
    art_png = tag + "_art.png"
    art.save(os.path.join(WORK, art_png))

    inputs = ["-loop", "1", "-i", bg, "-loop", "1", "-i", art_png]
    n = int(dur * FPS)
    ax = (W - art.width) // 2
    ay = (H - art.height) // 2 - (int(H * 0.06) if (caption or card) else 0)
    f = ("[1:v]format=rgba,scale=w='trunc(iw*(%f+(%f)*min(1,n/%d))/2)*2':h=-2:eval=frame[art];"
         % (zoom_from, zoom_to - zoom_from, n))
    f += "[0:v][art]overlay=x='(W-w)/2':y='%d-(h-%d)/2':eval=frame[s0];" % (ay + art.height // 2 - art.height // 2, art.height)
    last = "s0"
    if caption:
        cap = tag + "_cap.png"
        cw, ch = text_png(os.path.join(WORK, cap), caption, 96 if fmt == "v" else 86, max_w=int(W * 0.9), wrap=(fmt == "v"))
        inputs += ["-loop", "1", "-i", cap]
        cy = ay + art.height + (40 if fmt == "v" else 10)
        cy = min(cy, H - ch - 20)
        f += "[2:v]format=rgba,fade=in:st=0.2:d=0.25:alpha=1[c];[s0][c]overlay=%d:%d[s1];" % ((W - cw) // 2, cy)
        last = "s1"
    if card:
        btn = tag + "_btn.png"
        bw, bh = button_png(os.path.join(WORK, btn), "PLAY NOW", 560 if fmt == "v" else 460)
        inputs += ["-loop", "1", "-i", btn]
        by = min(ay + art.height + 50, H - bh - 40)
        # button pulses
        f += ("[%d:v]format=rgba,scale=w='trunc(iw*(1+0.06*sin(2*PI*t*1.6))/2)*2':h=-2:eval=frame,"
              "fade=in:st=0.5:d=0.25:alpha=1[b];" % (len(inputs) // 4 - 1))
        f += "[%s][b]overlay=x='(W-w)/2':y='%d-(h-%d)/2':eval=frame[s2];" % (last, by, bh)
        last = "s2"
    f += "[%s]fade=in:st=0:d=0.15:color=white,fade=out:st=%.2f:d=0.25[out]" % (last, dur - 0.25) if card else \
         "[%s]null[out]" % last
    script = os.path.join(WORK, "f_%s.txt" % tag)
    open(script, "w").write(f)
    run(["ffmpeg", "-y", "-v", "error"] + inputs + ["-/filter_complex", os.path.basename(script),
         "-map", "[out]", "-t", "%.3f" % dur, "-frames:v", str(n)] + encode_args() + [out])


def broll_clip(out, fmt, src, t0, dur, caption):
    caption = caption or " "
    W, H = (1080, 1920) if fmt == "v" else (1920, 1080)
    cap = "cap_map_%s.png" % fmt
    cw, ch = text_png(os.path.join(WORK, cap), caption, 92 if fmt == "v" else 84, max_w=int(W * 0.9))
    if fmt == "v":
        f = "[0:v]scale=1080:1920,setsar=1[bg0];"
        cy = int(H * 0.12)
    else:
        gw = int(round(1080 * H / 1920 / 2)) * 2
        f = ("[0:v]split[a][b];[a]scale=1920:-2,crop=1920:1080,gblur=sigma=28,eq=brightness=-0.12[bgb];"
             "[b]scale=%d:1080,setsar=1[fg];[bgb][fg]overlay=%d:0[bg0];" % (gw, (W - gw) // 2))
        cy = H - ch - 40
    f += "[1:v]format=rgba,fade=in:st=0.3:d=0.25:alpha=1[c];[bg0][c]overlay=%d:%d,fade=in:st=0:d=0.12:color=white[out]" % ((W - cw) // 2, cy)
    script = os.path.join(WORK, "f_map_%s.txt" % fmt)
    open(script, "w").write(f)
    run(["ffmpeg", "-y", "-v", "error", "-ss", "%.3f" % t0, "-t", "%.3f" % dur, "-i", src, "-loop", "1", "-i", cap,
         "-/filter_complex", os.path.basename(script), "-map", "[out]", "-t", "%.3f" % dur] + encode_args() + [out])


# ------------------------------------------------------------------ audio

def load_pcm(path, rate=48000):
    raw = subprocess.run(["ffmpeg", "-v", "error", "-i", path, "-f", "f32le", "-ac", "2", "-ar", str(rate), "-"],
                         check=True, capture_output=True).stdout
    return np.frombuffer(raw, dtype=np.float32).reshape(-1, 2).copy()


def build_audio(path, total, taps_global, wins, end_start, rate=48000):
    music = load_pcm(MUSIC, rate)
    n = int(total * rate)
    if len(music) < n:
        music = np.concatenate([music] * (n // len(music) + 1))
    mix = music[:n] * 0.55
    fade_in = int(0.3 * rate)
    mix[:fade_in] *= np.linspace(0, 1, fade_in)[:, None]
    fade_out = int(1.8 * rate)
    mix[-fade_out:] *= np.linspace(1, 0, fade_out)[:, None]

    def put(sound, t, gain):
        i = int(t * rate)
        if i >= n:
            return
        j = min(n, i + len(sound))
        mix[i:j] += sound[: j - i] * gain

    tap, win, coin = load_pcm(SFX_TAP, rate), load_pcm(SFX_WIN, rate), load_pcm(SFX_COIN, rate)
    for t in taps_global:
        put(tap, t, 0.55)
    for t in wins:
        put(win, t, 0.8)
    put(coin, end_start + 0.5, 0.7)

    peak = np.abs(mix).max()
    if peak > 0.98:
        mix *= 0.98 / peak
    pcm = (mix * 32767).astype(np.int16)
    with wave.open(path, "wb") as w:
        w.setnchannels(2)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes(pcm.tobytes())


def pick_play(segments, beat, used):
    """(segment, start) for a play beat: level N's segment (a won one first); a power beat starts
    a beat before the power-up button is tapped (in level N, else wherever it was used)."""
    level, dur = beat["level"], beat["dur"]
    named = [x for x in segments if x["level"] == level and x["result"] != "not_started"]
    named.sort(key=lambda x: x["result"] != "win")

    def free(sg, t0):
        return all(not (n == sg["name"] and a < t0 + dur and t0 < b) for n, a, b in used)

    if "power" in beat:
        cands = [(sg, pt) for sg in named for pt, k in sg.get("powers", []) if k == beat["power"]]
        cands += [(sg, pt) for sg in segments if sg not in named for pt, k in sg.get("powers", []) if k == beat["power"]]
        for sg, pt in cands:
            t0 = min(max(sg["playStart"], pt - 1.6), max(sg["playStart"], sg["end"] - dur))
            if free(sg, t0):
                return sg, t0
        return None
    for sg in named:
        play0, play1 = sg["playStart"], sg["end"] - (WIN_SCREEN if sg["result"] != "timeout" else 0.2)
        where = beat.get("where", "mid")
        if where == "start":
            t0 = play0 + 0.3
        elif where == "win":
            if sg["result"] != "win":
                continue
            t0 = max(play0, play1 - 0.8)
        else:
            t0 = max(play0, (play0 + play1) / 2 - dur / 2)
        t0 = min(t0, max(play0, sg["end"] - dur))
        if free(sg, t0):
            return sg, t0
    return None


def pick_shot(segments, beat, used):
    """Where in the recording a beat comes from: (segment, start, seconds, caption) or None."""
    def free(s, t0, dur):
        return all(not (n == s["name"] and a < t0 + dur and t0 < b) for n, a, b in used)

    def window(s, where, dur):
        play0, play1 = s["playStart"], s["end"] - WIN_SCREEN
        if where == "start":
            t0 = play0 + 0.2
        elif where == "win" and s["result"] == "win":
            t0 = max(play0, play1 - (dur - 3.0))
        else:
            t0 = max(play0, (play0 + play1) / 2 - dur / 2)
        return min(t0, max(play0, s["end"] - dur))

    kind = beat[0]
    if kind == "level":
        _, level, where, dur, caption = beat
        named = [s for s in segments if s["name"] == "level_%d" % level and s["result"] != "not_started"]
        if not named:
            return None
        s = named[0]
        return s, window(s, where, dur), dur, caption
    if kind == "power":
        _, power, dur, caption = beat
        # prefer a won level, then the earliest use
        cands = sorted(((s["result"] != "win", s["playStart"], s, pt) for s in segments
                        for pt, k in s.get("powers", []) if k == power), key=lambda x: (x[0], x[1]))
        for _, _, s, pt in cands:
            t0 = max(s["playStart"], pt - 2.0)
            t0 = min(t0, max(s["playStart"], s["end"] - dur))
            if free(s, t0, dur):
                return s, t0, dur, caption
        return None
    if kind == "final":
        _, where, dur, caption = beat
        wins = sorted((s for s in segments if s["result"] == "win" and s["level"] > 0), key=lambda s: -s["level"])
        for s in wins:
            t0 = window(s, where, dur)
            if free(s, t0, dur):
                return s, t0, dur, caption
        return None
    return None


# ------------------------------------------------------------------ main

def main():
    only = sys.argv[sys.argv.index("--only") + 1] if "--only" in sys.argv else None
    tag = sys.argv[sys.argv.index("--run") + 1] if "--run" in sys.argv else ""   # e.g. _run2
    src = os.path.join(RAW, "gameplay%s.mp4" % tag)
    markers = json.load(open(os.path.join(RAW, "markers%s.json" % tag)))
    segs = {s["name"]: s for s in markers["segments"]}
    for seg in markers["segments"]:
        seg.setdefault("powers", [])
    os.makedirs(WORK, exist_ok=True)
    shutil.copy(HAND, os.path.join(WORK, "hand.png"))
    shutil.copy(HAND_CLICK, os.path.join(WORK, "hand_click.png"))
    src_rel = os.path.relpath(src, WORK)

    for fmt, name in (("v", "9x16"), ("h", "16x9")):
        if only and only != name:
            continue
        parts, tap_times, wins = [], [], []
        t = 0.0

        used = []
        for i, beat in enumerate(STORY):
            p = os.path.join(WORK, "%s_%02d.mp4" % (fmt, i))
            dur = beat["dur"]
            if beat["type"] == "hook":
                still_clip(p, fmt, beat["art"], dur, caption=beat["caption"], zoom_from=1.0, zoom_to=1.12)
            elif beat["type"] == "broll":
                found = [x for x in markers["segments"] if x["name"].startswith(beat["seg"] + "_") or x["name"] == beat["seg"]]
                nth = beat.get("nth", 1)
                if len(found) < nth:
                    print("skip", beat["seg"], "(not in the recording)")
                    continue
                sg = found[nth - 1]
                t0 = sg["playStart"] + beat.get("offset", 0.3)
                dur = min(dur, sg["end"] - t0)
                broll_clip(p, fmt, src_rel, t0, dur, beat["caption"])
            else:
                pick = pick_play(markers["segments"], beat, used)
                if pick is None:
                    print("skip level", beat["level"], beat.get("power", ""), "(not in the recording)")
                    continue
                sg, t0 = pick
                used.append((sg["name"], t0, t0 + dur))
                taps = [tuple(x) for x in sg["taps"]]
                country = (sg["level"] - 1) // 30
                gameplay_clip(p, fmt, src_rel, t0, dur, taps, country, beat["caption"], i)
                tap_times += [t + (tt - t0) for tt, _, _ in taps if t0 <= tt <= t0 + dur]
                play1 = sg["end"] - WIN_SCREEN
                if sg["result"] == "win" and t0 <= play1 + 0.3 <= t0 + dur:
                    wins.append(t + (play1 + 0.3 - t0))
            parts.append(p)
            t += dur

        p = os.path.join(WORK, "%s_99_end.mp4" % fmt)
        still_clip(p, fmt, END_LOGO, END_SECONDS, zoom_from=0.85, zoom_to=1.0, card=True)
        parts.append(p)
        end_start = t
        t += END_SECONDS

        lst = os.path.join(WORK, "%s_list.txt" % fmt)
        open(lst, "w").write("".join("file '%s'\n" % os.path.basename(x) for x in parts))
        video = os.path.join(WORK, "%s_video.mp4" % fmt)
        run(["ffmpeg", "-y", "-v", "error", "-f", "concat", "-safe", "0", "-i", os.path.basename(lst), "-c", "copy", video])
        dur = float(subprocess.run(["ffprobe", "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", video],
                                   capture_output=True, text=True, check=True).stdout)
        audio = os.path.join(WORK, "%s_audio.wav" % fmt)
        build_audio(audio, dur, tap_times, wins, end_start)
        final = os.path.join(OUT, "ConveyorChef_Trailer_%s.mp4" % name)
        run(["ffmpeg", "-y", "-v", "error", "-i", video, "-i", audio, "-c:v", "copy", "-c:a", "aac", "-b:a", "192k",
             "-shortest", "-movflags", "+faststart", final])
        print("wrote", final, "%.1fs" % dur)


if __name__ == "__main__":
    main()
