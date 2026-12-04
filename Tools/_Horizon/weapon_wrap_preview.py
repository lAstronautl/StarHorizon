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

PATTERNS = {
    "Solid": 0, "Camo": 1, "Stripes": 2, "Carbon": 3, "Gradient": 4, "Hologram": 5,
    "Digital": 6, "Waves": 7, "Flames": 8, "Marble": 9, "Leopard": 10, "Splatter": 11,
    "Hazard": 12, "Damascus": 13, "Galaxy": 14, "Circuit": 15, "Checker": 16, "Lava": 17,
    "Split": 18, "Hex": 19, "Voronoi": 20, "Ribs": 21, "Diamond": 22, "Smoke": 23,
    "Scanner": 24, "Pulse": 25, "Glitch": 26,
    "Scales": 27, "Chevron": 28, "Rain": 29,
    "Zigzag": 30, "Ripple": 31, "Tartan": 32, "Sparkle": 33,
    "Starfall": 34, "Garland": 35, "Cosmos": 36, "BlackHole": 37, "Confetti": 38,
    "Frost": 39, "NeonGrid": 40, "Scanlines": 41,
    "Cups": 42, "Speckle": 43, "Tiles": 44, "Equalizer": 45, "ColorBars": 46, "Opal": 47, "Bubbles": 48,
    "Swirl": 49, "Psychedelic": 50, "Facets": 51, "Mesh": 52,
    "Halftone": 53, "Ink": 54, "Crystal": 55, "Synthwave": 56, "Carpet": 57, "Knots": 58,
    "FlameIcons": 59, "Studs": 60, "Stars": 61, "Ore": 62, "Panels": 63, "Shimmer": 64, "Shards": 65, "Rift": 66, "Fire": 67, "Magma": 68,
}

# Узоры, которые меняются со временем (TIME в шейдере)
ANIMATED = {5, 8, 14, 15, 17, 24, 25, 26, 29, 31, 33, 34, 35, 36, 37, 38, 39, 40, 41, 45, 46, 50, 64, 67}

# (подпись, rsi, слой base, слой магазина поверх (не перекрашивается))
GUNS = [
    # (подпись, RSI, состояние корпуса, состояние магазина/свечения, прототип для рисованных скинов)
    ("Soland-Moss", "_NF/Objects/Weapons/Guns/Rifles/solandmoss.rsi", "base", "mag-0", "NFWeaponRifleAssaultSm"),
    ("Mk58", "Objects/Weapons/Guns/Pistols/mk58.rsi", "base", "mag-0", "NFWeaponPistolMk58"),
    ("C-20r", "Objects/Weapons/Guns/SMGs/c20r.rsi", "base", "mag-0", "NFWeaponSubMachineGunC20r"),
    ("Лектер", "Objects/Weapons/Guns/Rifles/lecter.rsi", "base", "mag-0", "WeaponRifleLecter"),
    ("Дробовик", "_NF/Objects/Weapons/Guns/Shotguns/pump.rsi", "icon", None, "NFWeaponShotgunKammerer"),
    ("Снайперка", "Objects/Weapons/Guns/Snipers/heavy_sniper.rsi", "base", None, "NFWeaponRifleSniperHristov"),
    ("Лазер", "Objects/Weapons/Guns/Battery/laser_gun.rsi", "base", "mag-unshaded-4", "NFWeaponEnergyRifleCarbine"),
]

# Оружие фракции АнКо: тёмный корпус + красные диоды/стекло (для обёрток с accent)
ANCO = "_Horizon/_Fractions/AnCo/Objects/Weapons/Guns/"
GUNS_ANCO = [
    ("Пистолет", ANCO + "Ballistic/semiauto-pistol.rsi", "base", "mag-0"),
    ("Автомат", ANCO + "Ballistic/fullauto-rifle.rsi", "base", "mag-0"),
    ("Пулемёт", ANCO + "Ballistic/machinegun-rifle30.rsi", "base", "mag-0"),
    ("Дробовик", ANCO + "Ballistic/shotgun-plus.rsi", "base", "mag-0"),
    ("Консул", ANCO + "Battery/consulgun.rsi", "base", "mag-unshaded-3"),
    ("Миниган", ANCO + "Battery/minigun.rsi", "base", "mag-unshaded-1"),
    ("Снайпер", ANCO + "Battery/sniperdisabler.rsi", "base", "mag-unshaded-5"),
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


def fbm(px, py):
    return vnoise(px, py) * 0.6 + vnoise(px * 2.0 + 11.0, py * 2.0 + 5.0) * 0.4


def sel(cond, a, b):
    return np.where(cond[..., None], a, b)


def preview_up(wrap):
    """Во сколько раз считать превью: при detail > 1 узор мельче пикселя спрайта (в игре мир рисуется примерно ×3)."""
    return 3 if wrap is not None and wrap.get("detail", 1.0) > 1.0 else 1


def upscale(arr, up):
    return arr if up == 1 else np.repeat(np.repeat(arr, up, 0), up, 1)


def wrap_shader(rgba, wrap, time=0.0, up=1):
    """rgba: float32 HxWx4 в [0,1]. Возвращает перекрашенный HxWx4 (в up раз больше)."""
    src = rgba
    rgba = upscale(rgba, up)
    h, w = rgba.shape[:2]
    rgb = rgba[..., :3]
    # texel = UV / TEXTURE_PIXEL_SIZE; uv2 = UV2 (локальные координаты кадра)
    ty, tx = (np.mgrid[0:h, 0:w].astype(np.float64) + 0.5) / up
    uvx = tx / (w / up)
    uvy = ty / (h / up)
    det = max(wrap.get("detail", 1.0), 0.25)
    scl = max(wrap.get("scale", 1.0), 0.05)
    px = np.floor(tx * det) / det / scl
    py = np.floor(ty * det) / det / scl

    primary, secondary, tertiary = wrap["primary"], wrap["secondary"], wrap["tertiary"]
    pattern = wrap["pattern"]

    lum = rgb @ LUMA
    l = np.clip((lum - 0.06) * 1.55 * wrap.get("brightness", 1.0), 0.0, 1.0)
    # glow: доля "светящегося" цвета, который почти не зависит от яркости спрайта
    glow = np.zeros_like(lum)
    stone = np.zeros_like(lum)  # сетка «камня» на тёмных деталях (магма)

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
    elif pattern == 6:  # цифровой камуфляж
        qx, qy = np.floor(px / 2.0), np.floor(py / 2.0)
        n = hash2(qx, qy) * 0.45 + vnoise(qx / 2.5, qy / 2.5) * 0.55
        c = sel(n < 0.42, secondary, sel(n < 0.66, primary, tertiary))
    elif pattern == 7:  # волны / зебра
        sw = np.sin(py * 1.1 + px * 0.45 + vnoise(px / 4.0, py / 4.0) * 5.0)
        c = sel(sw > 0.25, secondary, primary)
    elif pattern == 8:  # пламя
        n = vnoise(px / 3.0 - time * 2.0, py / 2.5 + time * 1.5)
        f = (1.0 - uvx) * 1.3 + (n - 0.5) * 0.9 - 0.15
        c = sel(f > 0.72, tertiary, sel(f > 0.45, primary, secondary))
        glow = np.where(f > 0.72, 0.6, np.where(f > 0.45, 0.35, 0.0))
    elif pattern == 9:  # мрамор
        v = np.abs(np.sin(px * 0.35 + py * 0.15 + fbm(px / 5.0, py / 5.0) * 6.0))
        v2 = np.abs(np.sin(py * 0.5 - px * 0.1 + fbm(px / 4.0 + 9.0, py / 4.0) * 4.0))
        c = sel(v < 0.16, secondary, sel(v < 0.3, mix(primary, secondary, 0.35), sel(v2 < 0.1, tertiary, primary)))
    elif pattern == 10:  # леопард
        cx, cy = np.floor(px / 5.0), np.floor(py / 5.0)
        ox = hash2(cx, cy) * 2.0 + 1.5
        oy = hash2(cx + 7.3, cy + 1.7) * 2.0 + 1.5
        d = np.hypot(px - cx * 5.0 - ox, py - cy * 5.0 - oy) + (vnoise(px / 2.0, py / 2.0) - 0.5) * 0.8
        c = sel(d < 1.0, tertiary, sel(d < 1.9, secondary, primary))
    elif pattern == 11:  # брызги
        n1 = vnoise(px / 2.5, py / 2.5)
        n2 = vnoise(px / 2.0 + 40.0, py / 2.0 + 13.0)
        speck = hash2(px + 0.5, py + 0.5) > 0.94
        c = sel((n1 > 0.7) | speck, secondary, sel(n2 > 0.72, tertiary, primary))
    elif pattern == 12:  # предупреждающие полосы
        c = sel(fract((px + py) / 6.0) < 0.5, primary, secondary)
    elif pattern == 13:  # дамасская сталь
        sd = fract(py * 0.45 + px * 0.08 + fbm(px / 4.0, py / 4.0) * 2.5)
        t = smoothstep(0.35, 0.5, sd) * (1.0 - smoothstep(0.75, 0.9, sd))
        c = mix(primary, secondary, t[..., None])
    elif pattern == 14:  # галактика
        n = fbm(px / 5.0, py / 5.0)
        c = mix(primary, secondary, smoothstep(0.35, 0.75, n)[..., None])
        hs = hash2(px + 3.1, py + 7.7)
        tw = 0.5 + 0.5 * np.sin(time * 3.0 + hs * 40.0)
        c = sel(hs > 0.93, mix(c, tertiary, tw[..., None]), c)
        c = sel(hs > 0.985, np.ones(3), c)
        glow = np.where(hs > 0.93, 0.85 * np.maximum(tw, (hs > 0.985) * 1.0), 0.0)
    elif pattern == 15:  # микросхема
        cx, cy = np.floor(px / 4.0), np.floor(py / 4.0)
        fx, fy = np.mod(px, 4.0), np.mod(py, 4.0)
        hc = hash2(cx, cy)
        line = ((fy == 1.0) & (hc < 0.6)) | ((fx == 1.0) & (hc > 0.35))
        node = (fx == 1.0) & (fy == 1.0) & (hc > 0.75)
        pulse = fract(time * 0.5 - (px + py) / 24.0) < 0.15
        c = sel(line | node, sel(pulse | node, tertiary, secondary), primary)
        glow = np.where(line | node, np.where(pulse | node, 0.9, 0.55), 0.0)
    elif pattern == 16:  # шахматка
        c = sel(np.mod(np.floor(px / 3.0) + np.floor(py / 3.0), 2.0) < 0.5, primary, secondary)
    elif pattern == 17:  # лава
        n = fbm(px / 4.0 + time * 0.3, py / 4.0 - time * 0.5)
        v = np.abs(n - 0.5)
        c = sel(v < 0.05, tertiary, sel(v < 0.12, secondary, primary))
        glow = np.where(v < 0.05, 0.9, np.where(v < 0.12, 0.6, 0.0))
    elif pattern == 18:  # раскол: корпус разделён по диагонали, на стыке светящаяся линия
        t = uvx * 0.8 + uvy * 0.4
        c = sel(t < 0.62, primary, secondary)
        seam = np.abs(t - 0.62) < 0.03
        c = sel(seam, tertiary, c)
        glow = seam * 0.85
    elif pattern == 19:  # соты
        qx, qy = px / 3.5, py / 3.5
        ax, ay = np.mod(qx, 1.0) - 0.5, np.mod(qy, 1.732) - 0.866
        bx, by = np.mod(qx - 0.5, 1.0) - 0.5, np.mod(qy - 0.866, 1.732) - 0.866
        near = ax * ax + ay * ay < bx * bx + by * by
        gx, gy = np.where(near, ax, bx), np.where(near, ay, by)
        hd = np.maximum(np.abs(gx) * 0.5 + np.abs(gy) * 0.866, np.abs(gx))
        line = hd > 0.4
        cs = wrap.get("cell_shade", 0.0)
        cell = primary * (1.0 + (hash2(np.floor((qx - gx) * 2.0 + 0.5) + 3.7, np.floor((qy - gy) * 2.0 + 0.5) + 8.1) * 2.0 - 1.0)[..., None] * cs)
        c = sel(line, secondary, cell)
        glow = line * 0.75
    elif pattern == 20:  # разлом (ячейки Вороного с трещинами)
        qx, qy = px / 5.0, py / 5.0
        ix, iy = np.floor(qx), np.floor(qy)
        fx, fy = qx - ix, qy - iy
        d1 = np.full_like(qx, 9.0)
        d2 = np.full_like(qx, 9.0)
        hn = np.zeros_like(qx)
        for oy in (-1.0, 0.0, 1.0):
            for ox in (-1.0, 0.0, 1.0):
                cx, cy = ix + ox, iy + oy
                ptx = ox + hash2(cx, cy) * 0.8 + 0.1
                pty = oy + hash2(cx + 7.3, cy + 1.7) * 0.8 + 0.1
                d = np.hypot(fx - ptx, fy - pty)
                closer = d < d1
                d2 = np.where(closer, d1, np.minimum(d2, d))
                hn = np.where(closer, hash2(cx + 3.7, cy + 9.2), hn)
                d1 = np.where(closer, d, d1)
        crack = (d2 - d1) < 0.1
        c = sel(crack, secondary, mix(primary, tertiary, (hn * 0.6)[..., None]))
        glow = crack * 0.85
    elif pattern == 21:  # рёбра: вертикальные светящиеся полосы
        rib = np.mod(px, 5.0) < 1.0
        c = sel(rib, secondary, primary)
        glow = rib * 0.8
    elif pattern == 22:  # ромбы
        q, r = (px + py) / 4.0, (px - py) / 4.0
        line = (fract(q) < 0.13) | (fract(r) < 0.13)
        parity = np.mod(np.floor(q) + np.floor(r), 2.0) < 0.5
        c = sel(line, secondary, sel(parity, primary, tertiary))
        glow = line * 0.6
    elif pattern == 23:  # дым
        n = fbm(px / 6.0, py / 6.0)
        c = mix(mix(primary, secondary, smoothstep(0.35, 0.6, n)[..., None]), tertiary,
                smoothstep(0.65, 0.85, n)[..., None])
    elif pattern == 24:  # сканер: светящаяся полоса бежит вдоль оружия
        pos = fract(time * 0.35 + 0.45) * 1.6 - 0.3
        d = uvx - pos
        band = smoothstep(0.07, 0.0, np.abs(d))
        trail = np.where(d < 0.0, np.exp(d * 8.0) * 0.35, 0.0)
        m = np.maximum(band, trail)
        c = mix(primary, secondary, m[..., None])
        glow = band * 0.9 + trail * 0.5
    elif pattern == 25:  # пульс: корпус «дышит» цветом
        beat = (0.5 + 0.5 * np.sin(time * 3.0 + 1.2)) ** 3
        c = mix(primary, secondary, (beat * 0.7 * smoothstep(0.3, 0.7, l))[..., None])
        glow = beat * 0.6 * smoothstep(0.4, 0.8, l)
    elif pattern == 26:  # глитч: мерцающие обрывки строк
        tick = np.floor(time * 6.0)
        rowon = hash2(py, tick + 3.0) > 0.55
        segw = 2.0 + np.floor(hash2(py, 7.0) * 5.0)
        seg = np.floor((px + np.floor(hash2(py, tick) * 8.0)) / segw)
        h = hash2(seg + py * 13.0, tick)
        c = sel(rowon & (h > 0.8), secondary, sel(rowon & (h > 0.72), tertiary, primary))
        glow = (rowon & (h > 0.72)) * 0.85
    elif pattern == 27:  # чешуя
        row = np.floor(py / 3.0)
        fx = fract((px + np.mod(row, 2.0) * 2.0) / 4.0) - 0.5
        fy = fract(py / 3.0)
        d = np.hypot(fx, fy * 0.75)
        line = np.abs(d - 0.5) < 0.12
        inner = ~line & (d < 0.25) & (fy < 0.5)
        c = sel(line, secondary, sel(inner, tertiary, primary))
        glow = line * 0.5
    elif pattern == 28:  # шевроны
        t = px + np.abs(np.mod(py, 8.0) - 4.0)
        band = fract(t / 8.0) < 0.25
        c = sel(band, secondary, primary)
        glow = band * 0.6
    elif pattern == 29:  # цифровой дождь
        on = hash2(px, 7.0) > 0.5
        speed = 0.35 + hash2(px, 3.0) * 0.45
        yy = fract(hash2(px, 11.0) - py / 14.0 + time * speed)
        head = on & (yy < 0.04)
        tail = on & ~head & (yy < 0.3)
        c = sel(head, tertiary, sel(tail, secondary, primary))
        glow = np.where(head, 0.95, np.where(tail, 0.8 * (1.0 - yy / 0.3), 0.0))
    elif pattern == 30:  # зигзаг
        zt = fract((py + np.abs(np.mod(px, 8.0) - 4.0)) / 6.0)
        c = sel(zt < 0.12, tertiary, sel(zt < 0.45, secondary, primary))
        glow = (zt < 0.12) * 0.6
    elif pattern == 31:  # рябь
        rd = np.hypot((uvx - 0.5) * 32.0, (uvy - 0.5) * 32.0)
        rr = fract(rd / 7.0 - time * 0.4)
        c = sel(rr < 0.18, tertiary, sel(rr < 0.4, secondary, primary))
        glow = np.where(rr < 0.18, 0.9, np.where(rr < 0.4, 0.4, 0.0))
    elif pattern == 32:  # шотландка
        tx, ty = np.mod(px, 10.0), np.mod(py, 10.0)
        th, tv = ty < 3.0, tx < 3.0
        thin = (tx == 6.0) | (ty == 6.0)
        c = sel((th & tv) | thin, tertiary, sel(th | tv, secondary, primary))
    elif pattern == 33:  # искры
        c = mix(primary, secondary, smoothstep(0.4, 0.7, vnoise(px / 5.0, py / 5.0))[..., None])
        scx, scy = np.floor(px / 3.0), np.floor(py / 3.0)
        sh = hash2(scx + 5.3, scy + 1.1)
        tw = 0.5 + 0.5 * np.sin(time * 4.0 + sh * 60.0)
        ox, oy = px - scx * 3.0, py - scy * 3.0
        core = (sh > 0.45) & (ox == 1.0) & (oy == 1.0) & (tw > 0.3)
        arm = (sh > 0.45) & (np.abs(ox - 1.0) + np.abs(oy - 1.0) == 1.0) & (tw > 0.85)
        c = sel(core | arm, tertiary, c)
        glow = np.where(core, 0.9, np.where(arm, 0.6, 0.0))
    elif pattern == 34:  # звездопад
        sa = px + py
        lane = np.floor(sa / 6.0)
        lh = hash2(lane, 19.0)
        on = (np.mod(sa, 6.0) == 0.0) & (lh > 0.35)
        sp = fract((px - py) / 40.0 + time * (0.25 + lh * 0.3) + lh * 7.0)
        head = on & (sp < 0.04)
        tail = on & ~head & (sp < 0.3)
        c = sel(head, tertiary, sel(tail, secondary, primary))
        glow = np.where(head, 0.95, np.where(tail, 0.85 * (1.0 - sp / 0.3), 0.0))
        bh = hash2(px + 2.7, py + 8.1)
        btw = 0.5 + 0.5 * np.sin(time * 3.0 + bh * 50.0)
        bg = (bh > 0.965) & (glow < 0.1) & (btw > 0.5)
        c = sel(bg, tertiary, c)
        glow = np.where(bg, 0.55, glow)
    elif pattern == 35:  # гирлянда
        gy = np.mod(py, 10.0)
        sag = np.floor(3.0 + 2.0 * np.abs(np.sin(px * 0.3927)))
        wire = gy == sag
        bulb = (gy == sag + 1.0) & (np.mod(px, 4.0) == 2.0)
        gh = hash2(np.floor(px / 4.0), np.floor(py / 10.0))
        st = np.floor(time * 2.0 + gh * 4.0)
        hue = fract(gh + st * 0.25)
        bc = hsv2rgb(hue, 0.85, 1.0)
        c = sel(bulb, bc, sel(wire, secondary, primary))
        glow = bulb * 0.95
    elif pattern == 36:  # космос
        c = mix(primary, secondary, smoothstep(0.35, 0.75, fbm(px / 5.0 + time * 0.05, py / 5.0))[..., None])
        cx, cy = (uvx - 0.5) * 32.0, (uvy - 0.5) * 32.0
        ca = (np.arctan2(cy, cx) / 6.2831853 + 0.5) * 8.0 + time * 0.15
        ray = fract(ca) < 0.3
        fade = np.clip(1.2 - np.hypot(cx, cy) / 24.0, 0.5, 1.0)
        rc = hsv2rgb(fract(np.floor(ca) / 8.0 + time * 0.05), 0.8, 1.0)
        c = sel(ray, mix(c, rc, fade[..., None]), c)
        glow = np.where(ray, 0.85 * fade, 0.0)
        ch = hash2(px + 4.1, py + 9.3)
        star = (ch > 0.93) & (0.5 + 0.5 * np.sin(time * 3.5 + ch * 70.0) > 0.35)
        c = sel(star, tertiary, c)
        glow = np.where(star, 0.9, glow)
    elif pattern == 37:  # чёрная дыра
        bx, by = (uvx - 0.5) * 32.0 / scl, (uvy - 0.5) * 32.0 / scl
        br = np.hypot(bx, by)
        barm = fract((np.arctan2(by, bx) / 6.2831853) * 3.0 + np.log(br + 1.0) * 1.3 - time * 0.35) < 0.28
        c = sel(barm, secondary, primary)
        glow = np.where(barm, 0.6 * np.clip(1.0 - br / 20.0, 0.2, 1.0), 0.0)
        core, ring = br < 3.0, (br >= 3.0) & (br < 4.5)
        star = ~core & ~ring & (hash2(px + 6.1, py + 2.3) > 0.96) & (0.5 + 0.5 * np.sin(time * 3.0 + br) > 0.4)
        c = sel(core, np.zeros(3), sel(ring | star, tertiary, c))
        glow = np.where(core, 0.0, np.where(ring, 0.9, np.where(star, 0.7, glow)))
    elif pattern == 38:  # конфетти
        fh = hash2(np.floor(px / 2.0), 3.7)
        fy = py - np.floor(time * (3.0 + fh * 3.0) + fh * 20.0)
        fp = hash2(np.floor(px / 2.0) + 1.3, np.floor(fy / 3.0) + 7.9)
        piece = (fp > 0.42) & (np.mod(fy, 3.0) < 2.0)
        c = sel(piece, hsv2rgb(fract(fp * 7.0), 0.75, 1.0), primary)
        glow = piece * 0.55
    elif pattern == 39:  # иней
        fd = np.minimum(np.minimum(uvx, 1.0 - uvx), np.minimum(uvy, 1.0 - uvy))
        fn = fbm(px / 3.0 + 2.7, py / 3.0 + 8.1)
        grow = 0.18 + 0.14 * np.sin(time * 0.6)
        frost = grow - fd + (fn - 0.5) * 0.25 > 0.0
        bright = fn >= 0.72
        c = sel(frost, sel(bright, tertiary, secondary), primary)
        glow = np.where(frost, 0.35 + 0.3 * bright, 0.0)
        fs = hash2(px + 8.3, py + 1.9)
        spark = (fs > 0.95) & (0.5 + 0.5 * np.sin(time * 4.0 + fs * 90.0) > 0.7)
        c = sel(spark, tertiary, c)
        glow = np.where(spark, 0.9, glow)
    elif pattern == 40:  # неон-сетка
        gx = np.mod(px + np.floor(time * 6.0), 6.0)
        gy = np.mod(py, 5.0)
        c = mix(primary, secondary * 0.6, np.clip(uvy * 1.4 - 0.2, 0.0, 1.0)[..., None])
        line_ = (gx < 1.0) | (gy < 1.0)
        lc = mix(secondary, tertiary, (0.5 + 0.5 * np.sin(time * 2.0 + px * 0.15))[..., None])
        c = sel(line_, lc, c)
        glow = line_ * 0.85
    elif pattern == 41:  # развёртка
        odd = np.mod(py, 2.0) < 1.0
        c = sel(odd, secondary, primary)
        glow = odd * 0.45
        band = np.mod(py - time * 10.0, 24.0) < 2.0
        noisy = hash2(np.floor(py / 2.0), np.floor(time * 8.0)) > 0.97
        c = sel(band | noisy, tertiary, c)
        glow = np.where(band, 0.9, np.where(noisy, 0.7, glow))
    elif pattern == 42:  # кубки
        # кубки вразброс: ячейка 8×8, часть пустая, каждый кубок сдвинут и повёрнут на случайный угол
        kx, ky = np.floor(px / 8.0), np.floor(py / 8.0)
        keep = hash2(kx + 2.1, ky + 5.7) > 0.15
        lx = np.mod(px, 8.0) - 4.0 - (hash2(kx + 4.4, ky + 1.3) - 0.5)
        ly = np.mod(py, 8.0) - 4.0 - (hash2(kx + 6.6, ky + 8.8) - 0.5)
        ang = hash2(kx + 9.1, ky + 3.4) * 6.2832
        cx = np.floor(np.cos(ang) * lx + np.sin(ang) * ly + 2.5)
        cy = np.floor(-np.sin(ang) * lx + np.cos(ang) * ly + 2.5)
        inside = keep & (cx >= 0) & (cx <= 4) & (cy >= 0) & (cy <= 4)
        shape = (cy <= 1) | np.where(cy == 3, cx == 2, (cx >= 1) & (cx <= 3))
        c = sel(inside & shape, secondary, primary)
    elif pattern == 43:  # крапинки
        c = mix(primary, primary * 0.82, vnoise(px / 3.0, py / 3.0)[..., None])
        sh = hash2(px + 2.9, py + 7.7)
        c = sel(sh > 0.95, tertiary, sel(sh > 0.8, secondary, c))
        glow = np.where(sh > 0.95, 0.6, np.where(sh > 0.8, 0.3, 0.0))
    elif pattern == 44:  # плитка
        tx, ty = np.mod(px, 4.0), np.mod(py, 4.0)
        cross = (tx < 1) & (ty < 1)
        seam = ((tx < 1) | (ty < 1)) & ~cross
        sc = mix(secondary, tertiary, (0.5 + 0.5 * np.sin(px * 0.18 + py * 0.09))[..., None])
        c = sel(cross, mix(primary, tertiary, 0.6), sel(seam, mix(primary, sc, 0.4), primary))
        glow = np.where(cross, 0.2, np.where(seam, 0.1, 0.0))
    elif pattern == 45:  # эквалайзер
        col = np.floor(px / 2.0)
        level = 0.25 + 0.75 * np.abs(np.sin(time * (1.5 + hash2(col, 1.3) * 2.0) + hash2(col, 8.1) * 6.28))
        lit = (np.mod(px, 2.0) < 1) & (np.mod(py, 2.0) < 1) & (1.0 - uvy < level)
        c = sel(lit, mix(tertiary, secondary, uvy[..., None]), primary)
        glow = lit * 0.85
    elif pattern == 46:  # настроечная таблица
        bars = np.array([[0.86, 0.86, 0.86], [0.9, 0.86, 0.1], [0.1, 0.84, 0.86], [0.1, 0.8, 0.2],
                         [0.86, 0.1, 0.84], [0.86, 0.1, 0.1], [0.1, 0.12, 0.86]])
        c = bars[np.mod(np.floor(px / 3.0), 7.0).astype(int)] * (0.9 + 0.1 * hash2(px, py))[..., None]
        glow = np.full_like(lum, 0.6)
        # ствол и магазин — серый шум, как у сломанного телевизора
        static = (uvx > 0.7) | (uvy > 0.64)
        sn = hash2(px + np.floor(time * 12.0) * 3.1, py + np.floor(time * 12.0) * 1.7)
        c = sel(static, np.stack([0.12 + 0.55 * sn] * 3, -1), c)
        glow = np.where(static, 0.3, glow)
    elif pattern == 47:  # опал
        on = fbm(px / 4.0 + 3.1, py / 4.0 + 9.4)
        c = mix(secondary, tertiary, smoothstep(0.3, 0.7, fbm(px / 3.0 + 7.0, py / 3.0 + 1.0))[..., None])
        glow = 0.5 * smoothstep(0.5, 0.75, on)
        dark = on < 0.45
        c = sel(dark, primary, c)
        glow = np.where(dark, 0.0, glow)
    elif pattern == 48:  # пузыри
        brow = np.floor(py / 6.0)
        sx = px + np.mod(brow, 2.0) * 3.0
        bx, by = np.mod(sx, 6.0) - 2.5, np.mod(py, 6.0) - 2.5
        br = 2.0 + 0.6 * hash2(np.floor(sx / 6.0), brow)
        hl = np.hypot(bx + 0.9, by + 0.9) < 0.8
        rim = ~hl & (np.abs(np.hypot(bx, by) - br) < 0.7)
        c = sel(hl, tertiary, sel(rim, secondary, primary))
        glow = np.where(hl, 0.8, np.where(rim, 0.5, 0.0))
    elif pattern == 49:  # завихрения
        sw = fbm(px / 6.0 + 4.2, py / 6.0 + 1.7)
        sb = fract((px * 0.07 + py * 0.05 + sw * 3.0) * 1.5)
        l1, l2 = sb < 0.16, (sb > 0.5) & (sb < 0.62)
        c = sel(l1, secondary, sel(l2, tertiary, primary))
        glow = (l1 | l2) * 0.7
    elif pattern == 50:  # психоделия
        ph = fract(px * 0.03 + fbm(px / 5.0 + 2.0, py / 5.0 + 6.0) * 1.2 + time * 0.03)
        vein = fract(ph * 9.0) < 0.12
        c = sel(vein, primary, hsv2rgb(fract(ph * 3.0), 0.9, 1.0))
        glow = np.where(vein, 0.0, 0.6)
    elif pattern == 51:  # грани
        fx, fy = np.floor(px / 4.0), np.floor(py / 4.0)
        ffx, ffy = fract(px / 4.0), fract(py / 4.0)
        tri = np.where(hash2(fx + 5.5, fy + 2.2) > 0.5, ffx > ffy, ffx + ffy > 1.0).astype(float)
        fs = hash2(fx * 2.0 + tri, fy * 2.0 + tri * 3.0)
        # тёмные грани отдельно, цветные — от второго цвета к третьему
        dark = fs < 0.38
        c = sel(dark, primary, mix(secondary, tertiary, smoothstep(0.38, 1.0, fs)[..., None]))
        glow = np.where(dark, 0.0, np.where(fs > 0.9, 0.8, 0.5))
    elif pattern == 52:  # сетка
        c = sel(np.mod(px + py, 2.0) < 1.0, secondary, primary)
    elif pattern == 53:  # полутон: розовая основа в мелкую шашку, чёрные зоны, где точки основы тают к чёрному
        z = smoothstep(0.45, 0.7, fbm(px / 10.0 + 2.3, py / 10.0 + 8.1))
        base = mix(secondary, tertiary, smoothstep(0.38, 0.78, uvy + (vnoise(px / 5.0, py / 5.0) - 0.5) * 0.4)[..., None])
        base = mix(base, np.array([0.45, 0.25, 0.95]), (smoothstep(0.38, 0.12, uvy) * 0.6)[..., None])
        chk = np.mod(np.floor(px) + np.floor(py), 2.0) < 1.0
        base = sel(chk & (z < 0.1), base * 1.15, base)
        hd = np.hypot(np.mod(px, 3.0) - 1.0, np.mod(py, 3.0) - 1.0)
        dot = hd < (1.0 - z) * 1.7
        c = sel(dot, base, primary)
        glow = np.where(dot, 0.8, 0.0)
    elif pattern == 54:  # чернила
        ia = fbm(px / 3.0 + 6.1, py / 3.0 + 2.7)
        ib = vnoise(px / 7.0 + 31.0, py / 7.0 + 4.0)
        red = np.array([secondary[0], secondary[1] * 0.4, secondary[2] * 0.3]) * 0.75
        blot = ia > 0.5
        c = sel(blot, sel(ib < 0.4, secondary, sel(ib < 0.72, tertiary, red)), primary)
        glow = blot * 0.55
    elif pattern == 55:  # кристаллы
        kcx, kcy = np.floor(px / 3.0), np.floor(py / 3.0)
        kfx, kfy = fract(px / 3.0), fract(py / 3.0)
        ktri = np.where(hash2(kcx + 1.7, kcy + 9.3) > 0.5, kfx > kfy, kfx + kfy > 1.0).astype(float)
        ks = hash2(kcx * 2.0 + ktri * 5.0, kcy * 2.0 + ktri)
        c = mix(secondary, tertiary, smoothstep(0.25, 0.85, uvx + (ks - 0.5) * 0.25)[..., None]) * (0.8 + 0.35 * ks)[..., None]
        glow = np.full_like(lum, 0.45)
    elif pattern == 56:  # ретроволна
        rx, ry = np.floor(px), np.floor(py)
        gridside = uvx + (vnoise(px / 6.0, py / 6.0) - 0.5) * 0.3 > 0.55
        line = gridside & ((np.mod(rx, 4.0) < 1) | (np.mod(ry, 4.0) < 1))
        stripe = ~gridside & (uvy > 0.5) & (np.mod(ry, 3.0) < 1)
        sun = mix(secondary, tertiary, smoothstep(0.35, 0.7, uvy)[..., None])
        c = sel(gridside, sel(line, np.clip(primary * 3.5, 0, 1), primary), sel(stripe, primary, sun))
        glow = np.where(line, 0.7, np.where(~gridside & ~stripe, 0.5, 0.0))
    elif pattern == 57:  # ковролин
        # диагональные цветные полоски (/ или \\ в каждой ячейке) на тёмном фоне — складываются в зигзаги
        cx, cy = np.floor(px / 4.0), np.floor(py / 4.0)
        fx, fy = np.mod(px, 4.0), np.mod(py, 4.0)
        ch = hash2(cx + 3.3, cy + 1.1)
        horiz = hash2(cx + 7.7, cy + 9.9) > 0.5
        ffy, ffx = np.floor(fy), np.floor(fx)
        dg = np.where(horiz, ffx - ffy, ffx + ffy - 3.0)
        on = (ch > 0.15) & ((dg == 0.0) | (dg == 1.0))
        cpick = np.floor(hash2(cx + 8.8, cy + 4.4) * 5.0).astype(int)
        hues = np.array([0.15, 0.64, 0.33, 0.85, 0.55])[np.clip(cpick, 0, 4)]
        c = sel(on, hsv2rgb(hues, 0.8, 0.95), primary)
        glow = on * 0.5
    elif pattern == 58:  # кельтский узел
        nx, ny = np.mod(np.floor(px), 6.0), np.mod(np.floor(py), 6.0)
        nd = np.minimum(np.abs(nx - ny), np.abs(nx + ny - 5.0))
        c = sel(nd < 0.5, secondary, sel(nd < 1.5, tertiary, primary))
        glow = (nd < 0.5) * 0.6
    elif pattern == 59:  # огоньки
        # огоньки вразброс: ячейка 9×9, часть пустая, каждое пламя сдвинуто и повёрнуто на случайный угол
        fcx, fcy = np.floor(px / 9.0), np.floor(py / 9.0)
        flx = np.mod(px, 9.0) - 4.5 - hash2(fcx + 4.4, fcy + 1.3) + 0.5
        fly = np.mod(py, 9.0) - 4.5 - hash2(fcx + 6.6, fcy + 8.8) + 0.5
        fa = hash2(fcx + 9.1, fcy + 3.4) * 6.2832
        fx = np.floor(np.cos(fa) * flx + np.sin(fa) * fly + 3.5)
        fy = np.floor(-np.sin(fa) * flx + np.cos(fa) * fly + 4.5)
        rows = np.array([4, 76, 110, 126, 127, 127, 127, 62, 28])

        def flame_on(x, y):
            ok = (x >= 0) & (x <= 6) & (y >= 0) & (y <= 8)
            r = rows[np.clip(y, 0, 8).astype(int)]
            return ok & (np.mod(np.floor(r / np.exp2(np.clip(x, 0, 6))), 2.0) > 0.5)

        on = (hash2(fcx + 2.1, fcy + 5.7) > 0.08) & flame_on(fx, fy)
        rim = ~flame_on(fx - 1, fy) | ~flame_on(fx + 1, fy) | ~flame_on(fx, fy - 1) | ~flame_on(fx, fy + 1)
        core = ((fy > 3.5) & (fy < 7.5) & (fx > 2.5) & (fx < 3.5)) | ((fy > 4.5) & (fy < 6.5) & (fx > 1.5) & (fx < 4.5))
        fill = sel(core, mix(primary, secondary, 0.35), tertiary)
        c = sel(on, sel(rim, secondary, fill), primary)
        glow = np.where(on, np.where(rim, 0.3, 0.6), 0.0)
    elif pattern == 60:  # перфорация
        sx, sy = np.mod(np.floor(px), 3.0), np.mod(np.floor(py), 3.0)
        hole = (sx == 1) & (sy == 1)
        lip = (sy == 0) & (sx == 1)
        c = sel(hole, secondary, sel(lip, mix(primary, secondary, 0.4), primary))
    elif pattern == 61:  # звёзды
        qx, qy = np.floor(px), np.floor(py)
        tcx, tcy = np.floor(qx / 8.0), np.floor(qy / 8.0)
        th = hash2(tcx + 5.1, tcy + 2.6)
        cx0 = tcx * 8.0 + 2.0 + np.floor(hash2(tcx + 1.4, tcy + 7.2) * 4.0)
        cy0 = tcy * 8.0 + 2.0 + np.floor(hash2(tcx + 9.9, tcy + 3.3) * 4.0)
        dx, dy = np.abs(qx - cx0), np.abs(qy - cy0)
        tr = np.where(th > 0.5, 2.0, 1.0)
        star = ((dx < 0.5) & (dy <= tr)) | ((dy < 0.5) & (dx <= tr)) | ((th > 0.5) & (dx < 1.5) & (dy < 1.5) & (dx + dy < 1.5))
        star = star & (th > 0.15)
        spark = ~star & (hash2(qx + 4.4, qy + 0.7) > 0.97)
        c = sel(star, sel(dx + dy < 0.5, tertiary, secondary), sel(spark, tertiary, primary))
        glow = np.where(star, 0.4, np.where(spark, 0.5, 0.0))
    elif pattern == 67:  # пламя-языки: искривлённый шум, светлые и тёмные языки на ярком фоне, всё светится
        tt = time * 0.5
        wx = fbm(px / 7.0 + 1.3 + tt * 0.15, py / 7.0 + 8.1 + tt * 0.35)
        wy = fbm(px / 7.0 + 5.2 - tt * 0.1, py / 7.0 + 2.4 - tt * 0.3)
        qx, qy = px + (wx - 0.5) * 8.0, py + (wy - 0.5) * 8.0
        n1 = fbm(qx / 4.0, qy / 4.0)
        s = fract(n1 * 3.0 - tt * 0.4)
        light, dark = s < 0.22, (s > 0.5) & (s < 0.7)
        c = sel(light, tertiary, sel(dark, secondary, primary))
        glow = np.where(light, 1.0, np.where(dark, 0.7, 0.85)) * (0.9 + 0.1 * np.sin(tt * 6.0 + px * 0.3))
    elif pattern == 68:  # магма: швы светятся, ячейки от оранжевого края к тёмно-красной середине
        qx, qy = px / 4.0, py / 4.0
        ix, iy = np.floor(qx), np.floor(qy)
        fx, fy = qx - ix, qy - iy
        d1 = np.full_like(qx, 9.0)
        d2 = np.full_like(qx, 9.0)
        hn = np.zeros_like(qx)
        for oy in (-1.0, 0.0, 1.0):
            for ox in (-1.0, 0.0, 1.0):
                cx, cy = ix + ox, iy + oy
                ptx = ox + hash2(cx, cy) * 0.8 + 0.1
                pty = oy + hash2(cx + 7.3, cy + 1.7) * 0.8 + 0.1
                d = np.hypot(fx - ptx, fy - pty)
                closer = d < d1
                d2 = np.where(closer, d1, np.minimum(d2, d))
                hn = np.where(closer, hash2(cx + 3.7, cy + 9.2), hn)
                d1 = np.where(closer, d, d1)
        ed = d2 - d1
        # швы светятся жёлтым, ячейка от оранжевого края к тёмно-красной середине
        crack = 1.0 - smoothstep(0.02, 0.1, ed)
        body = mix(primary, secondary, (smoothstep(0.15, 0.5, ed) * (0.5 + 0.5 * hn))[..., None])
        c = mix(body, tertiary, crack[..., None])
        glow = 0.6 + 0.4 * crack
        stone = 1.0 - smoothstep(0.03, 0.08, ed)
    elif pattern == 66:  # разлом: рваные вытянутые разрывы с яркой кромкой и искрами
        qx, qy = np.floor(px), np.floor(py)
        rn = fbm(px / 10.0 + 4.1, py / 3.2 + 1.3) + (hash2(qx + 6.3, qy + 2.9) - 0.5) * 0.14
        inner, edge = rn > 0.6, (rn > 0.56) & (rn <= 0.6)
        spark = (rn > 0.5) & (rn <= 0.56) & (hash2(qx + 8.2, qy + 3.6) > 0.93)
        c = sel(inner, sel(hash2(qx + 1.9, qy + 7.4) > 0.9, tertiary, secondary), sel(edge, tertiary, sel(spark, secondary, primary)))
        glow = np.where(inner, 0.6, np.where(edge, 0.9, np.where(spark, 0.5, 0.0)))
    elif pattern == 65:  # осколки: ячейки Вороного, каждая разбита на 4 грани разных оттенков, между ними светящиеся трещины
        qx, qy = px / 4.0, py / 4.0
        ix, iy = np.floor(qx), np.floor(qy)
        fx, fy = qx - ix, qy - iy
        d1 = np.full_like(qx, 9.0)
        d2 = np.full_like(qx, 9.0)
        ncx, ncy, ndx, ndy = (np.zeros_like(qx) for _ in range(4))
        for oy in (-1.0, 0.0, 1.0):
            for ox in (-1.0, 0.0, 1.0):
                cx, cy = ix + ox, iy + oy
                ptx = ox + hash2(cx, cy) * 0.8 + 0.1
                pty = oy + hash2(cx + 7.3, cy + 1.7) * 0.8 + 0.1
                d = np.hypot(fx - ptx, fy - pty)
                closer = d < d1
                d2 = np.where(closer, d1, np.minimum(d2, d))
                ncx, ncy = np.where(closer, cx, ncx), np.where(closer, cy, ncy)
                ndx, ndy = np.where(closer, fx - ptx, ndx), np.where(closer, fy - pty, ndy)
                d1 = np.where(closer, d, d1)
        side = (ndx > 0).astype(float) + (ndy > 0) * 2.0
        shade = hash2(ncx + side * 1.3 + 3.7, ncy + side * 2.9 + 9.2)
        crack = (d2 - d1) < 0.1
        c = sel(crack, secondary, mix(primary, tertiary, shade[..., None]))
        glow = np.where(crack, 0.85, 0.35)
    elif pattern == 64:  # перелив: два цвета волной перетекают вдоль оружия, зерно и мерцающие искры
        wv = 0.5 + 0.5 * np.sin((uvx * 1.3 - uvy * 0.9) * 6.2832 - time * 1.2)
        c = mix(primary, secondary, smoothstep(0.15, 0.85, wv)[..., None]) * (0.9 + 0.2 * hash2(px + 4.1, py + 8.3))[..., None]
        sh = hash2(px + 1.7, py + 6.6)
        tw = 0.5 + 0.5 * np.sin(time * 3.0 + sh * 40.0)
        spark = (sh > 0.9) & (tw > 0.6)
        c = sel(spark, tertiary, c)
        glow = np.where(spark, 0.85, 0.4)
    elif pattern == 63:  # панели: низ и приклад залиты, верх тёмный с полосками
        fill = (uvy > 0.56) | (uvx < 0.2)
        fh = hash2(px + 2.2, py + 7.7)
        fc = secondary * (0.88 + 0.24 * fh)[..., None]
        fc = sel(fh > 0.93, np.clip(secondary * 1.4, 0.0, 1.0), fc)
        stripe = ~fill & (np.mod(np.floor(py), 4.0) == 1.0) & (hash2(np.floor(px / 5.0) + 1.9, np.floor(py / 4.0) + 3.3) > 0.4)
        c = sel(fill, fc, sel(stripe, tertiary, primary))
        glow = np.where(fill, 0.35, np.where(stripe, 0.5, 0.0))
    elif pattern == 62:  # руда
        on = fbm(px / 3.0 + 2.7, py / 3.0 + 5.3) * 0.7 + vnoise(px / 1.5 + 9.1, py / 1.5 + 1.4) * 0.3
        c = mix(primary, secondary, smoothstep(0.32, 0.6, on)[..., None])
        glow = 0.25 * smoothstep(0.45, 0.7, on)
        hi = on > 0.66
        c = sel(hi, tertiary, c)
        glow = np.where(hi, 0.45, glow)
    else:
        c = np.broadcast_to(primary, rgb.shape)

    if wrap.get("fade") is not None:
        # корпус плавно уходит в цвет fade к стволу; светящиеся детали — на долю fade_details
        fd = wrap.get("fade_details", 1.0)
        g = np.broadcast_to(glow, lum.shape)
        ft = smoothstep(0.3, 0.65, uvy) if wrap.get("fade_axis") == "Down" else smoothstep(0.3, 0.8, uvx)
        f = ft * np.where(g < 0.05, 1.0, fd)
        c = mix(np.broadcast_to(c, rgb.shape), wrap["fade"], f[..., None])
        glow = g * (1.0 - ft * fd)

    if wrap.get("parts") is not None:
        # детали другого цвета: ствол (правый край), рукоять и магазин (низ), тонкие полоски на корпусе
        areas = wrap.get("parts_areas") or ["Barrel", "Grip", "Stripes"]
        part = np.zeros_like(lum, dtype=bool)
        if "Barrel" in areas:
            part |= uvx > 0.72
        if "Grip" in areas:
            part |= uvy > 0.6
        if "Stripes" in areas:
            part |= (np.mod(np.floor(ty), 6.0) < 1.0) & (uvx > 0.25) & (uvx <= 0.72)
        if "Butt" in areas:
            part |= uvx < 0.07
        if "Dark" in areas:
            # тёмные детали самого спрайта (цевьё, рукоять, магазин), кроме чёрного контура силуэта
            part |= (lum < wrap.get("parts_threshold", 0.22)) & (lum > 0.015)
        grain = 0.75 + 0.5 * hash2(np.floor(px / 2.0) + 5.3, np.floor(py / 2.0) + 2.9)
        p1 = wrap["parts"]
        p2 = wrap.get("parts2") if wrap.get("parts2") is not None else p1
        p3 = wrap.get("parts3") if wrap.get("parts3") is not None else p2
        pt = np.mod(uvx * 1.2 + uvy * 0.8, 1.0)[..., None] * 3.0
        pc = np.where(pt < 1, mix(p1, p2, pt), np.where(pt < 2, mix(p2, p3, pt - 1), mix(p3, p1, pt - 2)))
        pcol = mix(pc * grain[..., None], np.array([0.3, 0.28, 0.27]), (stone * 0.7)[..., None])
        c = sel(part, pcol, np.broadcast_to(c, rgb.shape))
        glow = np.where(part, 0.3, glow)
        dark_part = part if "Dark" in areas else np.zeros_like(part)

    # overlay: сохраняет объём исходного спрайта
    lo = 2.0 * l[..., None] * c
    hi = 1.0 - 2.0 * (1.0 - l[..., None]) * (1.0 - c)
    res = np.where((l < 0.5)[..., None], lo, hi)

    if wrap["metallic"]:
        spec = (l ** 3.0) * 0.75
        res = res * (0.75 + 0.35 * l[..., None]) + spec[..., None] * mix(np.ones(3), c, 0.35)

    res = mix(res, c * (0.6 + 0.55 * l[..., None]), wrap.get("flatten", 0.0))
    res = mix(res, c * (0.75 + 0.45 * l[..., None]), glow[..., None])

    edge = np.zeros_like(lum)
    if wrap.get("trim") is not None and wrap["strength"] > 0:
        # кант: пиксели заметно ярче непрозрачных соседей
        a = src[..., 3]
        lw = (src[..., :3] @ LUMA) * a
        pad_l = np.pad(lw, 1)
        pad_a = np.pad(a, 1)
        nsum = pad_l[1:-1, 2:] + pad_l[1:-1, :-2] + pad_l[2:, 1:-1] + pad_l[:-2, 1:-1]
        ncnt = pad_a[1:-1, 2:] + pad_a[1:-1, :-2] + pad_a[2:, 1:-1] + pad_a[:-2, 1:-1]
        edge = upscale(smoothstep(0.1, 0.2, (src[..., :3] @ LUMA) - nsum / np.maximum(ncnt, 1.0)), up) * smoothstep(0.45, 0.65, l)
        glow_trim = np.clip(wrap["trim"] * (0.85 + 0.4 * l[..., None]) + np.maximum(l - 0.85, 0.0)[..., None], 0.0, 1.0)
        res = mix(res, glow_trim, (edge * 0.9)[..., None])

    # контур (очень тёмные пиксели) не трогаем
    k = smoothstep(0.05, 0.13, lum) * wrap["strength"]
    if wrap.get("parts") is not None:
        # тёмные детали красятся целиком, ровным цветом, даже почти чёрные пиксели
        k = np.where(dark_part, wrap["strength"], k)
        res = np.where(dark_part[..., None], c * (0.7 + 0.6 * l[..., None]), res)
    out = mix(rgb, np.clip(res, 0.0, 1.0), k[..., None])

    remap = wrap.get("remap") or {}
    if remap:
        # замена цветов: серые, белые и цветные (по оттенку) пиксели исходного спрайта
        rmx, rmn = rgb.max(-1), rgb.min(-1)
        d = rmx - rmn
        rsat = d / np.maximum(rmx, 0.001)
        r, g, b = rgb[..., 0], rgb[..., 1], rgb[..., 2]
        dd = np.maximum(d, 1e-9)
        hue = np.where(d < 0.0001, 0.0,
                       np.where(rmx == r, fract((g - b) / dd / 6.0),
                                np.where(rmx == g, ((b - r) / dd + 2.0) / 6.0, ((r - g) / dd + 4.0) / 6.0)))
        visible = smoothstep(0.08, 0.14, rmx)
        neutral = 1.0 - smoothstep(0.15, 0.28, rsat)
        white = neutral * smoothstep(0.62, 0.78, rmx)
        gray = neutral * visible * (1.0 - white)
        chroma = smoothstep(0.25, 0.4, rsat) * visible

        def hue_w(center, width):
            dh = np.abs(fract(hue - center + 0.5) - 0.5)
            return 1.0 - smoothstep(width, width + 0.04, dh)

        weights = {"Gray": gray, "White": white, "Red": chroma * hue_w(0.0, 0.05),
                   "Yellow": chroma * hue_w(0.14, 0.05), "Green": chroma * hue_w(0.33, 0.12),
                   "Blue": chroma * hue_w(0.6, 0.12)}
        for src in ("Gray", "White", "Red", "Yellow", "Green", "Blue"):
            if src in remap:
                shade = np.clip(remap[src] * (0.35 + 1.1 * rmx[..., None]) + (0.3 * rmx * rmx)[..., None], 0.0, 1.0)
                out = mix(out, shade, weights[src][..., None])

    if wrap.get("accent") is not None:
        # диоды и стекло: яркие насыщенные пиксели получают свой цвет
        mx = rgb.max(-1)
        mn = rgb.min(-1)
        sat = (mx - mn) / np.maximum(mx, 0.001)
        dmask = smoothstep(0.5, 0.65, sat) * smoothstep(0.25, 0.35, mx)
        diode = np.clip(wrap["accent"] * mx[..., None] * 1.35 + mn[..., None] * 0.9, 0.0, 1.0)
        out = mix(out, diode, dmask[..., None])
    if wrap.get("palette_body") is not None:
        out = palette_quantize(rgb, lum, c, glow, edge, wrap, out)
    return np.concatenate([out, rgba[..., 3:] * wrap.get("alpha", 1.0)], -1)


def step3(v, a, b, c):
    return (v >= a).astype(int) + (v >= b) + (v >= c)


def palette_quantize(rgb, lum, c, glow, edge, wrap, out):
    """Палитровый режим (стиль АнКо): каждый пиксель — ровно один из 8 цветов палитры."""
    body_pal, acc_pal = np.array(wrap["palette_body"]), np.array(wrap["palette_accent"])
    pmx, pmn = rgb.max(-1), rgb.min(-1)
    d = pmx - pmn
    psat = d / np.maximum(pmx, 0.001)
    r, g, b = rgb[..., 0], rgb[..., 1], rgb[..., 2]
    dd = np.maximum(d, 1e-9)
    hue = np.where(d < 0.0001, 0.0,
                   np.where(pmx == r, fract((g - b) / dd / 6.0),
                            np.where(pmx == g, ((b - r) / dd + 2.0) / 6.0, ((r - g) / dd + 4.0) / 6.0)))
    lens = (psat < 0.2) & (lum > 0.8) & (b > r)
    green = (psat > 0.35) & (hue > 0.18) & (hue < 0.5)
    red_hue = (psat > 0.35) & ((hue < 0.06) | (hue > 0.94))
    visible = pmx >= 0.075
    c = np.broadcast_to(c, rgb.shape)
    res = out.copy()

    diode = visible & (green | lens)
    res[diode] = acc_pal[step3(lum, 0.42, 0.53, 0.75)][diode]
    rdiode = visible & ~diode & red_hue & (pmx >= 0.66)
    res[rdiode] = acc_pal[np.where(pmx < 0.8, 2, 3)][rdiode]
    if wrap["strength"] > 0:
        bodym = visible & ~diode & ~rdiode
        idx = np.where(red_hue, step3(pmx, 0.3, 0.47, 0.62), step3(lum, 0.135, 0.24, 0.375))
        spread = np.linalg.norm(wrap["secondary"] - wrap["primary"])
        red = (spread > 0.05) & (np.linalg.norm(c - wrap["primary"], axis=-1) > 0.5 * spread)
        # Узор не трогает самые тёмные тона: тени и объём основы (классики) остаются как есть.
        red = red & (idx >= 1)
        glow = np.broadcast_to(glow, lum.shape)
        circuit = wrap["pattern"] == 15  # Сеть: дорожки тёмные, импульс яркий
        idx = np.where(red & (glow > 0.8), 3,
                       np.where(red & circuit, 0, np.where(red & (glow > 0.5), np.minimum(idx + 1, 2), idx)))
        e = edge > 0.5
        red = red | e
        idx = np.where(e, np.maximum(idx, 2), idx)
        col = np.where(red[..., None], acc_pal[idx], body_pal[idx])
        res[bodym] = col[bodym]
    return res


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
    raw = {p["id"]: p for p in data if p.get("type") == "weaponWrap"}

    def resolve(p):
        # Наследование как в движке: сначала поля родителя, потом свои поверх.
        parents = p.get("parent")
        if not parents:
            return p
        merged = {}
        for par in ([parents] if isinstance(parents, str) else parents):
            merged.update(resolve(raw[par]))
        merged.update({k: v for k, v in p.items() if k != "parent"})
        return merged

    wraps = []
    for p in data:
        if p.get("type") != "weaponWrap" or p.get("abstract"):
            continue
        p = resolve(p)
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
            "brightness": float(p.get("brightness", 1.0)),
            "accent": hex_color(p["accent"]) if "accent" in p else None,
            "anco": "accent" in p,
            "style": p["id"].startswith("AnCoStyle"),
            "pixel": p["id"].startswith("Pixel"),
            "trim": hex_color(p["trim"]) if "trim" in p else None,
            "parts": hex_color(p["parts"]) if "parts" in p else None,
            "parts2": hex_color(p["parts2"]) if "parts2" in p else None,
            "parts3": hex_color(p["parts3"]) if "parts3" in p else None,
            "parts_areas": p.get("partsAreas"),
            "parts_threshold": float(p.get("partsThreshold", 0.22)),
            "fade": hex_color(p["fade"]) if "fade" in p else None,
            "fade_details": float(p.get("fadeDetails", 1.0)),
            "fade_axis": p.get("fadeAxis", "Right"),
            "cell_shade": float(p.get("cellShade", 0.0)),
            "remap": {k: hex_color(v) for k, v in (p.get("remap") or {}).items()},
            "recolor": bool(p.get("remap")) and not p["id"].startswith("AnCoStyle"),
            "palette_body": [hex_color(x) for x in p["paletteBody"]] if "paletteBody" in p else None,
            "palette_accent": [hex_color(x) for x in p["paletteAccent"]] if "paletteAccent" in p else None,
            "sprites": dict(p.get("sprites") or {}),
            "transform": p.get("transformSprite"),
            "transform_state": p.get("transformState", "icon"),
            "rainbow": bool(p.get("rainbowTrail")),
            "music": bool(p.get("wieldMusic")),
            "shot_sound": bool(p.get("shotSound")),
            "alpha": float(p.get("alpha", 1.0)),
            "scale": float(p.get("patternScale", 1.0)),
            "detail": float(p.get("detail", 1.0)),
            "flatten": float(p.get("flatten", 0.0)),
            "trail_colors": bool(p.get("trailColors")),
            "special_every": int(p.get("specialEvery", 0)),
            "hit_glitch": bool(p.get("hitGlitch")),
            "ghost": bool(p.get("ghostTrail")),
            "wield_effect": bool(p.get("wieldEffect")),
            "trophy": [(t["kills"], t["wrap"]) for t in p.get("trophyTiers") or []],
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


def skin_state(gun, wrap, state):
    """Рисованный скин обёртки для этого оружия и состояния (как на клиенте), иначе None."""
    if wrap is None or len(gun) < 5 or not wrap.get("sprites"):
        return None
    path = wrap["sprites"].get(gun[4])
    if not path:
        return None
    rsi = TEX / path.lstrip("/").removeprefix("Textures/")
    if not (rsi / f"{state}.png").exists():
        return None
    return load_state(str(rsi.relative_to(TEX)), state)


def transform_frame(wrap, time):
    """Превращение: кадр анимации состояния из RSI обёртки (как на клиенте, по задержкам meta.json)."""
    rsi_path = TEX / wrap["transform"]
    meta = json.loads((rsi_path / "meta.json").read_text())
    sx, sy = meta["size"]["x"], meta["size"]["y"]
    st = next(x for x in meta["states"] if x["name"] == wrap["transform_state"])
    delays = (st.get("delays") or [[1.0]])[0]
    t = time % sum(delays)
    idx = 0
    while t >= delays[idx]:
        t -= delays[idx]
        idx += 1
    img = Image.open(rsi_path / f"{wrap['transform_state']}.png").convert("RGBA")
    cols = img.width // sx
    return img.crop(((idx % cols) * sx, (idx // cols) * sy, (idx % cols + 1) * sx, (idx // cols + 1) * sy))


def render_gun(gun, wrap, time=0.0, skins=True):
    rsi, base, mag = gun[1], gun[2], gun[3]
    if wrap is not None and wrap.get("transform"):
        return transform_frame(wrap, time)
    up = preview_up(wrap)
    custom = skin_state(gun, wrap, base) if skins else None
    if custom is not None:
        arr = upscale(custom, up)
    else:
        arr = load_state(rsi, base)
        arr = wrap_shader(arr, wrap, time, up) if wrap is not None else upscale(arr, up)
    img = to_img(arr)
    if mag:
        custom = skin_state(gun, wrap, mag) if skins else None
        m = load_state(rsi, mag)
        if custom is not None:
            m = upscale(custom, up)
        elif wrap is not None and wrap.get("palette_body") is not None:
            # палитровый режим: магазин и свечение красятся целиком
            m = wrap_shader(m, wrap, time, up)
        elif wrap is not None and (wrap.get("accent") is not None or wrap.get("remap")):
            # слой магазина/свечения: только диоды и заменяемые цвета (strength = 0, без канта)
            m = wrap_shader(m, dict(wrap, strength=0.0, trim=None), time, up)
        else:
            m = upscale(m, up)
        img.alpha_composite(to_img(m))
    return img


# ---------- сетка ----------

SCALE = 4
CELL = 32 * SCALE
LABEL_W = 370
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


def build_grid(wraps, guns=None):
    guns = guns or GUNS
    rows = [None] + wraps
    w = LABEL_W + CELL * len(guns) + 16
    h = HEAD_H + CELL * len(rows) + 16
    sheet = Image.new("RGBA", (w, h), BG)
    d = ImageDraw.Draw(sheet)
    f, fb, fs = font(18), font(18, True), font(13)

    for ci, gun in enumerate(guns):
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
        for ci, gun in enumerate(guns):
            img = render_gun(gun, wrap).resize((CELL, CELL), Image.NEAREST)
            sheet.alpha_composite(img, (LABEL_W + ci * CELL, y))
    return sheet


def build_animated_gif(wraps, out, guns=None):
    guns = guns or GUNS
    """GIF всех анимированных обёрток (голограмма, пламя, галактика, микросхема, лава)."""
    anim = [w for w in wraps if w["pattern"] in ANIMATED]
    if not anim:
        return
    frames = []
    for i in range(24):
        t = i / 24 * 4.0
        fr = Image.new("RGBA", (LABEL_W + CELL * len(guns), CELL * len(anim)), BG)
        d = ImageDraw.Draw(fr)
        for ri, wrap in enumerate(anim):
            y = ri * CELL
            d.rectangle((0, y, fr.width, y + CELL - 1), fill=BG_ALT if ri % 2 else BG)
            d.text((16, y + CELL // 2), wrap["label"], fill=FG, font=font(18), anchor="lm")
            for ci, gun in enumerate(guns):
                fr.alpha_composite(render_gun(gun, wrap, t).resize((CELL, CELL), Image.NEAREST),
                                   (LABEL_W + ci * CELL, y))
        frames.append(fr.convert("RGB"))
    frames[0].save(out, save_all=True, append_images=frames[1:], duration=90, loop=0)


def build_rolls(wraps, out, per_row=12):
    rsi = "_Horizon/Objects/Tools/weapon_wrap.rsi"
    if not (TEX / rsi).exists():
        return
    s = 32 * 4
    rows = (len(wraps) + per_row - 1) // per_row
    sheet = Image.new("RGBA", (s * per_row, (s + 30) * rows), BG)
    d = ImageDraw.Draw(sheet)
    for i, wrap in enumerate(wraps):
        x, y = (i % per_row) * s, (i // per_row) * (s + 30)
        up = preview_up(wrap)
        img = to_img(upscale(load_state(rsi, "roll"), up))
        img.alpha_composite(to_img(wrap_shader(load_state(rsi, "film"), wrap, 0.0, up)))
        img.alpha_composite(to_img(upscale(load_state(rsi, "shine"), up)))
        sheet.alpha_composite(img.resize((s, s), Image.NEAREST), (x, y))
        d.text((x + s // 2, y + s + 10), wrap["label"], fill=FG, font=font(12), anchor="mm")
    sheet.save(out)


def compare_ref(wraps, ref_path, wrap_id, out):
    """Сравнение обёртки с ручным референсом (клетки 32x32 по GUNS, 4 в ряд): процент совпадения и картинка."""
    ref = np.asarray(Image.open(ref_path).convert("RGBA"), dtype=np.int64)
    wrap = next(w for w in wraps if w["id"] == wrap_id)
    rows = []
    for label, skins in (("со скинами", True), ("только шейдер", False)):
        total = same = 0
        cells = []
        for i, gun in enumerate(GUNS):
            cell = ref[(i // 4) * 32:(i // 4) * 32 + 32, (i % 4) * 32:(i % 4) * 32 + 32]
            img = np.asarray(render_gun(gun, wrap, skins=skins), dtype=np.int64)
            m = img[..., 3] > 0
            ok = (np.abs(img[..., :3] - cell[..., :3]).max(-1) <= 2) & m & (cell[..., 3] > 0)
            total += m.sum()
            same += ok.sum()
            cells.append(f"{gun[0]} {ok.sum() / max(m.sum(), 1):.0%}")
        print(f"{wrap_id} {label}: {same / max(total, 1):.1%} совпадения с референсом | " + ", ".join(cells))
        rows.append(skins)
    s = 4
    sheet = Image.new("RGBA", (32 * s * len(GUNS), 32 * s * 3 + 3 * 28), BG)
    d = ImageDraw.Draw(sheet)
    for r, (title, skins) in enumerate((("Референс", None), ("Обёртка (со скинами)", True), ("Только шейдер", False))):
        y = r * (32 * s + 28)
        d.text((8, y + 4), title, fill=FG, font=font(16, True))
        for i, gun in enumerate(GUNS):
            if skins is None:
                img = Image.fromarray(ref[(i // 4) * 32:(i // 4) * 32 + 32, (i % 4) * 32:(i % 4) * 32 + 32].astype(np.uint8), "RGBA")
            else:
                img = render_gun(gun, wrap, skins=skins)
            sheet.alpha_composite(img.resize((32 * s, 32 * s), Image.NEAREST), (i * 32 * s, y + 28))
    sheet.save(out)


def main():
    if "--compare-ref" in sys.argv:
        i = sys.argv.index("--compare-ref")
        compare_ref(load_wraps(), sys.argv[i + 1], sys.argv[i + 2], Path(sys.argv[i + 3]))
        return
    out = Path(sys.argv[1]) if len(sys.argv) > 1 and not sys.argv[1].startswith("--") else Path("weapon_wraps_preview.png")
    wraps = load_wraps()
    # Сетка разбита на части, чтобы картинки оставались читаемыми.
    anco = [w for w in wraps if w["anco"]]
    style = [w for w in wraps if w["style"]]
    recolor = [w for w in wraps if w["recolor"]]
    pixel = [w for w in wraps if w["pixel"]]
    rest = [w for w in wraps if not w["anco"] and not w["style"] and not w["recolor"] and not w["pixel"]]
    if pixel:
        build_grid(pixel).save(out.with_name(out.stem + "_pixel.png"))
        build_animated_gif(pixel, out.with_name(out.stem + "_pixel_animated.gif"))
    if recolor:
        build_grid(recolor).save(out.with_name(out.stem + "_recolor.png"))
        build_grid(recolor, GUNS_ANCO).save(out.with_name(out.stem + "_recolor_anco.png"))
    if style:
        build_grid(style).save(out.with_name(out.stem + "_anco_style.png"))
    classic = [w for w in rest if w["pattern"] <= 5]
    patterned = [w for w in rest if w["pattern"] > 5]
    build_grid(classic).save(out)
    if patterned:
        build_grid(patterned).save(out.with_name(out.stem + "_patterns.png"))
    if anco:
        build_grid(anco, GUNS_ANCO).save(out.with_name(out.stem + "_anco.png"))
        build_animated_gif(anco, out.with_name(out.stem + "_anco_animated.gif"), GUNS_ANCO)
    build_animated_gif(rest, out.with_name(out.stem + "_animated.gif"))
    build_rolls(wraps, out.with_name(out.stem + "_rolls.png"))
    print(f"saved {out}")


if __name__ == "__main__":
    main()
