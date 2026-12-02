#!/usr/bin/env python3
"""
_Horizon: превью обёрток (скинов) оружия.

Рендерит реальные спрайты оружия из RSI с каждой обёрткой из
Resources/Prototypes/_Horizon/WeaponWrap/wraps.yml. Алгоритм перекраски
повторяет шейдер Resources/Textures/_Horizon/Shaders/weapon_wrap.swsl 1-в-1,
поэтому картинка соответствует тому, как оружие выглядит в игре.

Использование:
    python3 Tools/_Horizon/weapon_wrap_preview.py [выходной.png] [--rolls выход_рулоны.png]
"""
import json
import sys
from pathlib import Path

import numpy as np
import yaml
from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[2]
TEX = ROOT / "Resources" / "Textures"
WRAPS = ROOT / "Resources" / "Prototypes" / "_Horizon" / "WeaponWrap" / "wraps.yml"
FTL = ROOT / "Resources" / "Locale" / "ru-RU" / "_Horizon" / "weapon-wrap.ftl"

PATTERNS = {"Solid": 0, "Camo": 1, "Stripes": 2, "Carbon": 3, "Gradient": 4, "Hologram": 5}

# (подпись, rsi, слой base, слой магазина поверх (не перекрашивается))
GUNS = [
    ("Soland-Moss", "_NF/Objects/Weapons/Guns/Rifles/solandmoss.rsi", "base", "mag-0"),
    ("Mk58", "Objects/Weapons/Guns/Pistols/mk58.rsi", "base", "mag-0"),
    ("C-20r", "Objects/Weapons/Guns/SMGs/c20r.rsi", "base", "mag-0"),
    ("Лектер", "Objects/Weapons/Guns/Rifles/lecter.rsi", "base", "mag-0"),
    ("Дробовик", "Objects/Weapons/Guns/Shotguns/pump.rsi", "icon", None),
    ("Снайперка", "Objects/Weapons/Guns/Snipers/heavy_sniper.rsi", "base", None),
    ("Лазер", "Objects/Weapons/Guns/Battery/laser_gun.rsi", "base", "mag-unshaded-4"),
]

LUMA = np.array([0.299, 0.587, 0.114])


# ---------- 1-в-1 с weapon_wrap.swsl ----------

def fract(x):
    return x - np.floor(x)


def smoothstep(e0, e1, x):
    t = np.clip((x - e0) / (e1 - e0), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def hash2(px, py):
    return fract(np.sin(px * 127.1 + py * 311.7) * 43758.5453)


def vnoise(px, py):
    ix, iy = np.floor(px), np.floor(py)
    fx, fy = px - ix, py - iy
    a = hash2(ix, iy)
    b = hash2(ix + 1.0, iy)
    c = hash2(ix, iy + 1.0)
    d = hash2(ix + 1.0, iy + 1.0)
    ux = fx * fx * (3.0 - 2.0 * fx)
    uy = fy * fy * (3.0 - 2.0 * fy)
    return (a + (b - a) * ux) + (c - a) * uy * (1.0 - ux) + (d - b) * ux * uy


def hsv2rgb(h, s, v):
    k = np.stack([np.full_like(h, 1.0), np.full_like(h, 2.0 / 3.0), np.full_like(h, 1.0 / 3.0)], -1)
    p = np.abs(fract(h[..., None] + k) * 6.0 - 3.0)
    return v * (1.0 + s * (np.clip(p - 1.0, 0.0, 1.0) - 1.0))


def mix(a, b, t):
    return a + (b - a) * t


def wrap_shader(rgba, wrap, time=0.0):
    """rgba: float32 HxWx4 в [0,1]. Возвращает перекрашенный HxWx4."""
    h, w = rgba.shape[:2]
    rgb = rgba[..., :3]
    # pix = floor(UV / TEXTURE_PIXEL_SIZE); uv2 = UV2 (локальные координаты кадра)
    py, px = np.mgrid[0:h, 0:w].astype(np.float64)
    uvx = (px + 0.5) / w
    uvy = (py + 0.5) / h

    primary, secondary, tertiary = wrap["primary"], wrap["secondary"], wrap["tertiary"]
    pattern = wrap["pattern"]

    lum = rgb @ LUMA
    l = np.clip((lum - 0.06) * 1.55, 0.0, 1.0)

    if pattern == 1:  # камуфляж
        n = vnoise(px / 4.0, py / 4.0) * 0.65 + vnoise(px / 2.0 + 17.0, py / 2.0 + 3.0) * 0.35
        c = np.where((n < 0.40)[..., None], secondary, np.where((n < 0.64)[..., None], primary, tertiary))
    elif pattern == 2:  # тигр
        s = fract((px + py * 0.7 + vnoise(px / 3.0, py / 3.0) * 3.0) / 6.0)
        c = np.where((s < 0.30)[..., None], secondary, primary)
    elif pattern == 3:  # карбон
        cell = np.mod(np.floor(px / 2.0) + np.floor(py / 2.0), 2.0)
        weave = np.mod(px + py, 2.0) * 0.35
        c = mix(primary, secondary, np.clip(cell * 0.75 + weave, 0.0, 1.0)[..., None])
    elif pattern == 4:  # градиент
        t = smoothstep(0.1, 0.9, uvx)
        c = mix(primary, secondary, t[..., None])
    elif pattern == 5:  # голограмма
        hue = fract(uvx * 0.9 + uvy * 0.35 + time * 0.25)
        c = hsv2rgb(hue, 0.55, 1.0)
    else:
        c = np.broadcast_to(primary, rgb.shape)

    # overlay: сохраняет объём исходного спрайта
    lo = 2.0 * l[..., None] * c
    hi = 1.0 - 2.0 * (1.0 - l[..., None]) * (1.0 - c)
    res = np.where((l < 0.5)[..., None], lo, hi)

    if wrap["metallic"]:
        spec = (l ** 3.0) * 0.75
        res = res * (0.75 + 0.35 * l[..., None]) + spec[..., None] * mix(np.ones(3), c, 0.35)

    # контур (очень тёмные пиксели) не трогаем
    k = smoothstep(0.05, 0.13, lum) * wrap["strength"]
    out = mix(rgb, np.clip(res, 0.0, 1.0), k[..., None])
    return np.concatenate([out, rgba[..., 3:]], -1)


# ---------- загрузка ----------

def hex_color(s):
    s = s.lstrip("#")
    return np.array([int(s[i:i + 2], 16) / 255.0 for i in (0, 2, 4)])


def load_wraps():
    data = yaml.safe_load(WRAPS.read_text(encoding="utf-8"))
    names = {}
    if FTL.exists():
        for line in FTL.read_text(encoding="utf-8").splitlines():
            if " = " in line and not line.startswith("#"):
                k, v = line.split(" = ", 1)
                names[k.strip()] = v.strip()
    wraps = []
    for p in data:
        if p.get("type") != "weaponWrap":
            continue
        prim = p.get("primary", "#FFFFFF")
        wraps.append({
            "id": p["id"],
            "label": names.get(p["name"], p["id"]),
            "pattern": PATTERNS[p.get("pattern", "Solid")],
            "primary": hex_color(prim),
            "secondary": hex_color(p.get("secondary", prim)),
            "tertiary": hex_color(p.get("tertiary", p.get("secondary", prim))),
            "metallic": bool(p.get("metallic", False)),
            "strength": float(p.get("strength", 0.92)),
            "inhand": hex_color(p.get("inhandColor", prim)),
        })
    return wraps


def load_state(rsi, state):
    rsi_path = TEX / rsi
    meta = json.loads((rsi_path / "meta.json").read_text())
    sx, sy = meta["size"]["x"], meta["size"]["y"]
    img = Image.open(rsi_path / f"{state}.png").convert("RGBA")
    frame = img.crop((0, 0, sx, sy))  # первый кадр, направление south
    return np.asarray(frame, dtype=np.float64) / 255.0


def to_img(arr):
    return Image.fromarray((np.clip(arr, 0, 1) * 255 + 0.5).astype(np.uint8), "RGBA")


def render_gun(gun, wrap, time=0.0):
    _, rsi, base, mag = gun
    arr = load_state(rsi, base)
    if wrap is not None:
        arr = wrap_shader(arr, wrap, time)
    img = to_img(arr)
    if mag:
        img.alpha_composite(to_img(load_state(rsi, mag)))
    return img


# ---------- сетка ----------

SCALE = 4
CELL = 32 * SCALE
LABEL_W = 290
HEAD_H = 40
BG = (34, 36, 42, 255)
BG_ALT = (40, 43, 50, 255)
FG = (225, 228, 235, 255)
MUTED = (150, 156, 168, 255)


def font(size, bold=False):
    name = "DejaVuSans-Bold.ttf" if bold else "DejaVuSans.ttf"
    try:
        return ImageFont.truetype(f"/usr/share/fonts/truetype/dejavu/{name}", size)
    except OSError:
        return ImageFont.load_default()


def build_grid(wraps):
    rows = [None] + wraps
    w = LABEL_W + CELL * len(GUNS) + 16
    h = HEAD_H + CELL * len(rows) + 16
    sheet = Image.new("RGBA", (w, h), BG)
    d = ImageDraw.Draw(sheet)
    f, fb, fs = font(18), font(18, True), font(13)

    for ci, gun in enumerate(GUNS):
        x = LABEL_W + ci * CELL
        d.text((x + CELL // 2, HEAD_H // 2), gun[0], fill=FG, font=fb, anchor="mm")

    for ri, wrap in enumerate(rows):
        y = HEAD_H + ri * CELL
        d.rectangle((0, y, w, y + CELL - 1), fill=BG_ALT if ri % 2 else BG)
        if wrap is None:
            d.text((16, y + CELL // 2), "Без обёртки", fill=MUTED, font=f, anchor="lm")
        else:
            d.rounded_rectangle((16, y + CELL // 2 - 14, 44, y + CELL // 2 + 14), 5,
                                fill=tuple((wrap["inhand"] * 255).astype(int)) + (255,))
            d.text((56, y + CELL // 2 - 9), wrap["label"], fill=FG, font=f, anchor="lm")
            kind = [k for k, v in PATTERNS.items() if v == wrap["pattern"]][0]
            d.text((56, y + CELL // 2 + 13), kind + (" · metallic" if wrap["metallic"] else ""),
                   fill=MUTED, font=fs, anchor="lm")
        for ci, gun in enumerate(GUNS):
            img = render_gun(gun, wrap).resize((CELL, CELL), Image.NEAREST)
            sheet.alpha_composite(img, (LABEL_W + ci * CELL, y))
    return sheet


def build_hologram_gif(wraps, out):
    holo = next((w for w in wraps if w["pattern"] == 5), None)
    if holo is None:
        return
    frames = []
    for i in range(16):
        t = i / 16 * 4.0
        fr = Image.new("RGBA", (CELL * len(GUNS), CELL), BG)
        for ci, gun in enumerate(GUNS):
            fr.alpha_composite(render_gun(gun, holo, t).resize((CELL, CELL), Image.NEAREST), (ci * CELL, 0))
        frames.append(fr.convert("RGB"))
    frames[0].save(out, save_all=True, append_images=frames[1:], duration=90, loop=0)


def build_rolls(wraps, out):
    rsi = "_Horizon/Objects/Tools/weapon_wrap.rsi"
    if not (TEX / rsi).exists():
        return
    s = 32 * 5
    sheet = Image.new("RGBA", (s * len(wraps), s + 34), BG)
    d = ImageDraw.Draw(sheet)
    for i, wrap in enumerate(wraps):
        roll = load_state(rsi, "roll")
        film = wrap_shader(load_state(rsi, "film"), wrap)
        img = to_img(roll)
        img.alpha_composite(to_img(film))
        img.alpha_composite(to_img(load_state(rsi, "shine")))
        sheet.alpha_composite(img.resize((s, s), Image.NEAREST), (i * s, 0))
        d.text((i * s + s // 2, s + 16), wrap["label"], fill=FG, font=font(14), anchor="mm")
    sheet.save(out)


def main():
    out = Path(sys.argv[1]) if len(sys.argv) > 1 and not sys.argv[1].startswith("--") else Path("weapon_wraps_preview.png")
    wraps = load_wraps()
    build_grid(wraps).save(out)
    build_hologram_gif(wraps, out.with_name(out.stem + "_hologram.gif"))
    build_rolls(wraps, out.with_name(out.stem + "_rolls.png"))
    print(f"saved {out}")


if __name__ == "__main__":
    main()
