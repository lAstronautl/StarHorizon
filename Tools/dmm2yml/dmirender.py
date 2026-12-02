"""Draw a source .dmm the way SS13 would, from the codebase's own .dmi icons.

Pairs with preview.py so a conversion can be checked against the original
side by side, without BYOND. The DM source is read just far enough to learn
each type's `icon`, `icon_state`, `dir`, `pixel_x/y`, `layer` and
`invisibility` (following inheritance); procs and everything else are
skipped. Like preview.py it is an approximation: frame 0 only, no runtime
icon changes (smoothing, overlays added in New()).
"""

from __future__ import annotations

import itertools
import os
import re
import zlib

import dmmparser
from preview import _blit, read_png, write_png

# ---------------------------------------------------------------- DM source

_TYPE_ROOTS = ("datum", "atom", "obj", "turf", "mob", "area")
_ASSIGN = re.compile(r"^(icon|icon_state|dir|pixel_x|pixel_y|layer|invisibility|plane|color|stone_color|level)\s*=\s*(.+?)\s*(//.*)?$")
_NAME = re.compile(r"^/?[A-Za-z_][A-Za-z0-9_]*(/[A-Za-z_][A-Za-z0-9_]*)*$")
_SKIP_SEGMENTS = {"proc", "verb", "var", "tmp", "static", "global", "const"}
_DIRS = {"NORTH": 1, "SOUTH": 2, "EAST": 4, "WEST": 8, "NORTHEAST": 5, "NORTHWEST": 9, "SOUTHEAST": 6, "SOUTHWEST": 10}


def _value(raw: str):
    raw = raw.strip()
    if raw.startswith("'") and "'" in raw[1:]:
        return raw[1:raw.index("'", 1)]
    if raw.startswith('"') and '"' in raw[1:]:
        return raw[1:raw.index('"', 1)]
    if raw in _DIRS:
        return _DIRS[raw]
    try:
        return float(raw) if "." in raw else int(raw)
    except ValueError:
        return raw


class DmTypes:
    """type path -> {var: value} for the handful of vars a map render needs."""

    def __init__(self, code_root: str):
        self.vars: dict[str, dict] = {}
        self.defines: dict[str, str] = {}
        for directory, _, files in os.walk(code_root):
            for name in sorted(files):
                if name.endswith(".dm"):
                    self._parse(os.path.join(directory, name))

    def _parse(self, path: str) -> None:
        try:
            with open(path, encoding="utf-8", errors="replace") as handle:
                lines = handle.read().replace("\\\n", " ").splitlines()
        except OSError:
            return
        stack: list[tuple[int, str | None]] = []  # (indent, type path or None for a proc body)
        # #if/#ifdef/#ifndef nesting: a normal build defines none of the
        # optional flags (XMAS, HALLOWEEN, map-specific switches...), so
        # #ifdef X is off, #ifndef X is on and #else flips the innermost one.
        active: list[bool] = []
        for line in lines:
            stripped = line.strip()
            if stripped.startswith(("#ifdef", "#if ")) or stripped == "#if":
                active.append(False)
                continue
            if stripped.startswith("#ifndef"):
                active.append(True)
                continue
            if stripped.startswith("#elif"):
                if active:
                    active[-1] = False
                continue
            if stripped.startswith("#else"):
                if active:
                    active[-1] = not active[-1]
                continue
            if stripped.startswith("#endif"):
                if active:
                    active.pop()
                continue
            if not all(active):
                continue
            if stripped.startswith("#define"):
                parts = stripped.split(None, 2)
                if len(parts) == 3 and "(" not in parts[1]:
                    self.defines.setdefault(parts[1], parts[2].split("//")[0].strip())
                continue
            if not stripped or stripped.startswith(("//", "#", "/*", "*")):
                continue
            indent = len(line) - len(line.lstrip("\t"))
            while stack and stack[-1][0] >= indent:
                stack.pop()
            parent = stack[-1][1] if stack else ""
            if stack and parent is None:
                continue  # inside a proc body
            assign = _ASSIGN.match(stripped)
            if assign and parent:
                self.vars.setdefault(parent, {})[assign.group(1)] = _value(assign.group(2))
                continue
            head = stripped.split("//")[0].strip()
            if "(" in head or "=" in head:
                stack.append((indent, None))  # proc definition (or var with a default) -- skip its body
                continue
            if not _NAME.match(head):
                continue
            segments = [s for s in head.strip("/").split("/") if s]
            if not segments or any(s in _SKIP_SEGMENTS for s in segments):
                stack.append((indent, None))
                continue
            if head.startswith("/") or indent == 0:
                if segments[0] not in _TYPE_ROOTS:
                    stack.append((indent, None))
                    continue
                full = "/" + "/".join(segments)
            else:
                full = (parent or "") + "/" + "/".join(segments)
            self.vars.setdefault(full, {})
            stack.append((indent, full))

    def number(self, value, default: float = 3.0, _depth: int = 0) -> float:
        """A numeric var that may be a #define'd macro or simple arithmetic on them."""
        if isinstance(value, (int, float)):
            return float(value)
        if not isinstance(value, str) or _depth > 8:
            return default
        expression = re.sub(
            r"[A-Za-z_][A-Za-z0-9_]*",
            lambda m: str(self.number(self.defines.get(m.group(0), "x"), default, _depth + 1))
            if m.group(0) in self.defines else "x",
            value,
        )
        if "x" in expression or not re.fullmatch(r"[0-9.+\-*/() ]+", expression):
            return default
        try:
            return float(eval(expression, {"__builtins__": {}}, {}))
        except Exception:
            return default

    def get(self, path: str, var: str, default=None):
        while path:
            values = self.vars.get(path)
            if values and var in values:
                return values[var]
            path = path.rsplit("/", 1)[0]
        return default


# ---------------------------------------------------------------- DMI icons

_DMI_DIR_INDEX = {2: 0, 1: 1, 4: 2, 8: 3, 6: 4, 10: 5, 5: 6, 9: 7}


class Icons:
    def __init__(self, repo_root: str, scale: int):
        self.root = repo_root
        self.scale = scale
        self._sheets: dict[str, tuple | None] = {}
        self._frames: dict[tuple, tuple | None] = {}

    def _sheet(self, icon: str):
        if icon in self._sheets:
            return self._sheets[icon]
        sheet = None
        path = os.path.join(self.root, icon)
        try:
            with open(path, "rb") as handle:
                data = handle.read()
            description = _dmi_description(data)
            width, height, pixels = read_png(path)
            sheet = (width, pixels, description)
        except (OSError, ValueError, KeyError):
            sheet = None
        self._sheets[icon] = sheet
        return sheet

    def frame(self, icon: str, state: str, direction: int):
        """(frame RGBA at scale, frame size in source px) or None."""
        key = (icon, state, direction)
        if key in self._frames:
            return self._frames[key]
        result = None
        sheet = self._sheet(icon)
        if sheet is not None:
            width, pixels, (iw, ih, states) = sheet
            offset = 0
            for name, dirs, frames in states:
                if name == state:
                    d = _DMI_DIR_INDEX.get(direction, 0) if dirs > 1 else 0
                    index = offset + min(d, dirs - 1)
                    per_row = max(1, width // iw)
                    ox, oy = (index % per_row) * iw, (index // per_row) * ih
                    s = self.scale * iw // 32
                    t = self.scale * ih // 32
                    out = bytearray(s * t * 4)
                    for y in range(t):
                        sy = oy + y * ih // t
                        for x in range(s):
                            sx = ox + x * iw // s
                            src = (sy * width + sx) * 4
                            out[(y * s + x) * 4:(y * s + x) * 4 + 4] = pixels[src:src + 4]
                    result = (out, s, t)
                    break
                offset += dirs * frames
        self._frames[key] = result
        return result


def _dmi_description(data: bytes):
    pos = 8
    while pos < len(data):
        length = int.from_bytes(data[pos:pos + 4], "big")
        kind = data[pos + 4:pos + 8]
        body = data[pos + 8:pos + 8 + length]
        pos += 12 + length
        if kind in (b"zTXt", b"tEXt"):
            keyword, _, rest = body.partition(b"\x00")
            if keyword != b"Description":
                continue
            text = zlib.decompress(rest[1:]).decode("utf-8", "replace") if kind == b"zTXt" else rest.decode("utf-8", "replace")
            return _parse_description(text)
    raise ValueError("no DMI description")


def _parse_description(text: str):
    iw = ih = 32
    states: list[list] = []
    for line in text.splitlines():
        line = line.strip()
        if line.startswith("width"):
            iw = int(line.split("=")[1])
        elif line.startswith("height"):
            ih = int(line.split("=")[1])
        elif line.startswith("state"):
            states.append([line.split("=", 1)[1].strip().strip('"'), 1, 1])
        elif line.startswith("dirs") and states:
            states[-1][1] = int(line.split("=")[1])
        elif line.startswith("frames") and states:
            states[-1][2] = int(line.split("=")[1])
    return iw, ih, [tuple(s) for s in states]


# ---------------------------------------------------------------- render

_HIDDEN = ("/area", "/obj/landmark", "/obj/mapping_helper", "/obj/marker", "/obj/effect/landmark", "/obj/effect/mapping_helpers")


def atom_frame(path: str, variables: dict, types: DmTypes, icons: Icons):
    """(frame, width, height, tint) of one atom as BYOND would draw it, or None."""
    icon = variables.get("icon") or types.get(path, "icon")
    state = variables.get("icon_state", types.get(path, "icon_state", ""))
    if not isinstance(icon, str):
        return None
    direction = variables.get("dir", types.get(path, "dir", 2))
    got = icons.frame(icon, str(state), direction if isinstance(direction, int) else 2)
    if got is None:
        return None
    tint = _hex(variables.get("color") or types.get(path, "color") or types.get(path, "stone_color"))
    return got[0], got[1], got[2], tint


def paint(dmm: dmmparser.DmmMap, z_level: int, types: DmTypes, icons: Icons,
          bounds: tuple[int, int, int, int]) -> tuple[int, int, bytearray, int]:
    """Paint the cells min_x..max_x, min_y..max_y of a z-level. Returns (w, h, RGBA, atoms drawn)."""
    min_x, max_x, min_y, max_y = bounds
    s = icons.scale
    width, height = (max_x - min_x + 1) * s, (max_y - min_y + 1) * s
    canvas = bytearray(width * height * 4)
    for i in range(3, len(canvas), 4):
        canvas[i] = 255

    drawn = 0
    # A .dmm cell lists movables first and its turf (then area) last; paint the
    # turf first, then the rest in layer order, as BYOND would.
    for x, y in itertools.product(range(min_x, max_x + 1), range(min_y, max_y + 1)):
        key = dmm.grid.get((x, y, z_level))
        if key is None:
            continue
        atoms = [a for a in dmm.definitions[key] if not a.path.startswith(_HIDDEN)]
        atoms.sort(key=lambda a: (a.kind != "turf", types.number(a.vars.get("layer", types.get(a.path, "layer", 3)))))
        for atom in atoms:
            if types.number(types.get(atom.path, "invisibility", 0), 1) > 0:
                continue
            # level = 1 is BYOND's "under the floor": pipes, cables and the like
            # are hidden by any intact floor tile in play, so don't draw them.
            if atom.kind != "turf" and types.number(atom.vars.get("level", types.get(atom.path, "level", 2)), 2) == 1:
                continue
            got = atom_frame(atom.path, atom.vars, types, icons)
            if got is None:
                continue
            frame, fw, fh, tint = got
            pixel_x = atom.vars.get("pixel_x", types.get(atom.path, "pixel_x", 0))
            pixel_y = atom.vars.get("pixel_y", types.get(atom.path, "pixel_y", 0))
            px = (x - min_x) * s + int((pixel_x if isinstance(pixel_x, (int, float)) else 0) * s / 32)
            py = (max_y - y) * s - (fh - s) - int((pixel_y if isinstance(pixel_y, (int, float)) else 0) * s / 32)
            if not (0 <= px <= width - fw and 0 <= py <= height - fh):
                continue
            _blit_any(canvas, width, frame, fw, fh, px, py, tint)
            drawn += 1
    return width, height, canvas, drawn


def render(dmm: dmmparser.DmmMap, z_level: int, types: DmTypes, icons: Icons, output: str) -> int:
    """Paint one z-level of a parsed .dmm to `output`, cropped to its non-space turfs. Returns atoms drawn."""
    cells = [(x, y) for (x, y, z) in dmm.grid if z == z_level]

    def solid(x, y):
        atoms = dmm.definitions[dmm.grid[(x, y, z_level)]]
        return any(a.kind == "turf" and not a.path.startswith("/turf/space") for a in atoms)

    solid_cells = [(x, y) for x, y in cells if solid(x, y)] or cells
    bounds = (min(x for x, _ in solid_cells), max(x for x, _ in solid_cells),
              min(y for _, y in solid_cells), max(y for _, y in solid_cells))
    width, height, canvas, drawn = paint(dmm, z_level, types, icons, bounds)
    write_png(output, width, height, canvas)
    return drawn


def _hex(value):
    """BYOND colour "#RRGGBB" -> an RGBA tint, or None."""
    if isinstance(value, str) and re.fullmatch(r"#[0-9A-Fa-f]{6}", value):
        return tuple(int(value[i:i + 2], 16) for i in (1, 3, 5)) + (255,)
    return None


def _blit_any(canvas, width, frame, fw, fh, px, py, tint=None):
    if fw == fh:
        _blit(canvas, width, frame, fw, px, py, tint)
        return
    for y in range(fh):
        for x in range(fw):
            src = (y * fw + x) * 4
            alpha = frame[src + 3]
            if not alpha:
                continue
            dst = ((py + y) * width + px + x) * 4
            inv = 255 - alpha
            for c in range(3):
                canvas[dst + c] = (frame[src + c] * alpha + canvas[dst + c] * inv) // 255
