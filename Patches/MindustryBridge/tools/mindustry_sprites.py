#!/usr/bin/env python3
"""Builds the SS14 RSIs for the Horizon "Mindustry" content from a Mindustry checkout.

    python3 Tools/_Horizon/mindustry_sprites.py <path to Anuken/Mindustry clone> [<repo root>]

Mindustry's art is GPL-3.0 (https://github.com/Anuken/Mindustry, by Anuke and contributors). The RSIs this
writes say so in their meta.json; keep that licence and credit if you edit them.

What it does to the original sprites:
- items and ore overlays are copied as they are (32x32);
- 2x2 and 3x3 blocks are shrunk to one 32x32 tile with a box filter, because the factory machines are 1 tile;
- turret heads and bullets are turned 180 degrees: Mindustry draws them pointing up, SS14 rotation zero
  faces south;
- bullets are tinted with Mindustry's own ammo colours (it tints white masks at runtime).
"""
import json
import sys
from pathlib import Path

from PIL import Image

LICENSE = "GPL-3.0"
COPYRIGHT = ("Taken from Mindustry by Anuke and contributors, https://github.com/Anuken/Mindustry "
             "(core/assets-raw/sprites/{src}), GPL-3.0. Converted for StarHorizon by "
             "Tools/_Horizon/mindustry_sprites.py ({how}).")

ITEMS = ["copper", "lead", "titanium", "thorium", "scrap", "sand", "graphite", "silicon", "metaglass",
         "plastanium", "phase-fabric", "surge-alloy", "pyratite"]
ORES = ["copper", "lead", "titanium", "thorium", "scrap"]

# name -> (sprite, optional "working" overlay drawn on top while crafting)
MACHINES = {
    "graphite-press": ("production/graphite-press.png", None),
    "silicon-smelter": ("production/silicon-smelter.png", "production/silicon-smelter-top.png"),
    "kiln": ("production/kiln.png", "production/kiln-top.png"),
    "pulverizer": ("production/pulverizer.png", "production/pulverizer-rotator.png"),  # composed below
    "plastanium-compressor": ("production/plastanium-compressor.png", "production/plastanium-compressor-top.png"),
    "phase-weaver": ("production/phase-weaver.png", "production/phase-weaver-weave.png"),
    "surge-smelter": ("production/surge-smelter.png", "production/surge-smelter-top.png"),
    "pyratite-mixer": ("production/pyratite-mixer.png", None),
}

TURRETS = {
    "duo": "turrets/duo/duo-preview.png",
    "hail": "turrets/hail.png",
    "scorch": "turrets/scorch.png",
    "arc": "turrets/arc.png",
}

# name -> (mask pair, back colour, front colour, size in px inside the 32px frame)
BULLETS = {
    "bullet-copper": ("bullet", "d39169", "eac1a8", (10, 14)),
    "bullet-graphite": ("bullet", "7d89d8", "dae1ee", (10, 14)),
    "bullet-silicon": ("bullet", "707594", "999ba0", (10, 14)),
    "shell-graphite": ("shell", "7d89d8", "dae1ee", (12, 12)),
    "shell-silicon": ("shell", "707594", "999ba0", (12, 12)),
    "shell-pyratite": ("shell", "d06b53", "f8ad42", (12, 12)),
    "flame": ("circle-bullet", "d06b53", "ffd37f", (12, 12)),
    "arc": ("circle-bullet", "6c8fc7", "a9d8ff", (10, 10)),
}


def load(sprites: Path, rel: str) -> Image.Image:
    return Image.open(sprites / rel).convert("RGBA")


def to_tile(img: Image.Image) -> Image.Image:
    """Shrinks an N-tile block (N*32 px) to one tile."""
    factor = img.width // 32
    return img if factor <= 1 else img.reduce(factor)


def tint(mask: Image.Image, hex_color: str) -> Image.Image:
    r, g, b = (int(hex_color[i:i + 2], 16) for i in (0, 2, 4))
    out = Image.new("RGBA", mask.size)
    px, mp = out.load(), mask.load()
    for y in range(mask.height):
        for x in range(mask.width):
            mr, mg, mb, ma = mp[x, y]
            k = (mr + mg + mb) / (3 * 255)
            px[x, y] = (int(r * k), int(g * k), int(b * k), ma)
    return out


def write_rsi(path: Path, states: dict, src: str, how: str):
    path.mkdir(parents=True, exist_ok=True)
    meta_states = []
    for name, img in states.items():
        img.save(path / f"{name}.png")
        meta_states.append({"name": name})
    meta = {
        "version": 1,
        "license": LICENSE,
        "copyright": COPYRIGHT.format(src=src, how=how),
        "size": {"x": 32, "y": 32},
        "states": meta_states,
    }
    (path / "meta.json").write_text(json.dumps(meta, indent=2) + "\n")


def main():
    mindustry = Path(sys.argv[1])
    root = Path(sys.argv[2]) if len(sys.argv) > 2 else Path(__file__).resolve().parents[2]
    sprites = mindustry / "core/assets-raw/sprites"
    out = root / "Resources/Textures/_Horizon/Mindustry"

    write_rsi(out / "items.rsi",
              {i: load(sprites, f"items/item-{i}.png") for i in ITEMS},
              "items/item-*.png", "copied unchanged")

    write_rsi(out / "ores.rsi",
              {o: load(sprites, f"blocks/environment/ore-{o}1.png") for o in ORES},
              "blocks/environment/ore-*1.png", "copied unchanged, drawn over asteroid rock")

    for name, (base, top) in MACHINES.items():
        states = {"base": to_tile(load(sprites, f"blocks/{base}"))}
        if top:
            states["working"] = to_tile(load(sprites, f"blocks/{top}"))
        if name == "pulverizer":
            # Mindustry draws the rotor and the cap in code; bake them in and spin the rotor while working.
            rotor = load(sprites, "blocks/production/pulverizer-rotator.png")
            states["base"].alpha_composite(rotor)
            states["base"].alpha_composite(load(sprites, "blocks/production/pulverizer-top.png"))
            states["working"] = rotor.rotate(45)
            states["working"].alpha_composite(load(sprites, "blocks/production/pulverizer-top.png"))
        states["icon"] = states["base"]
        write_rsi(out / "Machines" / f"{name}.rsi", states, f"blocks/{base}", "shrunk to one tile with a box filter")

    block = load(sprites, "blocks/turrets/bases/block-1.png")
    for name, head_src in TURRETS.items():
        head = load(sprites, f"blocks/{head_src}").rotate(180)
        icon = block.copy()
        icon.alpha_composite(head.rotate(180))
        write_rsi(out / "Turrets" / f"{name}.rsi", {"base": block, "head": head, "icon": icon},
                  f"blocks/{head_src}, blocks/turrets/bases/block-1.png",
                  "head turned 180 degrees so rotation zero faces south")

    bullets = {}
    for name, (mask, back, front, size) in BULLETS.items():
        layer = tint(load(sprites, f"effects/{mask}-back.png"), back)
        layer.alpha_composite(tint(load(sprites, f"effects/{mask}.png"), front))
        layer = layer.resize(size, Image.LANCZOS).rotate(180)
        frame = Image.new("RGBA", (32, 32))
        frame.alpha_composite(layer, ((32 - size[0]) // 2, (32 - size[1]) // 2))
        bullets[name] = frame
    write_rsi(out / "projectiles.rsi", bullets, "effects/bullet*.png, shell*.png, circle-bullet*.png",
              "tinted with Mindustry's ammo colours, scaled and turned 180 degrees")


if __name__ == "__main__":
    main()
