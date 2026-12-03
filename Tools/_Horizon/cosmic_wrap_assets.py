#!/usr/bin/env python3
"""
_Horizon: генератор ассетов особой обёртки «Космос».

Рисует:
  * Textures/_Horizon/Effects/rainbow_star.rsi — снаряд-звёздочка и кусок радужного следа;
  * Audio/_Horizon/Weapons/Cosmic/theme.ogg и shot.ogg — своя 8-бит мелодия и звук выстрела.

Всё нарисовано и синтезировано с нуля.
Запуск: python3 Tools/_Horizon/cosmic_wrap_assets.py   (нужны numpy, Pillow и ffmpeg)
"""
import json
import subprocess
import tempfile
import wave
from pathlib import Path

import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parents[2] / "Resources"
TEX = ROOT / "Textures"
FX_RSI = TEX / "_Horizon/Effects/rainbow_star.rsi"
AUDIO = ROOT / "Audio/_Horizon/Weapons/Cosmic"

OUTLINE = (34, 20, 40, 255)
RAINBOW = [(255, 46, 46), (255, 154, 26), (255, 232, 26), (58, 232, 58), (42, 154, 255), (138, 74, 255)]
GOLD = [(232, 160, 30, 255), (255, 214, 64, 255), (255, 246, 190, 255)]


def rgba(c, a=255):
    return (c[0], c[1], c[2], a)


# ---------- рисование ----------

class Canvas:
    def __init__(self, w=32, h=32):
        self.a = np.zeros((h, w, 4), dtype=np.uint8)

    def px(self, x, y, c):
        if 0 <= x < self.a.shape[1] and 0 <= y < self.a.shape[0]:
            self.a[y, x] = c

    def rect(self, x0, y0, x1, y1, c):
        for y in range(y0, y1 + 1):
            for x in range(x0, x1 + 1):
                self.px(x, y, c)

    def outline(self, color=OUTLINE):
        """Чёрная обводка снаружи нарисованного (4-соседство)."""
        alpha = self.a[..., 3] > 0
        grown = alpha.copy()
        grown[1:, :] |= alpha[:-1, :]
        grown[:-1, :] |= alpha[1:, :]
        grown[:, 1:] |= alpha[:, :-1]
        grown[:, :-1] |= alpha[:, 1:]
        self.a[grown & ~alpha] = color

    def image(self):
        return Image.fromarray(self.a, "RGBA")


def draw_star(frame):
    """Снаряд: пятиконечная пиксельная звёздочка, цвет сердцевины перебирает радугу."""
    c = Canvas()
    cx, cy = 16, 16
    rays = [(0, -3), (0, -2), (-3, -1), (-2, -1), (3, -1), (2, -1), (-2, 2), (-2, 1), (2, 2), (2, 1)]
    body = [(dx, dy) for dx in range(-1, 2) for dy in range(-1, 2)]
    for dx, dy in body + rays:
        c.px(cx + dx, cy + dy, GOLD[1])
    for dx, dy in [(0, -3), (-3, -1), (3, -1), (-2, 2), (2, 2)]:
        c.px(cx + dx, cy + dy, GOLD[2])
    col = RAINBOW[(frame * 2) % len(RAINBOW)]
    c.px(cx, cy, rgba(col))
    c.px(cx, cy - 1, GOLD[2])
    c.outline()
    return c.image()


def draw_trail():
    """Кусок радужного шлейфа: 6 полос по 1 пикселю вдоль всей клетки, клетка = 1 тайл."""
    c = Canvas()
    top = 16 - len(RAINBOW) // 2
    for i, col in enumerate(RAINBOW):
        c.rect(0, top + i, 31, top + i, rgba(col))
    return c.image()


# ---------- RSI ----------

def strip(frames):
    """Кадры одного состояния → полоса слева направо (RSI раскладывает кадры по строкам ширины атласа)."""
    w, h = frames[0].size
    out = Image.new("RGBA", (w * len(frames), h))
    for i, f in enumerate(frames):
        out.paste(f, (i * w, 0))
    return out


def write_rsi(path, states, license, copyright):
    path.mkdir(parents=True, exist_ok=True)
    meta = {"version": 1, "license": license, "copyright": copyright, "size": {"x": 32, "y": 32}, "states": []}
    for name, (img, entry) in states.items():
        img.save(path / f"{name}.png")
        meta["states"].append(dict(name=name, **entry))
    (path / "meta.json").write_text(json.dumps(meta, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def make_textures():
    write_rsi(FX_RSI, {
        "star": (strip([draw_star(i) for i in range(3)]), {"delays": [[0.08, 0.08, 0.08]]}),
        "trail": (draw_trail(), {}),
    }, "CC-BY-SA-3.0", "Drawn for StarHorizon.")


# ---------- звук ----------

RATE = 44100


def square(freq, dur, duty=0.5, vol=0.25):
    t = np.arange(int(RATE * dur)) / RATE
    if freq <= 0:
        return np.zeros_like(t)
    wave_ = np.where(np.mod(t * freq, 1.0) < duty, 1.0, -1.0) * vol
    env = np.minimum(1.0, (len(t) - np.arange(len(t))) / (RATE * 0.02))  # короткое затухание в конце ноты
    return wave_ * env


def triangle(freq, dur, vol=0.3):
    t = np.arange(int(RATE * dur)) / RATE
    if freq <= 0:
        return np.zeros_like(t)
    ph = np.mod(t * freq, 1.0)
    return (4.0 * np.abs(ph - 0.5) - 1.0) * vol


def noise(dur, vol=0.12, decay=0.03):
    n = int(RATE * dur)
    rng = np.random.default_rng(7)
    return rng.uniform(-1, 1, n) * vol * np.exp(-np.arange(n) / (RATE * decay))


def note(name):
    """'C5', 'F#4', '-' (пауза) → частота."""
    if name == "-":
        return 0.0
    names = {"C": 0, "C#": 1, "D": 2, "D#": 3, "E": 4, "F": 5, "F#": 6, "G": 7, "G#": 8, "A": 9, "A#": 10, "B": 11}
    pitch, octave = name[:-1], int(name[-1])
    return 440.0 * 2 ** ((names[pitch] + (octave - 4) * 12 - 9) / 12)


def theme():
    """Своя весёлая 8-бит петля: 8 тактов в ре-мажоре, 150 BPM, мелодия квадратом, бас треугольником, хэты шумом."""
    beat = 60.0 / 150.0
    e = beat / 2  # восьмая
    lead = (
        "D5 F#5 A5 F#5 B5 A5 F#5 E5 "
        "D5 E5 F#5 A5 E5 - E5 F#5 "
        "G5 B5 D6 B5 A5 G5 F#5 E5 "
        "F#5 A5 E5 C#5 D5 - D5 - "
        "A4 D5 F#5 D5 G5 F#5 E5 D5 "
        "B4 D5 G5 F#5 E5 - C#5 E5 "
        "D5 F#5 B5 A5 G5 F#5 E5 G5 "
        "F#5 E5 D5 C#5 D5 - - -"
    ).split()
    bass_bars = ["D3", "A2", "G2", "A2", "D3", "G2", "B2", "A2"]
    mel = np.concatenate([square(note(n), e, duty=0.25, vol=0.16) for n in lead])
    bass = np.concatenate([
        np.concatenate([triangle(note(b), e, vol=0.28), triangle(note(b) * 2, e, vol=0.2)] * 4)
        for b in bass_bars])
    hat = np.concatenate([noise(e, vol=0.05 if i % 2 else 0.09, decay=0.015) for i in range(len(lead))])
    n = min(len(mel), len(bass), len(hat))
    mix = mel[:n] + bass[:n] + hat[:n]
    return mix / max(1.0, np.max(np.abs(mix)) * 1.1)


def shot():
    """Выстрел: быстрый «пиу» вверх по тону и звонкая искорка."""
    dur = 0.22
    t = np.arange(int(RATE * dur)) / RATE
    f = 600 + 1800 * (t / dur)
    phase = 2 * np.pi * np.cumsum(f) / RATE
    body = np.sign(np.sin(phase)) * 0.3 * np.exp(-t / 0.08)
    sparkle = np.sin(2 * np.pi * 2637 * t) * 0.18 * np.exp(-np.maximum(t - 0.05, 0) / 0.05) * (t > 0.05)
    s = body + sparkle
    return s / (np.max(np.abs(s)) * 1.1)


def write_ogg(path, samples):
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(suffix=".wav") as tmp:
        with wave.open(tmp.name, "wb") as w:
            w.setnchannels(1)
            w.setsampwidth(2)
            w.setframerate(RATE)
            w.writeframes((np.clip(samples, -1, 1) * 32767).astype("<i2").tobytes())
        subprocess.run(["ffmpeg", "-y", "-loglevel", "error", "-i", tmp.name, "-c:a", "libvorbis", "-q:a", "4",
                        str(path)], check=True)


def make_audio():
    write_ogg(AUDIO / "theme.ogg", theme())
    write_ogg(AUDIO / "shot.ogg", shot())
    (AUDIO / "attributions.yml").write_text(
        '- files: ["theme.ogg", "shot.ogg"]\n'
        '  license: "CC-BY-SA-3.0"\n'
        '  copyright: "Original chiptune loop and shot sound synthesized for StarHorizon '
        '(Tools/_Horizon/cosmic_wrap_assets.py)."\n'
        '  source: "https://github.com/lAstronautl/StarHorizon"\n', encoding="utf-8")


if __name__ == "__main__":
    make_textures()
    make_audio()
    print("ok")
