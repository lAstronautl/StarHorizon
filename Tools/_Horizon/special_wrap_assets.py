#!/usr/bin/env python3
"""
_Horizon: генератор ассетов особых обёрток «Неон», «Адское пламя», «Ледяной», «Глитч-вирус»,
«Голограмма», «Призрак» и «Трофей».

Рисует снаряды, куски следа и голографический прицел (Textures/_Horizon/Effects/*.rsi) и синтезирует
мелодии и звуки выстрела (Audio/_Horizon/Weapons/<обёртка>/). Всё нарисовано и синтезировано с нуля.
Общие помощники — в cosmic_wrap_assets.py.
Запуск: python3 Tools/_Horizon/special_wrap_assets.py   (нужны numpy, Pillow и ffmpeg)
"""
import json
import math
import sys
from pathlib import Path

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
from cosmic_wrap_assets import (RATE, ROOT, TEX, Canvas, chiptune, note, noise, square, strip,  # noqa: E402
                                triangle, write_ogg, write_rsi)

FX = TEX / "_Horizon/Effects"
LICENSE = "CC-BY-SA-3.0"
DRAWN = "Drawn for StarHorizon (Tools/_Horizon/special_wrap_assets.py)."


def rgba(c, a=255):
    return (c[0], c[1], c[2], a)


def disc(c, cx, cy, r, color):
    for y in range(int(cy - r - 1), int(cy + r + 2)):
        for x in range(int(cx - r - 1), int(cx + r + 2)):
            if (x - cx) ** 2 + (y - cy) ** 2 <= r * r:
                c.px(x, y, color)


def soft_strip(colors_by_offset, alpha_scale=1.0, gaps=None):
    """Кусок следа: полоса по центру тайла, offset → цвет (offset 0 — середина, y = 16)."""
    c = Canvas()
    for off, col in colors_by_offset.items():
        for y in {16 + off, 15 - off}:
            for x in range(32):
                if gaps and gaps(x, y):
                    continue
                c.px(x, y, (col[0], col[1], col[2], int(col[3] * alpha_scale)))
    return c.image()


# ---------- Неон ----------

PINK, CYAN, PURPLE = (255, 60, 200), (40, 240, 255), (150, 70, 255)


def draw_neon_bolt(frame):
    """Неоновый ромб: розовая рамка, голубое ядро, ядро пульсирует."""
    c = Canvas()
    for d in range(6):
        for x, y in [(16 + d, 10 + d), (16 - d, 10 + d), (16 + d, 21 - d), (16 - d, 21 - d)]:
            c.px(x, y, rgba(PINK))
    core = 3 if frame % 2 == 0 else 2
    for y in range(16 - core, 16 + core):
        w = core - abs(y - 15.5) + 0.5
        for x in range(int(16 - w), int(16 + w)):
            c.px(x, y, rgba(CYAN))
    c.px(16, 15, (255, 255, 255, 255))
    return c.image()


def draw_neon_sun():
    """Особый выстрел «Неона»: полосатое закатное солнце синтвейва."""
    c = Canvas()
    for y in range(6, 27):
        for x in range(5, 27):
            if (x - 15.5) ** 2 + (y - 16) ** 2 <= 10.5 ** 2:
                t = (y - 6) / 20
                if y > 15 and (y - 16) % 3 == 2:
                    continue  # горизонтальные прорези солнца
                col = (255, int(220 - 160 * t), int(60 + 140 * t))
                c.px(x, y, rgba(col))
    c.outline((60, 10, 80, 255))
    return c.image()


def draw_neon_trail():
    """След «Неона» белый: его тонируют цвета обёртки по кругу (розовый → голубой → фиолетовый)."""
    return soft_strip({0: (255, 255, 255, 255), 1: (255, 255, 255, 150), 2: (255, 255, 255, 60)})


# ---------- Адское пламя ----------

FIRE = [(110, 10, 0), (200, 40, 0), (255, 120, 10), (255, 210, 60), (255, 250, 200)]


def draw_fireball(frame):
    """Огненный шар: раскалённое ядро, языки пламени колышутся по кадрам."""
    c = Canvas()
    rng = np.random.default_rng(20 + frame)
    for y in range(32):
        for x in range(32):
            dx, dy = x - 15.5, y - 16.5
            ang = math.atan2(dy, dx)
            r = math.hypot(dx, dy)
            edge = 6.5 + 1.6 * math.sin(ang * 5 + frame * 2.1) + rng.random() * 0.8
            if r < edge:
                k = r / edge
                idx = 4 if k < 0.3 else 3 if k < 0.55 else 2 if k < 0.78 else 1
                c.px(x, y, rgba(FIRE[idx]))
    c.outline(rgba(FIRE[0]))
    return c.image()


def draw_fire_trail():
    """След пламени: огненная середина, по краям дым и искры."""
    c = Canvas()
    rng = np.random.default_rng(31)
    for x in range(32):
        for y in range(11, 21):
            off = abs(y - 15.5)
            if off < 1.6:
                c.px(x, y, rgba(FIRE[3]))
            elif off < 3:
                c.px(x, y, rgba(FIRE[2], 230))
            elif rng.random() < 0.55:
                g = int(rng.integers(40, 80))
                c.px(x, y, (g, g - 10, g - 15, 150))
    for _ in range(6):
        c.px(int(rng.integers(0, 32)), int(rng.integers(10, 22)), rgba(FIRE[4]))
    return c.image()


# ---------- Ледяной ----------

ICE = [(30, 80, 160), (90, 170, 240), (180, 230, 255), (250, 255, 255)]


def draw_snowflake(frame):
    """Снежинка из шести лучей с веточками, поворачивается по кадрам."""
    c = Canvas()
    base = frame * math.pi / 12
    for k in range(6):
        a = base + k * math.pi / 3
        for r in range(0, 9):
            x, y = 15.5 + math.cos(a) * r, 15.5 + math.sin(a) * r
            c.px(round(x), round(y), rgba(ICE[2] if r < 7 else ICE[3]))
        for side in (-1, 1):
            b = a + side * math.pi / 4
            for r in range(1, 4):
                x = 15.5 + math.cos(a) * 5 + math.cos(b) * r
                y = 15.5 + math.sin(a) * 5 + math.sin(b) * r
                c.px(round(x), round(y), rgba(ICE[1]))
    c.px(15, 15, rgba(ICE[3])); c.px(16, 16, rgba(ICE[3])); c.px(15, 16, rgba(ICE[3])); c.px(16, 15, rgba(ICE[3]))
    return c.image()


def draw_ice_trail():
    """Ледяной след: голубая полоса с кристалликами по краям."""
    c = Canvas()
    rng = np.random.default_rng(41)
    for x in range(32):
        c.px(x, 15, rgba(ICE[3])); c.px(x, 16, rgba(ICE[2]))
        c.px(x, 14, rgba(ICE[1], 150)); c.px(x, 17, rgba(ICE[1], 150))
    for _ in range(10):
        x, y = int(rng.integers(0, 32)), int(rng.choice([11, 12, 19, 20]))
        c.px(x, y, rgba(ICE[3])); c.px(x, y + (1 if y < 16 else -1), rgba(ICE[2], 200))
    return c.image()


# ---------- Глитч-вирус ----------

GLITCH = [(30, 255, 120), (255, 40, 200), (40, 200, 255), (240, 240, 240)]


def draw_glitch_bit(frame):
    """«Битый пиксель»: облачко квадратиков разных цветов, перемешивается каждый кадр."""
    c = Canvas()
    rng = np.random.default_rng(50 + frame)
    for _ in range(14):
        x, y = int(rng.integers(11, 20)), int(rng.integers(11, 20))
        col = rgba(GLITCH[int(rng.integers(0, 4))])
        c.rect(x, y, x + 1, y + 1, col)
    c.rect(14, 14, 17, 17, rgba(GLITCH[0]))
    c.rect(15, 15, 16, 16, (255, 255, 255, 255))
    c.outline((10, 20, 10, 255))
    return c.image()


def draw_glitch_trail():
    """След глитча: обрывки полосы со сдвигом и «битые» квадраты."""
    c = Canvas()
    rng = np.random.default_rng(61)
    x = 0
    while x < 32:
        w = int(rng.integers(3, 8))
        dy = int(rng.integers(-3, 4))
        col = rgba(GLITCH[int(rng.integers(0, 3))])
        if rng.random() < 0.8:
            c.rect(x, 15 + dy, min(31, x + w - 1), 16 + dy, col)
        x += w + int(rng.integers(0, 3))
    for _ in range(5):
        x, y = int(rng.integers(0, 31)), int(rng.integers(10, 21))
        c.rect(x, y, x + 1, y + 1, rgba(GLITCH[3]))
    return c.image()


# ---------- Голограмма ----------

HOLO = [(40, 140, 255), (90, 220, 255), (210, 250, 255)]


def draw_holo_bolt(frame):
    """Голографический заряд: полупрозрачный голубой ромб в строку развёртки."""
    c = Canvas()
    for y in range(9, 24):
        w = 6 - abs(y - 16) * 0.8
        for x in range(int(16 - w), int(16 + w) + 1):
            on = (y + frame) % 2 == 0
            col = HOLO[2] if abs(x - 16) + abs(y - 16) < 3 else HOLO[1] if on else HOLO[0]
            c.px(x, y, rgba(col, 255 if on else 150))
    return c.image()


def draw_holo_trail():
    """След голограммы: пунктир строк развёртки."""
    return soft_strip({0: (*HOLO[2], 230), 2: (*HOLO[1], 140), 4: (*HOLO[0], 80)},
                      gaps=lambda x, y: (x // 2) % 3 == 2)


def draw_reticle(frame, frames=8):
    """Голографический прицел вокруг стрелка (64×64): кольцо с делениями и уголки, вращается."""
    size = 64
    a = np.zeros((size, size, 4), dtype=np.uint8)
    rot = frame * 2 * math.pi / frames / 4

    def put(x, y, col):
        if 0 <= x < size and 0 <= y < size:
            a[y, x] = col

    for i in range(360):
        t = math.radians(i)
        if (i + frame * 3) % 30 < 18:
            put(round(31.5 + math.cos(t) * 26), round(31.5 + math.sin(t) * 26), (*HOLO[1], 170))
    for k in range(12):
        t = rot + k * math.pi / 6
        for r in range(22, 25 if k % 3 else 20, -1 if k % 3 == 0 else 1):
            put(round(31.5 + math.cos(t) * r), round(31.5 + math.sin(t) * r), (*HOLO[2], 220))
    for k in range(4):
        t = -rot * 2 + k * math.pi / 2 + math.pi / 4
        for d in range(-4, 5):
            ang = t + d * 0.035
            put(round(31.5 + math.cos(ang) * 30), round(31.5 + math.sin(ang) * 30), (*HOLO[2], 230))
    return Image.fromarray(a, "RGBA")


# ---------- Призрак ----------

WISP = [(90, 110, 170), (160, 190, 240), (225, 240, 255)]


def draw_wisp(frame):
    """Блуждающий огонёк: бледное пламя с хвостиком, колышется."""
    c = Canvas()
    sway = [0, 1, 0, -1][frame]
    for y in range(8, 24):
        k = (y - 8) / 16
        w = 4.5 * math.sin(k * math.pi * 0.9 + 0.2)
        cx = 15.5 + sway * (1 - k)
        for x in range(32):
            d = abs(x - cx)
            if d <= w:
                col = WISP[2] if d < w * 0.4 and k > 0.45 else WISP[1]
                c.px(x, y, rgba(col, 230))
    c.outline((*WISP[0], 180))
    return c.image()


def draw_mist_trail():
    """След призрака: полупрозрачная дымка, края рваные."""
    c = Canvas()
    rng = np.random.default_rng(71)
    for x in range(32):
        top = 13 + int(rng.integers(-1, 2))
        bot = 18 + int(rng.integers(-1, 2))
        for y in range(top, bot + 1):
            core = abs(y - 15.5) < 1.5
            c.px(x, y, rgba(WISP[2] if core else WISP[1], 170 if core else 90))
    return c.image()


# ---------- Трофей ----------

GOLD = [(140, 80, 10), (220, 150, 30), (255, 210, 70), (255, 245, 190)]


def draw_trophy_coin(frame):
    """Золотая звезда-награда, блик бежит по кадрам."""
    c = Canvas()
    pts = []
    for k in range(10):
        r = 8 if k % 2 == 0 else 3.6
        t = -math.pi / 2 + k * math.pi / 5
        pts.append((15.5 + math.cos(t) * r, 16 + math.sin(t) * r))
    for y in range(32):
        for x in range(32):
            if point_in_poly(x, y, pts):
                c.px(x, y, rgba(GOLD[2] if y < 17 else GOLD[1]))
    for i in range(3):
        c.px(12 + frame + i, 12 + i, rgba(GOLD[3]))
    c.outline(rgba(GOLD[0]))
    return c.image()


def point_in_poly(x, y, pts):
    inside = False
    j = len(pts) - 1
    for i in range(len(pts)):
        xi, yi = pts[i]
        xj, yj = pts[j]
        if (yi > y) != (yj > y) and x < (xj - xi) * (y - yi) / (yj - yi) + xi:
            inside = not inside
        j = i
    return inside


def draw_gold_trail():
    """Золотой след с искрами."""
    c = Canvas()
    rng = np.random.default_rng(81)
    for x in range(32):
        c.px(x, 15, rgba(GOLD[3])); c.px(x, 16, rgba(GOLD[2]))
        c.px(x, 14, rgba(GOLD[1], 140)); c.px(x, 17, rgba(GOLD[1], 140))
    for _ in range(7):
        x, y = int(rng.integers(1, 31)), int(rng.integers(10, 22))
        c.px(x, y, rgba(GOLD[3])); c.px(x - 1, y, rgba(GOLD[2], 160)); c.px(x + 1, y, rgba(GOLD[2], 160))
    return c.image()


def write_rsi64(path, states):
    path.mkdir(parents=True, exist_ok=True)
    meta = {"version": 1, "license": LICENSE, "copyright": DRAWN, "size": {"x": 64, "y": 64}, "states": []}
    for name, (img, entry) in states.items():
        img.save(path / f"{name}.png")
        meta["states"].append(dict(name=name, **entry))
    (path / "meta.json").write_text(json.dumps(meta, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def anim(fn, n, delay):
    return strip([fn(i) for i in range(n)]), {"delays": [[delay] * n]}


def make_textures():
    write_rsi(FX / "neon.rsi", {
        "bolt": anim(draw_neon_bolt, 2, 0.12),
        "sun": (draw_neon_sun(), {}),
        "trail": (draw_neon_trail(), {}),
    }, LICENSE, DRAWN)
    write_rsi(FX / "hellfire.rsi", {
        "fireball": anim(draw_fireball, 3, 0.08),
        "trail": (draw_fire_trail(), {}),
    }, LICENSE, DRAWN)
    write_rsi(FX / "frost.rsi", {
        "snowflake": anim(draw_snowflake, 4, 0.08),
        "trail": (draw_ice_trail(), {}),
    }, LICENSE, DRAWN)
    write_rsi(FX / "glitch.rsi", {
        "bit": anim(draw_glitch_bit, 4, 0.06),
        "trail": (draw_glitch_trail(), {}),
    }, LICENSE, DRAWN)
    write_rsi(FX / "hologram.rsi", {
        "bolt": anim(draw_holo_bolt, 2, 0.1),
        "trail": (draw_holo_trail(), {}),
    }, LICENSE, DRAWN)
    write_rsi64(FX / "holo_reticle.rsi", {"reticle": anim(draw_reticle, 8, 0.08)})
    write_rsi(FX / "ghost.rsi", {
        "wisp": anim(draw_wisp, 4, 0.12),
        "trail": (draw_mist_trail(), {}),
    }, LICENSE, DRAWN)
    write_rsi(FX / "trophy.rsi", {
        "star": anim(draw_trophy_coin, 4, 0.1),
        "trail": (draw_gold_trail(), {}),
    }, LICENSE, DRAWN)


# ---------- звук ----------

def t_(dur):
    return np.arange(int(RATE * dur)) / RATE


def norm(s, peak=0.9):
    return s / (np.max(np.abs(s)) / peak)


def saw(freq, dur, vol=0.2):
    t = t_(dur)
    if freq <= 0:
        return np.zeros_like(t)
    env = np.minimum(1.0, (len(t) - np.arange(len(t))) / (RATE * 0.02))
    return (2 * np.mod(t * freq, 1.0) - 1) * vol * env


def bell(freq, dur, vol=0.25, decay=0.35):
    t = t_(dur)
    if freq <= 0:
        return np.zeros_like(t)
    s = np.sin(2 * np.pi * freq * t) + 0.4 * np.sin(2 * np.pi * freq * 2.76 * t) + 0.2 * np.sin(2 * np.pi * freq * 5.4 * t)
    return s * vol * np.exp(-t / decay)


def seq(fn, notes, step, **kw):
    return np.concatenate([fn(note(n), step, **kw) for n in notes.split()])


def fit(*parts):
    n = min(len(p) for p in parts)
    return sum(p[:n] for p in parts)


def echo(s, delay=0.18, fb=0.35, taps=3):
    out = s.copy()
    d = int(RATE * delay)
    for k in range(1, taps + 1):
        out[d * k:] += s[:len(s) - d * k] * fb ** k
    return out


def synth_theme():
    """«Неон»: синтвейв — пилообразное арпеджио ля минора с эхом, бас восьмыми, бочка на каждую долю."""
    e = 60 / 112 / 2
    arp = ("A4 C5 E5 A5 E5 C5 A4 C5 F4 A4 C5 F5 C5 A4 F4 A4 "
           "C5 E5 G5 C6 G5 E5 C5 E5 G4 B4 D5 G5 D5 B4 G4 B4 ") * 2
    lead = seq(saw, arp, e, vol=0.11)
    bass = np.concatenate([seq(saw, f"{b} {b}", e, vol=0.16) for b in
                           ("A2 A2 A2 A2 F2 F2 F2 F2 C3 C3 C3 C3 G2 G2 G2 G2 " * 2).split()])
    kick = np.concatenate([np.sin(2 * np.pi * np.cumsum(50 + 120 * np.exp(-t_(2 * e) * 30)) / RATE)
                           * np.exp(-t_(2 * e) * 12) * 0.5 for _ in range(32)])
    return norm(fit(echo(lead, delay=e * 3), bass, kick), 0.85)


def synth_shot():
    """Лазерный «пиу» с эхом."""
    t = t_(0.35)
    f = 1800 * np.exp(-t * 9) + 300
    s = (2 * np.mod(np.cumsum(f) / RATE, 1.0) - 1) * 0.4 * np.exp(-t / 0.1)
    return norm(echo(s, delay=0.07, fb=0.4))


def hell_theme():
    """«Адское пламя»: тяжёлый риф ми-фригийский, 140 BPM, грубый квадрат, бочка и хэты."""
    riff = ("E3 E3 F3 E3 E3 G3 E3 A#3 E3 E3 F3 E3 B3 A#3 G3 F3 "
            "E3 E3 F3 E3 E3 G3 A3 A#3 C4 B3 A#3 G3 F3 E3 D3 E3 ") * 2
    e = 60 / 140 / 2
    guitar = seq(square, riff, e, duty=0.125, vol=0.18) + seq(square, riff, e, duty=0.5, vol=0.06)
    lead = seq(square, ("- - - - E5 - D5 E5 G5 - F5 E5 D5 - E5 - " * 4), e, duty=0.25, vol=0.08)
    kick = np.concatenate([np.sin(2 * np.pi * np.cumsum(45 + 110 * np.exp(-t_(e) * 35)) / RATE)
                           * np.exp(-t_(e) * 14) * 0.55 for _ in range(64)])
    hat = np.concatenate([noise(e, vol=0.04 if i % 2 else 0.08, decay=0.01) for i in range(64)])
    return norm(fit(np.tanh(guitar * 3) * 0.3, lead, kick, hat), 0.85)


def hell_shot():
    """Огненный выстрел: гулкий удар и треск пламени."""
    t = t_(0.5)
    rng = np.random.default_rng(9)
    boom = np.sin(2 * np.pi * np.cumsum(40 + 160 * np.exp(-t * 18)) / RATE) * np.exp(-t / 0.18)
    roar = rng.uniform(-1, 1, len(t)) * 0.5 * np.exp(-t / 0.15)
    crackle = (rng.random(len(t)) > 0.997) * rng.uniform(-1, 1, len(t)) * np.exp(-t / 0.3)
    return norm(np.tanh((boom + roar + crackle) * 2))


def frost_theme():
    """«Ледяной»: медленные колокольчики в ми миноре поверх тихого треугольного баса."""
    e = 60 / 84 / 2
    melody = ("E5 G5 B5 G5 F#5 - D5 - E5 G5 B5 D6 B5 - - - "
              "C5 E5 G5 B5 A5 - G5 - F#5 A5 B5 A5 F#5 - D5 - "
              "E5 B5 G5 E5 F#5 D5 A5 F#5 G5 E5 C5 E5 B4 - - - "
              "C5 G5 E5 C5 D5 A5 F#5 D5 E5 - B4 - E5 - - - ")
    bells = np.concatenate([bell(note(n), e, vol=0.22, decay=0.5) for n in melody.split()])
    bells = echo(bells, delay=e * 2, fb=0.3)
    pad = np.concatenate([triangle(note(b), e * 8, vol=0.14) for b in "E3 C3 A2 B2 E3 C3 C3 B2".split()])
    return norm(fit(bells, pad), 0.8)


def frost_shot():
    """Ледяной выстрел: хруст и звон льдинок."""
    t = t_(0.45)
    rng = np.random.default_rng(13)
    crack = rng.uniform(-1, 1, len(t)) * np.exp(-t / 0.02) * 0.6
    chime = sum(bell(f, 0.45, vol=0.25, decay=0.12) for f in (2093, 2637, 3136))
    return norm(crack + chime)


def bitcrush(s, bits=4, hold=6):
    s = np.repeat(s[::hold], hold)[:len(s)]
    q = 2 ** (bits - 1)
    return np.round(s * q) / q


def glitch_theme():
    """«Глитч-вирус»: 8-бит петля, которая заедает, рвётся и крошится по битам."""
    lead = ("E5 E5 G5 E5 A5 G5 E5 D5 C5 C5 E5 C5 G5 E5 D5 C5 "
            "A4 C5 E5 C5 D5 E5 G5 A5 B5 A5 G5 E5 D5 - E5 - ") * 2
    s = chiptune(lead, ["A2", "F2", "C3", "G2", "A2", "F2", "C3", "G2"], bpm=150, duty=0.125)
    rng = np.random.default_rng(17)
    out = s.copy()
    block = int(RATE * 60 / 150 / 2)
    for i in range(0, len(s) - block * 2, block):
        r = rng.random()
        if r < 0.12:  # заело: кусок повторяется дробью
            piece = s[i:i + block // 4]
            out[i:i + block] = np.tile(piece, 4)[:block]
        elif r < 0.2:  # крошится
            out[i:i + block] = bitcrush(s[i:i + block], bits=3, hold=12)
        elif r < 0.24:  # пропал звук
            out[i:i + block] *= 0.0
    return norm(out, 0.85)


def glitch_shot():
    """Глитч-выстрел: раскрошенный цифровой «бзз» с заиканием."""
    t = t_(0.3)
    f = 900 + 600 * np.sign(np.sin(2 * np.pi * 30 * t))
    s = np.sign(np.sin(2 * np.pi * np.cumsum(f) / RATE)) * 0.5 * np.exp(-t / 0.12)
    return norm(bitcrush(s, bits=3, hold=8))


def holo_theme():
    """«Голограмма»: спокойное арпеджио треугольником в ре мажоре, мягкий бас, лёгкие хэты."""
    lead = ("D5 F#5 A5 D6 A5 F#5 D5 A4 B4 D5 F#5 B5 F#5 D5 B4 F#4 "
            "G4 B4 D5 G5 D5 B4 G4 D5 A4 C#5 E5 A5 E5 C#5 A4 E5 ") * 2
    e = 60 / 110 / 2
    mel = echo(seq(triangle, lead, e, vol=0.2), delay=e * 3, fb=0.3)
    bass = np.concatenate([triangle(note(b), e * 8, vol=0.18) for b in "D3 B2 G2 A2 D3 B2 G2 A2".split()])
    hat = np.concatenate([noise(e, vol=0.03, decay=0.008) for _ in range(64)])
    return norm(fit(mel, bass, hat), 0.8)


def holo_shot():
    """Голо-выстрел: чистый свип вверх с дрожанием."""
    t = t_(0.28)
    f = 500 + 2200 * t / 0.28
    s = np.sin(2 * np.pi * np.cumsum(f) / RATE) * (0.7 + 0.3 * np.sin(2 * np.pi * 60 * t)) * np.exp(-t / 0.1)
    return norm(echo(s, delay=0.05, fb=0.3))


def vibrato_tone(freq, dur, vol=0.2):
    t = t_(dur)
    if freq <= 0:
        return np.zeros_like(t)
    f = freq * (1 + 0.012 * np.sin(2 * np.pi * 5.5 * t))
    ph = np.mod(np.cumsum(f) / RATE, 1.0)
    env = np.minimum(1.0, t / 0.08) * np.minimum(1.0, (dur - t) / 0.1)
    return (4.0 * np.abs(ph - 0.5) - 1.0) * vol * env


def ghost_theme():
    """«Призрак»: медленная жуткая мелодия по целотонной гамме с вибрато и гулким эхом."""
    e = 60 / 72 / 2
    lead = ("C5 - D5 - E5 - F#5 - G#5 - - - F#5 - E5 - "
            "D5 - - - C5 - A#4 - G#4 - - - A#4 - C5 - "
            "E5 - F#5 G#5 A#5 - G#5 - F#5 - E5 - D5 - - - "
            "C5 - G#4 - A#4 - F#4 - G#4 - - - - - - - ")
    mel = echo(seq(vibrato_tone, lead, e, vol=0.22), delay=e * 3, fb=0.45, taps=4)
    drone = np.concatenate([vibrato_tone(note(b), e * 16, vol=0.12) for b in "C3 A#2 G#2 A#2".split()])
    rng = np.random.default_rng(23)
    wind = np.convolve(rng.uniform(-1, 1, len(drone)), np.ones(60) / 60, mode="same") * 0.15
    return norm(fit(mel, drone, wind), 0.75)


def ghost_shot():
    """Призрачный выстрел: шёпот шума и тающий тон вниз."""
    t = t_(0.5)
    rng = np.random.default_rng(29)
    hiss = np.convolve(rng.uniform(-1, 1, len(t)), np.ones(12) / 12, mode="same")
    hiss *= np.sin(np.pi * np.minimum(t / 0.5, 1)) * 0.6
    tone = np.sin(2 * np.pi * np.cumsum(700 * np.exp(-t * 2.5)) / RATE) * 0.35 * np.exp(-t / 0.25)
    return norm(hiss + tone)


SOUNDS = [
    ("Neon", "Neon", synth_theme, synth_shot),
    ("Hellfire", "Hellfire", hell_theme, hell_shot),
    ("Frost", "Frost", frost_theme, frost_shot),
    ("Glitch", "Glitch Virus", glitch_theme, glitch_shot),
    ("Hologram", "Hologram", holo_theme, holo_shot),
    ("Ghost", "Ghost", ghost_theme, ghost_shot),
]


def make_audio():
    for folder, wrap, music, shot_ in SOUNDS:
        d = ROOT / "Audio/_Horizon/Weapons" / folder
        write_ogg(d / "theme.ogg", music())
        write_ogg(d / "shot.ogg", shot_())
        (d / "attributions.yml").write_text(
            '- files: ["theme.ogg", "shot.ogg"]\n'
            '  license: "CC-BY-SA-3.0"\n'
            f'  copyright: "Original loop and shot sound for the {wrap} weapon wrap, synthesized for StarHorizon '
            '(Tools/_Horizon/special_wrap_assets.py)."\n'
            '  source: "https://github.com/lAstronautl/StarHorizon"\n', encoding="utf-8")


if __name__ == "__main__":
    make_textures()
    make_audio()
    print("ok")
