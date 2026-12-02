"""Pixel-compare every decal rule against the sprite it replaces.

A decal is a pure picture painted on the floor, so "close enough" is not:
a thinner stripe, a corner pointing the other way or an arrow in place of a
department badge reads as a mapping error in play. This module draws the
source decal from its codebase's .dmi (per BYOND dir) and the SS14 decal
the rule picks (with the rule's colour), and scores how well they match.

score = mask IoU (which pixels are painted at all) x colour similarity on
the shared pixels, both in 0..1. Rules below the threshold are not exact.
"""

from __future__ import annotations

from dataclasses import dataclass

import dmirender
import preview

SIZE = 32
# Map-editing markup (flat coloured squares/rectangles), not floor art: a
# flat tint "matches" any flat source and would win for all the wrong reasons.
EXCLUDED_PREFIXES = ("Markup",)
EXACT_IOU = 0.95
EXACT_COLOUR = 0.90


@dataclass
class Match:
    path: str
    direction: int
    target: str
    iou: float
    color: float

    @property
    def score(self) -> float:
        return self.iou * self.color


def _tint(frame: bytearray, rgba) -> bytearray:
    if rgba is None or tuple(rgba) == (255, 255, 255, 255):
        return frame
    out = bytearray(frame)
    for i in range(0, len(out), 4):
        out[i] = out[i] * rgba[0] // 255
        out[i + 1] = out[i + 1] * rgba[1] // 255
        out[i + 2] = out[i + 2] * rgba[2] // 255
        out[i + 3] = out[i + 3] * rgba[3] // 255
    return out


PIXEL_TOLERANCE = 40  # max per-channel difference (0..255) for two pixels to count as the same


def compare(source: bytearray, target: bytearray) -> tuple[float, float]:
    """(mask IoU, share of shared pixels whose colour matches) of two RGBA frames.

    Colour is judged pixel by pixel, not on average: a rocky cliff and a
    dark grate share a mean colour but not a single pattern, and only the
    per-pixel test tells them apart."""
    both = either = same = 0
    for i in range(0, SIZE * SIZE * 4, 4):
        a, b = source[i + 3] > 40, target[i + 3] > 40
        if a or b:
            either += 1
        if a and b:
            both += 1
            if (abs(source[i] - target[i]) <= PIXEL_TOLERANCE and abs(source[i + 1] - target[i + 1]) <= PIXEL_TOLERANCE
                    and abs(source[i + 2] - target[i + 2]) <= PIXEL_TOLERANCE
                    and abs(source[i + 3] - target[i + 3]) <= PIXEL_TOLERANCE * 2):
                same += 1
    if not either:
        return 1.0, 1.0
    colour = same / both if both else 0.0
    if colour and structure(source, target) < MIN_STRUCTURE:
        colour = 0.0
    return both / either, colour


MIN_STRUCTURE = 0.75
FLAT = 6.0  # luminance std below which a sprite counts as one flat colour


def structure(source: bytearray, target: bytearray) -> float:
    """Pearson correlation of luminance over the pixels both paint (1 = same pattern).

    Per-pixel tolerance alone lets two dark sprites "match" though one is
    a plain tile and the other a grate; their light/dark patterns don't
    correlate. Two flat sprites (nothing to correlate) count as matching."""
    a, b = [], []
    for i in range(0, SIZE * SIZE * 4, 4):
        if source[i + 3] > 40 and target[i + 3] > 40:
            a.append(0.299 * source[i] + 0.587 * source[i + 1] + 0.114 * source[i + 2])
            b.append(0.299 * target[i] + 0.587 * target[i + 1] + 0.114 * target[i + 2])
    if len(a) < 2:
        return 0.0
    mean_a, mean_b = sum(a) / len(a), sum(b) / len(b)
    var_a = sum((x - mean_a) ** 2 for x in a) / len(a)
    var_b = sum((y - mean_b) ** 2 for y in b) / len(b)
    if var_a ** 0.5 < FLAT and var_b ** 0.5 < FLAT:
        return 1.0
    if var_a == 0 or var_b == 0:
        return 0.0
    cov = sum((x - mean_a) * (y - mean_b) for x, y in zip(a, b)) / len(a)
    return cov / (var_a * var_b) ** 0.5


def check(mapping_set, types: dmirender.DmTypes, icons: dmirender.Icons, sprites: preview.Sprites,
          paths=None) -> list[Match]:
    """Score every exact decal rule (or just `paths`) in the mapping set."""
    results: list[Match] = []
    for path, rule in mapping_set.decals.items():
        if paths is not None and path not in paths:
            continue
        icon, state = types.get(path, "icon"), types.get(path, "icon_state", "")
        source_tint = dmirender._hex(types.get(path, "color"))
        cases = rule.dirs.items() if rule.dirs else [(2, rule.decal_id or (rule.ids[0] if rule.ids else None))]
        for direction, target in cases:
            if not target or target not in sprites.decals or not isinstance(icon, str):
                results.append(Match(path, direction, str(target), 0.0, 0.0))
                continue
            got = icons.frame(icon, str(state), direction)
            rsi, target_state = sprites.decals[target]
            target_frame = sprites.rsi_frame(rsi, target_state)
            if got is None or target_frame is None or got[1] != SIZE or got[2] != SIZE:
                results.append(Match(path, direction, target, 0.0, 0.0))
                continue
            source = _tint(got[0], source_tint)
            target_frame = _tint(target_frame, preview._parse_color(rule.color))
            iou, color = compare(source, target_frame)
            results.append(Match(path, direction, target, iou, color))
    return results


def _mean_rgb(frame: bytearray):
    """Mean R, G, B, A over the painted pixels."""
    total = [0, 0, 0, 0]
    count = 0
    for i in range(0, len(frame), 4):
        if frame[i + 3] > 40:
            for c in range(4):
                total[c] += frame[i + c]
            count += 1
    return [c / count for c in total] if count else None


def greyscale_tint(source: bytearray, target: bytearray):
    """The tint that makes a greyscale SS14 decal take the source's colour."""
    src, tgt = _mean_rgb(source), _mean_rgb(target)
    if src is None or tgt is None:
        return None
    return tuple(max(0, min(255, round(s * 255 / max(1.0, t)))) for s, t in zip(src, tgt))


def _hex_color(rgba) -> str:
    return "#{:02X}{:02X}{:02X}{:02X}".format(*rgba)


def best_matches(source: bytearray, sprites, limit: int = 3, greyscale_ids=None):
    """[(score, iou, colour, decal id, colour hex or None)] best first.

    Decals SS14 marks as recolourable (defaultCustomColor -- the *Greyscale
    family) are tried tinted to the source's own colour, which is how a
    coloured BYOND line becomes an exact SS14 one."""
    results = []
    if _mean_rgb(source) is None:
        return results
    for decal_id, (rsi, state) in sprites.decals.items():
        if decal_id.startswith(EXCLUDED_PREFIXES):
            continue
        target = sprites.rsi_frame(rsi, state)
        if target is None:
            continue
        color = None
        if greyscale_ids is not None and decal_id in greyscale_ids:
            tint = greyscale_tint(source, target)
            if tint is not None:
                target = _tint(target, tint)
                color = _hex_color(tint)
        iou, col = compare(source, target)
        results.append((iou * col, iou, col, decal_id, color))
    results.sort(key=lambda row: -row[0])
    return results[:limit]


def generate(dmms, types, icons, sprites, min_iou: float = EXACT_IOU, min_colour: float = EXACT_COLOUR):
    """Exact decal rules for every decal variant placed on the given maps.

    Returns (rules, report): rules is {path: rule dict} ready to dump as
    decals.yml; report lists (count, path, dir, state, colour, best id,
    iou, colour score, exact?) for every variant, exact or not. A variant is
    a (path, dir, map icon_state, map color) combination, so per-instance
    repaints are judged on what they actually draw."""
    import collections
    variants = collections.Counter()
    for dmm in dmms:
        for key in dmm.grid.values():
            for atom in dmm.definitions[key]:
                if atom.kind != "decal":
                    continue
                direction = atom.vars.get("dir", types.get(atom.path, "dir", 2))
                variants[(atom.path, direction if isinstance(direction, int) else 2,
                          atom.vars.get("icon_state") or "", atom.vars.get("color") or "")] += 1

    report = []
    chosen: dict[tuple[str, str], dict[int, tuple[str, str | None, int]]] = {}
    for (path, direction, state, color), count in variants.most_common():
        icon = types.get(path, "icon")
        drawn_state = state or types.get(path, "icon_state", "")
        got = icons.frame(icon, str(drawn_state), direction) if isinstance(icon, str) else None
        if got is None or got[1] != SIZE or got[2] != SIZE:
            report.append((count, path, direction, state, color, None, 0.0, 0.0, False))
            continue
        source = _tint(got[0], dmirender._hex(color or types.get(path, "color")))
        best = best_matches(source, sprites, 1, sprites.recolourable_decals)
        if not best:
            report.append((count, path, direction, state, color, None, 0.0, 0.0, False))
            continue
        _, iou, colour, decal_id, tint = best[0]
        exact = iou >= min_iou and colour >= min_colour
        report.append((count, path, direction, state, color, decal_id, iou, colour, exact))
        if exact and not color:
            # A map-set colour is applied by the converter at placement time;
            # only the class-default look is written into the rule.
            slot = chosen.setdefault((path, state), {})
            if direction not in slot or slot[direction][2] < count:
                slot[direction] = (decal_id, tint, count)

    rules: dict[str, dict] = {}
    for (path, state), by_dir in sorted(chosen.items()):
        colours = {tint for _, tint, _ in by_dir.values()}
        if len(colours) > 1:
            # One rule has one colour; keep the most-placed colour's dirs only.
            keep = max(colours, key=lambda c: sum(n for _, t, n in by_dir.values() if t == c))
            by_dir = {d: v for d, v in by_dir.items() if v[1] == keep}
        tint = next(iter(by_dir.values()))[1]
        answer: dict = {"dirs": {d: v[0] for d, v in sorted(by_dir.items())}}
        if tint:
            answer["color"] = tint
        rule = rules.setdefault(path, {})
        if state:
            rule.setdefault("byState", {})[state] = answer
        else:
            rule.update(answer)
    return rules, report
