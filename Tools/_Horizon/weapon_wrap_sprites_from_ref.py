#!/usr/bin/env python3
"""
_Horizon: делает рисованные скины обёртки (RSI) из ручного референса.

Референс — PNG с клетками 32x32 в порядке weapon_wrap_preview.GUNS (по 4 в ряд): корпус + магазин,
как их рисует превью. Для каждой пушки:
  * таблица «исходный цвет → цвет художника» собирается по пикселям референса;
  * все состояния RSI оружия (icon, base, mag-N, в руках, на спине…) перекрашиваются по таблице,
    цвета, которых нет в таблице, — палитровым режимом шейдера (как в игре без скина);
  * пиксели самого референса в состояниях корпуса и магазина копируются как есть.

Использование:
    python3 Tools/_Horizon/weapon_wrap_sprites_from_ref.py референс.png ОбёрткаId выход_папка [пропустить,оружие]
Пример:
    python3 Tools/_Horizon/weapon_wrap_sprites_from_ref.py ref.png AnCoStyleClassic \
        Resources/Textures/_Horizon/Objects/Weapons/WeaponWraps/AnCoClassic Лектер
"""

import json
import sys
from collections import Counter, defaultdict
from pathlib import Path

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
import weapon_wrap_preview as wp  # noqa: E402

FILE_NAMES = {
    "NFWeaponRifleAssaultSm": "solandmoss",
    "NFWeaponPistolMk58": "mk58",
    "NFWeaponSubMachineGunC20r": "c20r",
    "WeaponRifleLecter": "lecter",
    "NFWeaponShotgunKammerer": "pump",
    "NFWeaponRifleSniperHristov": "heavy_sniper",
    "NFWeaponEnergyRifleCarbine": "laser_gun",
}


def load_rgba(path):
    return np.asarray(Image.open(path).convert("RGBA"), dtype=np.int64)


def main():
    ref_path, wrap_id, out_dir = sys.argv[1], sys.argv[2], Path(sys.argv[3])
    skip = set(sys.argv[4].split(",")) if len(sys.argv) > 4 else set()
    ref = load_rgba(ref_path)
    wrap = next(w for w in wp.load_wraps() if w["id"] == wrap_id)
    wrap = dict(wrap, sprites={})  # заливка — только шейдером, без уже сгенерированных скинов

    for i, gun in enumerate(wp.GUNS):
        name, rsi, base_state, mag_state, proto = gun
        if name in skip:
            continue
        cell = ref[(i // 4) * 32:(i // 4) * 32 + 32, (i % 4) * 32:(i % 4) * 32 + 32]
        src_dir = wp.TEX / rsi
        base = load_rgba(src_dir / f"{base_state}.png")[:32, :32]
        mag = load_rgba(src_dir / f"{mag_state}.png")[:32, :32] if mag_state else None

        # таблица цветов: видимый пиксель композита → цвет на референсе
        comp = base.copy()
        if mag is not None:
            on = mag[..., 3] > 0
            comp[on] = mag[on]
        votes = defaultdict(Counter)
        for y, x in zip(*np.nonzero((comp[..., 3] > 0) & (cell[..., 3] > 0))):
            votes[tuple(comp[y, x, :3])][tuple(cell[y, x, :3])] += 1
        lut = {k: v.most_common(1)[0][0] for k, v in votes.items()}

        def recolor(img):
            out = wp.wrap_shader(img.astype(np.float64) / 255.0, wrap)
            out = (np.clip(out, 0, 1) * 255 + 0.5).astype(np.int64)
            for y, x in zip(*np.nonzero(img[..., 3] > 0)):
                t = lut.get(tuple(img[y, x, :3]))
                if t is not None:
                    out[y, x, :3] = t
            out[..., 3] = img[..., 3]
            return out

        meta = json.loads((src_dir / "meta.json").read_text())
        dst = out_dir / f"{FILE_NAMES[proto]}.rsi"
        dst.mkdir(parents=True, exist_ok=True)
        states = []
        for st in meta["states"]:
            png = src_dir / f"{st['name']}.png"
            if not png.exists():
                continue
            img = load_rgba(png)
            out = recolor(img)
            # точные пиксели референса в состояниях корпуса и магазина
            if st["name"] == base_state:
                m = (img[:32, :32, 3] > 0) & (cell[..., 3] > 0)
                if mag is not None:
                    m &= mag[..., 3] == 0
                out[:32, :32, :3][m] = cell[..., :3][m]
            if st["name"] == mag_state:
                m = (img[:32, :32, 3] > 0) & (cell[..., 3] > 0)
                out[:32, :32, :3][m] = cell[..., :3][m]
            Image.fromarray(out.astype(np.uint8), "RGBA").save(dst / f"{st['name']}.png")
            states.append(st)
        meta["states"] = states
        meta["copyright"] = (meta.get("copyright", "") +
                             " | AnCo recolor for StarHorizon (weapon wrap skin, made from a hand-drawn reference)").strip(" |")
        (dst / "meta.json").write_text(json.dumps(meta, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        print(f"{proto}: {dst} ({len(states)} состояний, {len(lut)} цветов в таблице)")


if __name__ == "__main__":
    main()
