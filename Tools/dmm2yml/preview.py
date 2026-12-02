"""Draw a converted map to a PNG from SS14's own sprites -- no game needed.

The real check for a conversion is SS14's Content.MapRenderer, but that boots a
headless client and server and refuses to run if any prototype in the fork
logs an error. This is a cheaper stand-in: tiles, decals and entities are
painted from the same RSI/PNG files the game uses, at a reduced scale, so a
wrong decal, a rotated pipe or a missing room is visible at a glance and two
conversions can be compared side by side.

It is deliberately approximate: one sprite layer per entity (the first
visible one with a state), no lighting, no smoothing of walls or carpets.
"""

from __future__ import annotations

import json
import math
import os
import struct
import zlib
from dataclasses import dataclass

import yaml

# ---------------------------------------------------------------- PNG io


def _unfilter(raw: bytes, width: int, height: int, bpp: int) -> bytearray:
    stride = width * bpp
    out = bytearray(height * stride)
    prev = bytearray(stride)
    pos = 0
    for row in range(height):
        kind = raw[pos]
        line = bytearray(raw[pos + 1:pos + 1 + stride])
        pos += 1 + stride
        if kind == 1:
            for i in range(bpp, stride):
                line[i] = (line[i] + line[i - bpp]) & 0xFF
        elif kind == 2:
            for i in range(stride):
                line[i] = (line[i] + prev[i]) & 0xFF
        elif kind == 3:
            for i in range(stride):
                left = line[i - bpp] if i >= bpp else 0
                line[i] = (line[i] + ((left + prev[i]) >> 1)) & 0xFF
        elif kind == 4:
            for i in range(stride):
                a = line[i - bpp] if i >= bpp else 0
                b = prev[i]
                c = prev[i - bpp] if i >= bpp else 0
                p = a + b - c
                pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
                pred = a if pa <= pb and pa <= pc else (b if pb <= pc else c)
                line[i] = (line[i] + pred) & 0xFF
        out[row * stride:(row + 1) * stride] = line
        prev = line
    return out


def read_png(path: str) -> tuple[int, int, bytearray]:
    """(width, height, RGBA bytes). 8-bit gray/RGB/palette/RGBA only."""
    with open(path, "rb") as handle:
        data = handle.read()
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError(f"{path}: not a PNG")
    pos, idat, palette, trns = 8, bytearray(), None, None
    width = height = depth = color = 0
    while pos < len(data):
        length, = struct.unpack(">I", data[pos:pos + 4])
        kind = data[pos + 4:pos + 8]
        chunk = data[pos + 8:pos + 8 + length]
        pos += 12 + length
        if kind == b"IHDR":
            width, height, depth, color, _, _, interlace = struct.unpack(">IIBBBBB", chunk)
            if interlace or depth == 16 or (depth < 8 and color not in (0, 3)):
                raise ValueError(f"{path}: unsupported PNG (depth {depth}, interlace {interlace})")
        elif kind == b"PLTE":
            palette = chunk
        elif kind == b"tRNS":
            trns = chunk
        elif kind == b"IDAT":
            idat += chunk
        elif kind == b"IEND":
            break
    bpp = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}[color]
    if depth < 8:
        # Packed 1/2/4-bit samples: unfilter by whole bytes, then unpack.
        row_bytes = (width * depth + 7) // 8
        packed = _unfilter(zlib.decompress(bytes(idat)), row_bytes, height, 1)
        mask, per_byte = (1 << depth) - 1, 8 // depth
        pixels = bytearray(width * height)
        for y in range(height):
            for x in range(width):
                byte = packed[y * row_bytes + x // per_byte]
                value = (byte >> (8 - depth * (x % per_byte + 1))) & mask
                pixels[y * width + x] = value if color == 3 else value * 255 // mask
    else:
        pixels = _unfilter(zlib.decompress(bytes(idat)), width, height, bpp)
    if color == 6:
        return width, height, pixels
    rgba = bytearray(width * height * 4)
    for i in range(width * height):
        if color == 2:
            r, g, b = pixels[i * 3:i * 3 + 3]
            a = 255
        elif color == 3:
            index = pixels[i]
            r, g, b = palette[index * 3:index * 3 + 3]
            a = trns[index] if trns is not None and index < len(trns) else 255
        elif color == 0:
            r = g = b = pixels[i]
            a = 255
        else:
            r = g = b = pixels[i * 2]
            a = pixels[i * 2 + 1]
        rgba[i * 4:i * 4 + 4] = bytes((r, g, b, a))
    return width, height, rgba


def encode_png(width: int, height: int, rgba: bytearray) -> bytes:
    stride = width * 4
    raw = b"".join(b"\x00" + bytes(rgba[row * stride:(row + 1) * stride]) for row in range(height))

    def chunk(kind: bytes, body: bytes) -> bytes:
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body) & 0xFFFFFFFF)

    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw, 6)) + chunk(b"IEND", b""))


def write_png(path: str, width: int, height: int, rgba: bytearray) -> None:
    with open(path, "wb") as handle:
        handle.write(encode_png(width, height, rgba))


# ---------------------------------------------------------------- prototypes


class _Loader(yaml.SafeLoader):
    pass


def _untagged(loader, _suffix, node):
    if isinstance(node, yaml.MappingNode):
        return loader.construct_mapping(node)
    if isinstance(node, yaml.SequenceNode):
        return loader.construct_sequence(node)
    return loader.construct_scalar(node)


_Loader.add_multi_constructor("!", _untagged)

# Sprite drawdepth names, bottom to top (Content.Shared/DrawDepth/DrawDepth.cs).
_DEPTH = {
    "LowFloors": 0, "ThickPipe": 1, "ThickWire": 2, "ThinPipe": 3, "ThinWire": 4, "BelowFloor": 5,
    "FloorTiles": 6, "FloorObjects": 7, "Puddles": 8, "HighFloorObjects": 9, "DeadMobs": 10,
    "SmallMobs": 11, "Walls": 12, "WallTops": 13, "Objects": 14, "SmallObjects": 15, "Items": 16,
    "Mobs": 17, "OverMobs": 18, "Doors": 19, "BlastDoors": 20, "Overdoors": 21, "Effects": 22,
    "Ghosts": 23, "Overlays": 24,
}


@dataclass
class SpriteRef:
    rsi: str
    state: str
    color: str | None
    depth: int


class Sprites:
    """Resolves prototype ids to sprite frames, cached and downscaled."""

    def __init__(self, resources: str, scale: int):
        self.textures = os.path.join(resources, "Textures")
        self.scale = scale
        self.entities: dict[str, dict] = {}
        self.tiles: dict[str, tuple[str, int]] = {}
        self.decals: dict[str, tuple[str, str]] = {}
        self.recolourable_decals: set[str] = set()
        self._entity_cache: dict[str, SpriteRef | None] = {}
        self._frames: dict[tuple, bytearray | None] = {}
        self.directions: dict[tuple[str, str], int] = {}
        self._load(os.path.join(resources, "Prototypes"))

    def _load(self, root: str) -> None:
        for directory, _, files in os.walk(root):
            for name in files:
                if not name.endswith((".yml", ".yaml")):
                    continue
                try:
                    with open(os.path.join(directory, name), encoding="utf-8-sig") as handle:
                        docs = yaml.load(handle, Loader=_Loader)
                except Exception:
                    continue
                for item in docs or ():
                    if not isinstance(item, dict) or "id" not in item:
                        continue
                    kind = item.get("type")
                    if kind == "entity":
                        self.entities[item["id"]] = item
                    elif kind == "tile" and item.get("sprite"):
                        self.tiles[item["id"]] = (str(item["sprite"]), int(item.get("variants", 1) or 1))
                    elif kind == "decal" and isinstance(item.get("sprite"), dict):
                        sprite = item["sprite"]
                        if sprite.get("sprite") and sprite.get("state"):
                            self.decals[str(item["id"])] = (str(sprite["sprite"]), str(sprite["state"]))
                            if str(item.get("defaultCustomColor", "")).lower() == "true":
                                self.recolourable_decals.add(str(item["id"]))

    def _path(self, rsi: str) -> str:
        rel = rsi.lstrip("/")
        if rel.startswith("Textures/"):
            rel = rel[len("Textures/"):]
        return os.path.join(self.textures, rel)

    def entity_sprite(self, proto: str) -> SpriteRef | None:
        if proto in self._entity_cache:
            return self._entity_cache[proto]
        rsi = state = color = depth = door_state = open_depth = None
        seen: set[str] = set()
        stack = [proto]
        while stack and (state is None or rsi is None):
            current = stack.pop(0)
            if current in seen or current not in self.entities:
                continue
            seen.add(current)
            item = self.entities[current]
            for comp in item.get("components") or ():
                if isinstance(comp, dict) and comp.get("type") == "Door":
                    door_state = door_state or comp.get("state")
                    open_depth = open_depth or comp.get("openDrawDepth")
                if not isinstance(comp, dict) or comp.get("type") != "Sprite":
                    continue
                rsi = rsi or comp.get("sprite")
                depth = depth or comp.get("drawdepth")
                if state is None:
                    if comp.get("state"):
                        state, color = comp["state"], comp.get("color")
                    for layer in comp.get("layers") or ():
                        if state is not None:
                            break
                        if isinstance(layer, dict) and layer.get("state") and layer.get("visible", True) not in (False, "false"):
                            state, color = layer["state"], layer.get("color")
                            rsi = layer.get("sprite") or rsi
            parent = item.get("parent")
            stack += parent if isinstance(parent, list) else ([parent] if parent else [])
        if rsi and state is None:
            state = self._fallback_state(str(rsi))
        # Doors that spawn open (firelocks, some shutters) would otherwise
        # paint their closed sprite over every doorway they guard.
        if rsi and str(door_state).lower() == "open" and self._has_state(str(rsi), "open"):
            state, depth = "open", open_depth or depth
        ref = SpriteRef(str(rsi), str(state), color, _DEPTH.get(str(depth), 14)) if rsi and state else None
        self._entity_cache[proto] = ref
        return ref

    def _has_state(self, rsi: str, name: str) -> bool:
        try:
            with open(os.path.join(self._path(rsi), "meta.json"), encoding="utf-8-sig") as handle:
                return any(state["name"] == name for state in json.load(handle)["states"])
        except (OSError, KeyError, json.JSONDecodeError):
            return False

    def _fallback_state(self, rsi: str) -> str | None:
        """Icon-smoothed sprites (walls, tables, catwalks) set no state of their
        own; their RSI still ships a whole-piece state to show."""
        try:
            with open(os.path.join(self._path(rsi), "meta.json"), encoding="utf-8-sig") as handle:
                names = [state["name"] for state in json.load(handle)["states"]]
        except (OSError, KeyError, json.JSONDecodeError):
            return None
        for preferred in ("full", "icon", "base", "state0"):
            if preferred in names:
                return preferred
        return names[0] if names else None

    def rsi_frame(self, rsi: str, state: str, direction: int = 0) -> bytearray | None:
        """A scale x scale RGBA frame: the given direction (S, N, E, W order) of a state."""
        key = ("rsi", rsi, state, direction)
        if key in self._frames:
            return self._frames[key]
        frame = None
        try:
            folder = self._path(rsi)
            with open(os.path.join(folder, "meta.json"), encoding="utf-8-sig") as handle:
                meta = json.load(handle)
            size = meta.get("size", {"x": 32, "y": 32})
            info = next((s for s in meta["states"] if s["name"] == state), None)
            if info is not None:
                width, height, pixels = read_png(os.path.join(folder, state + ".png"))
                directions = info.get("directions", 1)
                self.directions[(rsi, state)] = directions
                frames_per_dir = len(info["delays"][0]) if info.get("delays") else 1
                index = (direction % directions) * frames_per_dir if directions > 1 else 0
                frame = self._crop(width, pixels, index, size["x"], size["y"])
        except (OSError, ValueError, KeyError, json.JSONDecodeError):
            frame = None
        self._frames[key] = frame
        return frame

    def tile_frame(self, tile_id: str, variant: int) -> bytearray | None:
        key = ("tile", tile_id, variant)
        if key in self._frames:
            return self._frames[key]
        frame = None
        if tile_id in self.tiles:
            sprite, variants = self.tiles[tile_id]
            try:
                width, height, pixels = read_png(self._path(sprite))
                frame = self._crop(width, pixels, min(variant, variants - 1), 32, 32)
            except (OSError, ValueError):
                frame = None
        self._frames[key] = frame
        return frame

    def _crop(self, sheet_width: int, pixels: bytearray, index: int, fw: int, fh: int) -> bytearray:
        per_row = max(1, sheet_width // fw)
        ox, oy = (index % per_row) * fw, (index // per_row) * fh
        s = self.scale
        out = bytearray(s * s * 4)
        for y in range(s):
            sy = oy + (y * fh) // s
            for x in range(s):
                sx = ox + (x * fw) // s
                src = (sy * sheet_width + sx) * 4
                out[(y * s + x) * 4:(y * s + x) * 4 + 4] = pixels[src:src + 4]
        return out


# ---------------------------------------------------------------- painting


def _parse_color(value) -> tuple[int, int, int, int] | None:
    if not value or not isinstance(value, str) or not value.startswith("#"):
        return None
    digits = value[1:]
    if len(digits) == 6:
        digits += "FF"
    try:
        return tuple(int(digits[i:i + 2], 16) for i in (0, 2, 4, 6))  # type: ignore[return-value]
    except ValueError:
        return None


def _rotate(frame: bytearray, size: int, quarter_turns: int) -> bytearray:
    quarter_turns %= 4
    if not quarter_turns:
        return frame
    out = bytearray(len(frame))
    for y in range(size):
        for x in range(size):
            if quarter_turns == 1:
                nx, ny = y, size - 1 - x
            elif quarter_turns == 2:
                nx, ny = size - 1 - x, size - 1 - y
            else:
                nx, ny = size - 1 - y, x
            out[(ny * size + nx) * 4:(ny * size + nx) * 4 + 4] = frame[(y * size + x) * 4:(y * size + x) * 4 + 4]
    return out


def _blit(canvas: bytearray, width: int, frame: bytearray, size: int, px: int, py: int, tint=None) -> None:
    for y in range(size):
        row = (py + y) * width
        for x in range(size):
            src = (y * size + x) * 4
            alpha = frame[src + 3]
            if not alpha:
                continue
            r, g, b = frame[src], frame[src + 1], frame[src + 2]
            if tint is not None:
                r, g, b, alpha = r * tint[0] // 255, g * tint[1] // 255, b * tint[2] // 255, alpha * tint[3] // 255
            dst = (row + px + x) * 4
            if alpha == 255:
                canvas[dst:dst + 3] = bytes((r, g, b))
            else:
                inv = 255 - alpha
                canvas[dst] = (r * alpha + canvas[dst] * inv) // 255
                canvas[dst + 1] = (g * alpha + canvas[dst + 1] * inv) // 255
                canvas[dst + 2] = (b * alpha + canvas[dst + 2] * inv) // 255
            canvas[dst + 3] = 255


# SS14 RSI direction order is South, North, East, West. MapBuilder rotations
# come from ss14map.DIR_TO_ROTATION: none = south, pi = north, +pi/2 = east,
# -pi/2 = west.
def _direction_and_turns(rotation: float | None) -> tuple[int, int]:
    if rotation is None:
        return 0, 0
    turns = round(rotation / (math.pi / 2)) % 4
    return {0: 0, 1: 2, 2: 1, 3: 3}[turns], turns


def render(builder, sprites: Sprites, output: str) -> tuple[int, int]:
    """Paint a MapBuilder to `output`. Returns (entities drawn, entities without a sprite)."""
    if not builder.tiles:
        raise ValueError("nothing to draw: the map has no tiles")
    s = sprites.scale
    solid = [pos for pos, (tile_id, _, _) in builder.tiles.items() if tile_id != "Space"] or list(builder.tiles)
    xs = [x for x, _ in solid]
    ys = [y for _, y in solid]
    min_x, max_x, min_y, max_y = min(xs), max(xs), min(ys), max(ys)
    width, height = (max_x - min_x + 1) * s, (max_y - min_y + 1) * s
    canvas = bytearray(width * height * 4)
    for i in range(3, len(canvas), 4):
        canvas[i] = 255

    def origin(tx: float, ty: float) -> tuple[int, int]:
        # SS14 y grows north; image rows grow south.
        return int((math.floor(tx) - min_x) * s), int((max_y - math.floor(ty)) * s)

    for (tx, ty), (tile_id, variant, _) in builder.tiles.items():
        if not (min_x <= tx <= max_x and min_y <= ty <= max_y):
            continue
        frame = sprites.tile_frame(tile_id, variant)
        if frame is not None:
            _blit(canvas, width, frame, s, *origin(tx, ty))

    for node, positions in builder.decals.items():
        if node.decal_id not in sprites.decals:
            continue
        rsi, state = sprites.decals[node.decal_id]
        frame = sprites.rsi_frame(rsi, state)
        if frame is None:
            continue
        if node.angle:
            frame = _rotate(frame, s, round(node.angle / (math.pi / 2)))
        tint = _parse_color(node.color)
        for x, y in positions:
            px, py = origin(x, y)
            if 0 <= px <= width - s and 0 <= py <= height - s:
                _blit(canvas, width, frame, s, px, py, tint)

    drawn = missing = 0
    jobs = []
    for entity in builder.entities:
        ref = sprites.entity_sprite(entity.proto)
        if ref is None:
            missing += 1
            continue
        jobs.append((ref.depth, entity, ref))
    for _, entity, ref in sorted(jobs, key=lambda job: job[0]):
        direction, turns = _direction_and_turns(entity.rotation)
        frame = sprites.rsi_frame(ref.rsi, ref.state, direction)
        if frame is None:
            missing += 1
            continue
        if turns and sprites.directions.get((ref.rsi, ref.state), 1) == 1:
            frame = _rotate(frame, s, turns)
        px, py = origin(entity.x, entity.y)
        if not (0 <= px <= width - s and 0 <= py <= height - s):
            continue
        _blit(canvas, width, frame, s, px, py, _parse_color(ref.color))
        drawn += 1

    write_png(output, width, height, canvas)
    return drawn, missing
