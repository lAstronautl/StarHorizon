"""Checks that the converter still does what it was built to do.

Every check here exists because the thing it checks was got wrong at least
once. They run against a tiny map written out below, whose expected output is
worked out by hand, plus the real maps and prototypes of this repo -- so a
prototype renamed upstream, or a chunk format changed by an engine bump, shows
up here rather than in a map nobody can load.
"""

from __future__ import annotations

import base64
import math
import os
import re
import tempfile
from dataclasses import dataclass

import yaml

import dmmparser
import gaspipes
import mappings as mapping_rules
import pipenodes
import protoindex
import ss14map

# A map two tiles wide and four tall, in TGM layout: one block per column,
# rows listed from the top down. Written out in full so the expectations below
# can be checked by eye.
#
#          x=1              x=2                       x=3                x=4
#   y=4    space            hazard stripe facing east, --                 --
#                                 on dark floor
#   y=3    steel floor      catwalk over space          --                --
#   y=2    wall             space                       --                --
#   y=1    steel floor,     space                       steel floor,      steel floor,
#          light on the                                 air alarm mounted disposal pipe bent
#          east wall                                    on the east wall  SOUTHEAST (dir 6)
FIXTURE = '''"aa" = (
/turf/open/space/basic,
/area/space)
"ab" = (
/turf/open/floor/iron,
/area/station/hallway/primary/central)
"ac" = (
/turf/closed/wall,
/area/station/hallway/primary/central)
"ad" = (
/obj/machinery/light/small/directional/east,
/turf/open/floor/iron,
/area/station/hallway/primary/central)
"ae" = (
/obj/effect/turf_decal/stripes/line{
\tdir = 4;
\tcolor = "#74b2d3"
\t},
/turf/open/floor/iron/dark/textured,
/area/station/hallway/primary/central)
"af" = (
/obj/structure/lattice/catwalk,
/turf/open/space/basic,
/area/space)
"ag" = (
/obj/machinery/airalarm/directional/east,
/turf/open/floor/iron,
/area/station/hallway/primary/central)
"ah" = (
/obj/structure/disposalpipe/segment{
\tdir = 6
\t},
/turf/open/floor/iron,
/area/station/hallway/primary/central)

(1,1,1) = {"
aa
ab
ac
ad
"}
(2,1,1) = {"
ae
af
aa
aa
"}
(3,1,1) = {"
ag
"}
(4,1,1) = {"
ah
"}
'''

# What that map has to come out as. Tile coordinates are zero-based, so the
# .dmm cell (1,1) is tile (0,0).
EXPECTED_TILES = {
    (0, 0): "FloorSteel",
    (0, 1): "Plating",       # the wall turf leaves plating under the wall
    (0, 2): "FloorSteel",
    (1, 2): "Lattice",       # a catwalk is an object in SS13 and a tile here
    (1, 3): "FloorDark",     # /iron/dark/textured inherits the /iron/dark rule
}
EXPECTED_ENTITIES = {
    ("WallSolid", 0.5, 1.5): None,
    # Mounted on the wall to its east, so it looks west: -pi/2. A light stays on
    # the room's floor tile -- SS13's own placement.
    ("PoweredSmallLight", 0.5, 0.5): -1.5707963267948966,
    ("Catwalk", 1.5, 2.5): None,
    # An air alarm on the same east wall instead sits ON the wall's tile in
    # SS14 (tile (2,0) -> (3,0), one east of where the .dmm placed it): see
    # EntityRule.on_wall. Confirmed against Resources/Maps/amber.yml, where
    # every AirAlarm/APC/FireAlarm/etc. shares its tile with a wall.
    ("AirAlarm", 3.5, 0.5): -1.5707963267948966,
    # SOUTHEAST (dir 6 = SOUTH|EAST) is BYOND's diagonal-dir trick for "a bend
    # connecting south and east", not a facing -- see EntityRule.by_dir and
    # the comment above /obj/structure/disposalpipe/segment in entities.yml.
    ("DisposalBend", 3.5, 0.5): 1.5707963267948966,
}
EXPECTED_DECAL = ("WarnLineE", 1, 3)
# The fixture's decal carries its own color = "#74b2d3" (no alpha, lowercase),
# overriding the rule's default -- see decal_color_of() in dmm2yml.py.
EXPECTED_DECAL_COLOR = "#74B2D3FF"

MAX_MAPS_SAMPLED = 60


def dmm2yml_module():
    """Imported lazily: dmm2yml imports this module for its `selftest` command."""
    import dmm2yml

    return dmm2yml


@dataclass
class Result:
    name: str
    passed: bool
    detail: str


def _build_fixture(mapping_set, index) -> tuple[ss14map.MapBuilder, object]:
    import dmm2yml

    with tempfile.TemporaryDirectory() as directory:
        path = os.path.join(directory, "fixture.dmm")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(FIXTURE)
        dmm = dmmparser.parse(path)

    template = yaml.safe_load(
        open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "mapping", "grid_template.yml"),
             encoding="utf-8")
    )
    builder = ss14map.MapBuilder(template["map_entity"], template["grid_entity"], "0.0.0")
    survey = dmm2yml.walk(dmm, mapping_set, index, 1, builder, "deterministic")
    return builder, survey


def check_parser() -> Result:
    """The .dmm grid must come out the right way up and the right way round."""
    with tempfile.TemporaryDirectory() as directory:
        path = os.path.join(directory, "fixture.dmm")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(FIXTURE)
        dmm = dmmparser.parse(path)

    problems = []
    if (dmm.width, dmm.height) != (4, 4):
        problems.append(f"size {dmm.width}x{dmm.height}, expected 4x4")

    # Rows are listed top down, so the first row of a block is the highest y.
    if dmm.grid.get((1, 4, 1)) != "aa":
        problems.append("cell (1,4) is not the first row of column 1 -- y axis is flipped")
    if dmm.grid.get((1, 1, 1)) != "ad":
        problems.append("cell (1,1) is not the last row of column 1")
    if dmm.grid.get((2, 3, 1)) != "af":
        problems.append("cell (2,3) wrong -- columns and rows are transposed")

    decal = next(a for a in dmm.definitions["ae"] if a.kind == "decal")
    if decal.vars.get("dir") != 4:
        problems.append(f"dir var parsed as {decal.vars.get('dir')!r}, expected 4")

    bend = next(a for a in dmm.definitions["ah"] if a.kind == "entity")
    if bend.vars.get("dir") != 6:
        problems.append(f"disposal segment dir parsed as {bend.vars.get('dir')!r}, expected 6")

    return Result("parser: geometry and vars", not problems, "; ".join(problems) or "4x4, top-down rows, dir parsed")


def check_rules(mapping_set) -> Result:
    """Exact rules, inherited rules and ignore rules must behave as documented."""
    problems = []

    exact = mapping_set.resolve("/turf/open/floor/iron", "turf")
    if not exact.exact or exact.rule.tile != "FloorSteel":
        problems.append("exact turf lookup failed")

    inherited = mapping_set.resolve("/turf/open/floor/iron/dark/textured", "turf")
    if inherited.rule is None:
        problems.append("inheritance found nothing for /turf/open/floor/iron/dark/textured")
    else:
        if inherited.exact or inherited.matched_path != "/turf/open/floor/iron/dark":
            problems.append(
                f"inheritance picked {inherited.matched_path!r}, expected /turf/open/floor/iron/dark"
            )
        # The longer parent must win over the shorter one.
        if inherited.rule.tile != "FloorDark":
            problems.append("inheritance chose the shorter parent rule")

    if not mapping_set.resolve("/area/station/hallway/primary/central", "entity").skipped:
        problems.append("/area is not being ignored")

    if mapping_set.resolve("/obj/nothing/here/at/all", "entity").rule is not None:
        problems.append("an unknown path resolved to something")

    return Result("rules: exact, inherited, ignored", not problems, "; ".join(problems) or "all four behave")


def check_audit(mapping_set) -> Result:
    """The audit table must tell an exact decal rule from one borrowed off a parent."""
    fixture = (
        '"aa" = (\n/obj/effect/turf_decal/stripes/line{\n\tdir = 1\n\t},\n'
        '/obj/effect/turf_decal/stripes/line/not_a_real_subtype,\n/turf/open/floor/iron,\n/area/station)\n\n'
        '(1,1,1) = {"\naa\n"}\n'
    )
    with tempfile.TemporaryDirectory() as directory:
        path = os.path.join(directory, "fixture.dmm")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(fixture)
        dmm = dmmparser.parse(path)
    status = {row[2]: row[1] for row in dmm2yml_module().audit_map(dmm, mapping_set, [1], {"decal"})}
    problems = []
    if status.get("/obj/effect/turf_decal/stripes/line") != "exact":
        problems.append(f"exact decal reported as {status.get('/obj/effect/turf_decal/stripes/line')!r}")
    if status.get("/obj/effect/turf_decal/stripes/line/not_a_real_subtype") != "inherited":
        problems.append("a decal reusing its parent's rule was not flagged inherited")
    return Result("audit: exact vs inherited decal rules", not problems, "; ".join(problems) or "exact and inherited told apart")


def check_table_skip_is_exact(mapping_set, index) -> Result:
    """A table 'skip' on a parent path must not drop that parent's mapped children."""
    import copy
    local = copy.deepcopy(mapping_set)
    table = {"/obj/effect/turf_decal/stripes": {"dmm_path": "/obj/effect/turf_decal/stripes", "kind": "decal", "ss14_id": "skip"}}
    problems = [f"{p}: {r}" for p, r in dmm2yml_module().apply_table(table, local, index)]
    if not local.resolve("/obj/effect/turf_decal/stripes", "decal").skipped:
        problems.append("the skipped path itself still resolves")
    child = local.resolve("/obj/effect/turf_decal/stripes/line", "decal")
    if child.skipped or child.rule is None:
        problems.append("skipping the parent also dropped its mapped child /stripes/line")
    return Result("table: skip drops only the exact path", not problems, "; ".join(problems) or "parent skipped, mapped child kept")


def check_preview_png() -> Result:
    """preview.py's PNG writer and reader must round-trip an RGBA image exactly."""
    import preview
    width, height = 5, 3
    pixels = bytearray(b"".join(
        bytes((x * 40 + y, y * 70, (x + y) * 20, 255 - x * 30)) for y in range(height) for x in range(width)
    ))
    with tempfile.TemporaryDirectory() as directory:
        path = os.path.join(directory, "rt.png")
        preview.write_png(path, width, height, pixels)
        got_w, got_h, got = preview.read_png(path)
    ok = (got_w, got_h) == (width, height) and got == pixels
    return Result("preview: PNG round-trip", ok, "5x3 RGBA image survives write/read" if ok else "pixels changed")


def check_turf_by_state() -> Result:
    """A turf rule's byState must pick the instance's icon_state answer, else the path's."""
    rule = mapping_rules._parse_turf("/turf/x", {"tile": "FloorSteel", "byState": {"sand": "FloorDesert", "rug": {"tile": "FloorSteel", "entity": "Carpet"}}})
    problems = []
    if rule.for_state("sand").tile != "FloorDesert":
        problems.append("byState sand not applied")
    if rule.for_state("rug").entity != "Carpet":
        problems.append("byState tile+entity answer lost its entity")
    if rule.for_state("other").tile != "FloorSteel" or rule.for_state(None).tile != "FloorSteel":
        problems.append("an unlisted or missing icon_state did not fall back to the path's own tile")
    return Result("turfs: byState follows a per-instance icon_state", not problems, "; ".join(problems) or "listed, unlisted and missing states behave")


def check_exact_decals() -> Result:
    """exact_decals: only a decal's own exact rule draws it; no parent rule, no entity stand-in."""
    ms = mapping_rules.MappingSet()
    ms.exact_decals = True
    ms.decals["/obj/decal/line"] = mapping_rules._parse_decal("/obj/decal/line", {"byState": {"tile1": {"dirs": {1: "TechN"}}}})
    ms.entities["/obj/decal/blood"] = mapping_rules.EntityRule(entities=["PuddleBlood"])
    problems = []
    if ms.resolve("/obj/decal/line/red", "decal").rule is not None:
        problems.append("a child decal inherited its parent's rule")
    if ms.resolve("/obj/decal/blood", "decal").rule is not None:
        problems.append("a decal fell back to an entity stand-in")
    own = ms.resolve("/obj/decal/line", "decal").rule
    if own is None or own.for_state("tile1").ids_for(1) != ["TechN"] or own.for_state(None).ids_for(1):
        problems.append("the exact rule's byState was not honoured (or an unlisted state drew something)")
    return Result("decals: exact_decals draws only verified exact rules", not problems, "; ".join(problems) or "no inheritance, no stand-ins, byState honoured")


def check_orientation(mapping_set) -> Result:
    """`wall` and `dir` must not be confused -- they are 180 degrees apart."""
    problems = []

    mounted = mapping_set.resolve("/obj/machinery/light/small/directional/east", "entity").rule
    if mounted is None:
        problems.append("no rule for a wall-mounted light")
    elif mounted.direction != mapping_rules.WEST:
        problems.append(f"wall:east gave facing {mounted.direction}, expected {mapping_rules.WEST} (west)")

    facing = mapping_set.resolve("/obj/structure/chair/stool/directional/north", "entity").rule
    if facing is None:
        problems.append("no rule for a directional stool")
    elif facing.direction != mapping_rules.NORTH:
        problems.append(f"dir:1 gave facing {facing.direction}, expected {mapping_rules.NORTH}")

    # A directional window/windoor is the border piece its dir names, not a
    # device mounted next to a wall -- confirmed against every /tg/ station
    # map (see the comment in entities.yml). wall: would invert this.
    window = mapping_set.resolve("/obj/structure/window/spawner/directional/east", "entity").rule
    if window is None:
        problems.append("no rule for a directional window")
    elif window.direction != mapping_rules.EAST:
        problems.append(f"directional window east gave facing {window.direction}, expected {mapping_rules.EAST}")

    windoor = mapping_set.resolve("/obj/machinery/door/window/left/directional/east", "entity").rule
    if windoor is None:
        problems.append("no rule for a directional windoor")
    elif windoor.direction != mapping_rules.EAST:
        problems.append(f"directional windoor east gave facing {windoor.direction}, expected {mapping_rules.EAST}")

    # Verified against the wall-mounted machines of Resources/Maps/amber.yml.
    expected = {
        mapping_rules.SOUTH: None,
        mapping_rules.EAST: 1.5707963267948966,
        mapping_rules.NORTH: 3.141592653589793,
        mapping_rules.WEST: -1.5707963267948966,
    }
    for direction, rotation in expected.items():
        if ss14map.rotation_for_dir(direction) != rotation:
            problems.append(f"dir {direction} -> {ss14map.rotation_for_dir(direction)}, expected {rotation}")

    # A camera is the one wall-mounted entity that faces the SAME side as its
    # wall, not the opposite -- confirmed 48/48 clean against Resources/Maps/
    # box.yml (0/11 clean the other way for AirAlarm/APCBasic/FireAlarm on the
    # same map, which confirmed wall: for those instead). entities.yml uses
    # dir: for camera for exactly this reason; wall: would face it backwards.
    camera = mapping_set.resolve("/obj/machinery/camera/directional/north", "entity").rule
    if camera is None:
        problems.append("no rule for a directional camera")
    elif camera.direction != mapping_rules.NORTH:
        problems.append(f"camera directional/north gave facing {camera.direction}, expected {mapping_rules.NORTH} (dir:, not wall:)")

    return Result("orientation: wall vs dir", not problems, "; ".join(problems) or "wall inverts, dir does not")


def check_pixel_direction() -> Result:
    """wall: auto (EntityRule.auto_wall) -- a legacy wall mount whose dir is
    stuck at its default and whose real wall side only shows up in
    pixel_x/pixel_y. Confirmed against this repo's own ruin maps: every
    /obj/structure/mirror instance sits at dir=SOUTH (untouched default)
    while pixel_x/pixel_y visibly differ per instance -- and against
    tgstation's own /obj/proc/get_turfs_to_mount_on(), which locates the wall
    the same way, off pixel_x/pixel_y with the same 16px threshold."""
    dmm2yml = dmm2yml_module()
    problems = []

    cases = [
        ({"pixel_y": 24}, mapping_rules.NORTH, "north push"),
        ({"pixel_y": -24}, mapping_rules.SOUTH, "south push"),
        ({"pixel_x": 24}, mapping_rules.EAST, "east push"),
        ({"pixel_x": -24}, mapping_rules.WEST, "west push"),
        ({"pixel_x": -26, "pixel_y": 8}, mapping_rules.WEST, "larger axis wins when both are set"),
        ({"pixel_x": 8, "pixel_y": 8}, None, "neither axis clears the 16px threshold"),
        ({}, None, "no pixel offset at all"),
    ]
    for extra_vars, expected, description in cases:
        atom = dmmparser.Atom(path="/obj/structure/mirror", vars=dict(extra_vars))
        got = dmm2yml.pixel_direction_of(atom)
        if got != expected:
            problems.append(f"{description}: {extra_vars} -> {got!r}, expected {expected!r}")

    # End to end: a mirror stuck at dir=SOUTH (the bare default -- as every
    # instance on this repo's own ruin maps is) but pushed east by pixel_x
    # must still end up embedded in the EAST wall's tile, facing WEST (away
    # from it) -- not south, and not left floating on the floor tile.
    mapping_set = mapping_rules.MappingSet(
        entities={"/obj/structure/mirror": mapping_rules.EntityRule(
            entities=["Mirror"], auto_wall=True, on_wall=True,
        )}
    )
    fixture = '"aa" = (\n/obj/structure/mirror{\n\tpixel_x = 24\n\t},\n/turf/open/floor/iron,\n/area/station)\n\n(1,1,1) = {"\naa\n"}\n'
    with tempfile.TemporaryDirectory() as directory:
        path = os.path.join(directory, "fixture.dmm")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(fixture)
        dmm = dmmparser.parse(path)

    template = yaml.safe_load(
        open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "mapping", "grid_template.yml"),
             encoding="utf-8")
    )
    builder = ss14map.MapBuilder(template["map_entity"], template["grid_entity"], "0.0.0")
    dmm2yml.walk(dmm, mapping_set, None, 1, builder, "deterministic")

    if len(builder.entities) != 1:
        problems.append(f"expected exactly 1 entity, got {len(builder.entities)}")
    else:
        placed = builder.entities[0]
        if (placed.x, placed.y) != (1.5, 0.5):
            problems.append(f"position {(placed.x, placed.y)}, expected (1.5, 0.5) (shifted onto the east wall's tile)")
        if placed.rotation != ss14map.rotation_for_dir(mapping_rules.WEST):
            problems.append(f"rotation {placed.rotation}, expected facing west (away from the east wall)")

    # Same rule, but no pixel offset at all -- pixel_direction_of() returns
    # None, so the only information left is the atom's own dir (SOUTH, the
    # bare BYOND default). That's already a facing, not a wall side: it must
    # come through unchanged, not get inverted a second time into NORTH.
    fixture_no_offset = '"aa" = (\n/obj/structure/mirror,\n/turf/open/floor/iron,\n/area/station)\n\n(1,1,1) = {"\naa\n"}\n'
    with tempfile.TemporaryDirectory() as directory:
        path = os.path.join(directory, "fixture.dmm")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(fixture_no_offset)
        dmm = dmmparser.parse(path)
    builder = ss14map.MapBuilder(template["map_entity"], template["grid_entity"], "0.0.0")
    dmm2yml.walk(dmm, mapping_set, None, 1, builder, "deterministic")

    if len(builder.entities) != 1:
        problems.append(f"no-offset case: expected exactly 1 entity, got {len(builder.entities)}")
    else:
        placed = builder.entities[0]
        if (placed.x, placed.y) != (0.5, 1.5):
            problems.append(f"no-offset case: position {(placed.x, placed.y)}, expected (0.5, 1.5) (shifted onto the north wall's tile)")
        if placed.rotation != ss14map.rotation_for_dir(mapping_rules.SOUTH):
            problems.append(f"no-offset case: rotation {placed.rotation}, expected facing south (the atom's own default dir, unchanged)")

    return Result(
        "orientation: wall: auto derives the wall side from pixel_x/pixel_y",
        not problems,
        "; ".join(problems) or f"{len(cases)} pixel_direction_of cases, plus two end-to-end mirror placements",
    )


def check_stopgap_tile(index) -> Result:
    """A turf matched by an ignore rule must still get a floor -- Plating,
    not nothing. Leaving the cell unwritten defaults it to Space (tilemap id
    0), turning a floor a human deliberately chose not to translate into a
    hole that leaks atmosphere and drops anything standing on it. A skipped
    *entity* must not get this treatment -- only the turf under it decides
    what the tile is."""
    dmm2yml = dmm2yml_module()
    problems = []

    mapping_set = mapping_rules.MappingSet(
        turfs={"/turf/open/floor/iron": mapping_rules.TurfRule(tile="FloorSteel", entity=None)},
        entities={},
        ignore=["/turf/open/floor/unmappable_test_stub", "/obj/item/unmappable_test_item"],
    )
    fixture = (
        '"aa" = (\n/turf/open/floor/unmappable_test_stub,\n/area/station)\n'
        '"ab" = (\n/obj/item/unmappable_test_item,\n/turf/open/floor/iron,\n/area/station)\n\n'
        '(1,1,1) = {"\naa\n"}\n(2,1,1) = {"\nab\n"}\n'
    )
    with tempfile.TemporaryDirectory() as directory:
        path = os.path.join(directory, "fixture.dmm")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(fixture)
        dmm = dmmparser.parse(path)

    template = yaml.safe_load(
        open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "mapping", "grid_template.yml"),
             encoding="utf-8")
    )
    builder = ss14map.MapBuilder(template["map_entity"], template["grid_entity"], "0.0.0")
    survey = dmm2yml.walk(dmm, mapping_set, index, 1, builder, "deterministic")

    tiles = {position: tile_id for position, (tile_id, _, _) in builder.tiles.items()}
    if tiles.get((0, 0)) != dmm2yml.FALLBACK_TURF_TILE:
        problems.append(f"skipped turf at (0,0): {tiles.get((0, 0))!r}, expected {dmm2yml.FALLBACK_TURF_TILE!r}")
    if tiles.get((1, 0)) != "FloorSteel":
        problems.append(f"skipped entity must not disturb its own resolvable turf: {tiles.get((1, 0))!r}, expected 'FloorSteel'")
    if survey.skipped_count != 2:
        problems.append(f"skipped_count {survey.skipped_count}, expected 2 (one turf, one entity)")
    if survey.stopgap_count != 1:
        problems.append(f"stopgap_count {survey.stopgap_count}, expected 1 (the turf only, not the entity)")

    return Result(
        "turfs: a skipped turf is covered with a stopgap tile, not left as a hole",
        not problems,
        "; ".join(problems) or "skipped turf -> Plating; skipped entity leaves its own turf alone",
    )


def check_decal_corners(mapping_set) -> Result:
    """A corner decal's dir names the edge it touches, not the quadrant its
    accent sits in -- those are diagonally opposite. See the comment at the
    top of decals.yml: confirmed by pixel-quadrant measurement on both
    tgstation's icons/turf/decals.dmi and this repo's decal RSIs, across four
    independent corner-decal families."""
    problems = []

    expected = {1: "NW", 2: "SE", 4: "NE", 8: "SW"}
    families = [
        ("/obj/effect/turf_decal/stripes/corner", "WarnCorner"),
        ("/obj/effect/turf_decal/siding/corner", "MiniTileCornerOverlay"),
        ("/obj/effect/turf_decal/trimline/blue/corner", "BrickCornerOverlay"),
    ]
    for path, prefix in families:
        rule = mapping_set.resolve(path, "decal").rule
        if rule is None or not getattr(rule, "dirs", None):
            problems.append(f"{path}: no direction-keyed decal rule")
            continue
        for direction, suffix in expected.items():
            got = rule.dirs.get(direction)
            want = f"{prefix}{suffix}"
            if got != want:
                problems.append(f"{path} dir {direction}: {got}, expected {want}")

    # A diagonal dir on /stripes/line means something different: BYOND names
    # the two edges the double-edge picture borders directly (dir 5 =
    # NORTH|EAST = the top and right edges = WarnCornerNE), no diagonal-flip
    # involved -- unlike the plain-cardinal /stripes/corner case above. Mixing
    # the two conventions up would point every diagonal /stripes/line at the
    # wrong corner.
    diagonal_expected = {5: "NE", 6: "SE", 9: "NW", 10: "SW"}
    rule = mapping_set.resolve("/obj/effect/turf_decal/stripes/line", "decal").rule
    if rule is None or not getattr(rule, "dirs", None):
        problems.append("/obj/effect/turf_decal/stripes/line: no direction-keyed decal rule")
    else:
        for direction, suffix in diagonal_expected.items():
            got = rule.dirs.get(direction)
            want = f"WarnCorner{suffix}"
            if got != want:
                problems.append(f"/obj/effect/turf_decal/stripes/line dir {direction}: {got}, expected {want}")

    return Result(
        "decals: corner accents match their quadrant",
        not problems,
        "; ".join(problems) or "N->NW, S->SE, E->NE, W->SW; diagonal line dirs -> matching corner, unflipped",
    )


_DECAL_ID_LINE = re.compile(r"^\s*id:\s*(\S+)")
_DECAL_STATE_LINE = re.compile(r"^\s*state:\s*(\S+)")


def _decal_sprite_states(prototypes_dir: str) -> dict[str, str]:
    """id -> sprite state, read straight from Resources/Prototypes/Decals.

    Not the id's own name -- what it actually renders. WarnLineN and friends
    have historically had these disagree (see check_decal_line_edges).
    """
    states: dict[str, str] = {}
    decals_dir = os.path.join(prototypes_dir, "Decals")
    if not os.path.isdir(decals_dir):
        return states
    for root, _, files in os.walk(decals_dir):
        for name in files:
            if not name.endswith((".yml", ".yaml")):
                continue
            pending_id = None
            with open(os.path.join(root, name), encoding="utf-8-sig") as handle:
                for line in handle:
                    if (m := _DECAL_ID_LINE.match(line)) is not None:
                        pending_id = m.group(1)
                        continue
                    if pending_id and (m := _DECAL_STATE_LINE.match(line)) is not None:
                        states[pending_id] = m.group(1)
                        pending_id = None
    return states


def check_decal_line_edges(mapping_set, prototypes_dir) -> Result:
    """A straight-line decal's chosen id must actually render on the edge its
    BYOND dir names -- checked against the id's real sprite state, not its
    name. Resources/Prototypes/Decals/markings.yml has a standing bug where
    WarnLineN/S/W each point at a DIFFERENT one's sprite (only WarnLineE is
    wired to itself); decals.yml compensates by picking whichever id's
    *current* sprite state is actually correct for each edge. This check
    would catch either direction going wrong again: someone "fixing" the
    seemingly-mismatched ids in decals.yml back to the obvious N/S/E/W
    reading, or upstream fixing the prototype file out from under the
    compensation."""
    states = _decal_sprite_states(prototypes_dir)
    if not states:
        return Result("decals: line edges match their sprite", False, "could not read Resources/Prototypes/Decals")

    problems = []
    wanted_suffix = {1: "_n", 2: "_s", 4: "_e", 8: "_w"}
    families = [
        "/obj/effect/turf_decal",
        "/obj/effect/turf_decal/stripes/line",
        "/obj/effect/turf_decal/stripes",
        "/obj/effect/turf_decal/stripes/asteroid/line",
    ]
    for path in families:
        rule = mapping_set.resolve(path, "decal").rule
        if rule is None or not getattr(rule, "dirs", None):
            problems.append(f"{path}: no direction-keyed decal rule")
            continue
        for direction, suffix in wanted_suffix.items():
            decal_id = rule.dirs.get(direction)
            if decal_id is None:
                problems.append(f"{path} dir {direction}: no id")
                continue
            state = states.get(decal_id)
            if state is None:
                problems.append(f"{path} dir {direction}: {decal_id} has no known sprite state")
            elif not state.endswith(suffix):
                problems.append(f"{path} dir {direction}: {decal_id} renders {state!r}, wanted one ending {suffix!r}")

    return Result(
        "decals: line edges match their sprite",
        not problems,
        "; ".join(problems) or "N/S/E/W line ids each checked against their real sprite state, not their name",
    )


def check_decal_color_override() -> Result:
    """A decal atom's own ``color =`` var must win over the rule's default.

    A mapper who recolors one specific decal instance in the .dmm (rather
    than accepting the mapping table's default color for that path) had that
    override silently discarded -- every instance of a path rendered in the
    same static color regardless of what the map actually said. See
    decal_color_of() in dmm2yml.py."""
    dmm2yml = dmm2yml_module()
    problems = []
    default_rule = mapping_rules.DecalRule(decal_id="Foo", color="#123456AB")

    cases = [
        (None, "#123456AB", "no color var falls back to the rule default"),
        ("#74b2d3", "#74B2D3FF", "6-digit hex, lowercase, no leading '#' worth normalizing"),
        ("74b2d3", "#74B2D3FF", "6-digit hex without a leading '#' at all"),
        ("#74B2D3AA", "#74B2D3AA", "8-digit hex already carries its own alpha"),
        ("red", "#123456AB", "a named BYOND color is not guessed at, falls back"),
        ("rgb(116,178,211)", "#123456AB", "an rgb() call is not parsed, falls back"),
    ]
    for raw, expected, description in cases:
        atom = dmmparser.Atom(path="/obj/effect/turf_decal/stripes/line", vars={} if raw is None else {"color": raw})
        got = dmm2yml.decal_color_of(atom, default_rule)
        if got != expected:
            problems.append(f"{description}: color={raw!r} -> {got!r}, expected {expected!r}")

    return Result(
        "decals: per-instance color= overrides the rule default",
        not problems,
        "; ".join(problems) or f"{len(cases)} cases: hex overrides win, unparseable values fall back",
    )


def check_merge_table(index) -> Result:
    """merge_table must split a combined 'Tile+Entity' turf answer, not write it
    back as one string. _parse_turf only ever splits a *dict* rule -- a plain
    string is taken whole as a tile id, so writing 'FloorSteel+WallSolid'
    verbatim silently turns into a nonexistent tile on the next load, with the
    wall entity dropped entirely. apply_table (used for a one-off convert)
    already split this correctly; merge_table (used to persist the same
    answer) did not."""
    dmm2yml = dmm2yml_module()
    problems = []

    with tempfile.TemporaryDirectory() as directory:
        for name in ("turfs.yml", "decals.yml", "entities.yml", "ignore.yml"):
            open(os.path.join(directory, name), "w", encoding="utf-8").close()

        table = {
            "/turf/open/floor/test_combo": {
                "dmm_path": "/turf/open/floor/test_combo", "kind": "turf",
                "ss14_id": "FloorSteel+WallSolid", "color": "",
            },
            "/turf/open/floor/test_plain": {
                "dmm_path": "/turf/open/floor/test_plain", "kind": "turf",
                "ss14_id": "FloorSteel", "color": "",
            },
        }
        dmm2yml.merge_table(table, directory, index, lambda *a: None)
        reloaded = mapping_rules.load(directory)

        combo = reloaded.turfs.get("/turf/open/floor/test_combo")
        if combo is None:
            problems.append("combined tile+entity answer did not round-trip at all")
        else:
            if combo.tile != "FloorSteel":
                problems.append(f"combined answer: tile={combo.tile!r}, expected 'FloorSteel'")
            if combo.entity != "WallSolid":
                problems.append(f"combined answer: entity={combo.entity!r}, expected 'WallSolid' (dropped?)")

        plain = reloaded.turfs.get("/turf/open/floor/test_plain")
        if plain is None or plain.tile != "FloorSteel":
            problems.append(f"plain tile answer round-tripped as {plain!r}, expected tile='FloorSteel'")

        # A skip must be an exact rule (an ignore.yml prefix would drop mapped
        # children too), and merging the same table twice must not write a
        # duplicate key the loader then refuses.
        skip_table = {
            "/obj/item/test_parent": {"dmm_path": "/obj/item/test_parent", "kind": "entity", "ss14_id": "skip", "color": ""},
            "/obj/item/test_parent/child": {"dmm_path": "/obj/item/test_parent/child", "kind": "entity", "ss14_id": "Crowbar", "color": ""},
        }
        dmm2yml.merge_table(skip_table, directory, index, lambda *a: None)
        dmm2yml.merge_table(skip_table, directory, index, lambda *a: None)
        try:
            again = mapping_rules.load(directory)
        except Exception as error:
            problems.append(f"merging twice broke the dictionary: {error}")
        else:
            if again.ignore:
                problems.append("a skip answer was written to ignore.yml as a prefix")
            if not again.resolve("/obj/item/test_parent", "entity").skipped and again.resolve("/obj/item/test_parent", "entity").rule.entities:
                problems.append("the skipped path still resolves to something")
            child = again.resolve("/obj/item/test_parent/child", "entity")
            if child.rule is None or child.rule.entities != ["Crowbar"]:
                problems.append("skipping a parent dropped its mapped child")

    return Result(
        "merge_table: combined tile+entity turf answers split correctly",
        not problems,
        "; ".join(problems) or "'Tile+Entity' and plain 'Tile' both round-trip through merge_table",
    )


def check_dictionaries(mapping_set, index) -> Result:
    """Every id the shipped mapping files name must still exist."""
    problems = []

    for path, rule in mapping_set.turfs.items():
        for state, variant in [("", rule)] + list(rule.by_state.items()):
            where = f"{path} byState {state}" if state else path
            if variant.tile and not index.has(protoindex.TILE, variant.tile):
                problems.append(f"{where}: no tile {variant.tile}")
            if variant.entity and not index.has(protoindex.ENTITY, variant.entity):
                problems.append(f"{where}: no entity {variant.entity}")

    for path, rule in mapping_set.decals.items():
        ids = set()
        for variant in [rule] + list(rule.by_state.values()):
            ids |= set(variant.dirs.values()) | set(variant.ids)
            if variant.decal_id:
                ids.add(variant.decal_id)
        for decal_id in sorted(ids):
            if not index.has(protoindex.DECAL, decal_id):
                problems.append(f"{path}: no decal {decal_id}")

    for path, rule in mapping_set.entities.items():
        if rule.tile and not index.has(protoindex.TILE, rule.tile):
            problems.append(f"{path}: no tile {rule.tile}")
        for entity in rule.entities:
            if not index.has(protoindex.ENTITY, entity):
                problems.append(f"{path}: no entity {entity}")
        for dmm_dir, variant in rule.by_dir.items():
            for entity in variant.entities:
                if not index.has(protoindex.ENTITY, entity):
                    problems.append(f"{path}: byDir[{dmm_dir}]: no entity {entity}")

    counted = len(mapping_set.turfs) + len(mapping_set.decals) + len(mapping_set.entities)
    detail = "; ".join(problems[:5]) if problems else f"{counted} rules, every id exists"
    if len(problems) > 5:
        detail += f" (and {len(problems) - 5} more)"
    return Result("dictionaries: ids resolve", not problems, detail)


def check_ignore_does_not_swallow_mappings(mapping_set) -> Result:
    """An ignore.yml prefix must not sit above a real mapping.

    is_ignored() matches by path prefix and is checked before turfs.yml/
    entities.yml/decals.yml are ever consulted (see MappingSet.resolve). A
    "bare type is itself a bug" entry like /obj/machinery/vending silently
    swallows every one of its own mapped children -- /obj/machinery/
    vending/cola and every other real vending machine -- if it sits in
    ignore.yml at the same time. This happened for real: /turf/open/misc
    and /turf/open/floor/mineral swallowed their entire mapped families,
    and nine bare object paths (vending, storage/belt, coin, urinal,
    trash/can, chem_heater, conveyor_switch, processor, sign/departments/
    evac) swallowed dozens of real entities.yml mappings, some pre-dating
    this converter's own history. Only 20/20 selftest checks passed the
    whole time because a wrongly-*skipped* path never shows up as
    *unresolved* -- this check is the only thing that would have caught
    it.

    An exact duplicate (the same path in both ignore.yml and a mapping
    file) is the same bug at depth zero, and happened for real too:
    /obj/item/pai_card and /obj/item/wallframe/camera each had a mapping
    silently dead because a later ignore.yml entry for the identical path
    was added without removing it -- so this also flags path == prefix,
    not just a strict descendant."""
    mapped_paths = list(mapping_set.turfs) + list(mapping_set.entities) + list(mapping_set.decals)
    problems = []
    for prefix in mapping_set.ignore:
        for path in mapped_paths:
            if path == prefix or path.startswith(prefix + "/"):
                problems.append(f"ignore {prefix!r} swallows the mapping at {path!r}")

    detail = "; ".join(problems[:5]) if problems else f"{len(mapping_set.ignore)} ignore prefixes, none swallow a mapped path"
    if len(problems) > 5:
        detail += f" (and {len(problems) - 5} more)"
    return Result("ignore.yml: no prefix swallows a real mapping", not problems, detail)


def check_conversion(mapping_set, index) -> Result:
    """The fixture must convert to exactly the map worked out by hand."""
    builder, survey = _build_fixture(mapping_set, index)
    problems = []

    tiles = {position: tile_id for position, (tile_id, _, _) in builder.tiles.items()}
    for position, expected in EXPECTED_TILES.items():
        if tiles.get(position) != expected:
            problems.append(f"tile {position}: {tiles.get(position)!r}, expected {expected!r}")

    placed = {(e.proto, e.x, e.y): e.rotation for e in builder.entities}
    for key, rotation in EXPECTED_ENTITIES.items():
        if key not in placed:
            problems.append(f"missing entity {key[0]} at {key[1]},{key[2]}")
        elif placed[key] != rotation:
            problems.append(f"{key[0]}: rot {placed[key]}, expected {rotation}")

    decal_id, decal_x, decal_y = EXPECTED_DECAL
    matches = [
        node
        for node, positions in builder.decals.items()
        if node.decal_id == decal_id and (decal_x, decal_y) in positions
    ]
    if not matches:
        problems.append(f"decal {decal_id} missing at {decal_x},{decal_y}")
    elif matches[0].color != EXPECTED_DECAL_COLOR:
        problems.append(f"decal {decal_id} color {matches[0].color!r}, expected {EXPECTED_DECAL_COLOR!r} (its own color= var, not the rule default)")

    if survey.unresolved:
        problems.append(f"unexpected unresolved paths: {sorted(survey.unresolved)}")

    return Result("conversion: fixture map", not problems, "; ".join(problems) or "tiles, entities, rotation, decal")


def check_rendering(mapping_set, index) -> Result:
    """The rendered document must be loadable YAML with the right shape."""
    builder, _ = _build_fixture(mapping_set, index)
    text = builder.render()
    problems = []

    class Loader(yaml.SafeLoader):
        pass

    # SS14 uses !type: tags that plain YAML does not know; they are not ours to
    # interpret, only to preserve.
    Loader.add_multi_constructor("!type:", lambda loader, suffix, node: None)

    try:
        document = yaml.load(text, Loader=Loader)
    except yaml.YAMLError as error:
        return Result("rendering: valid map document", False, f"output is not valid YAML: {error}")

    if document["meta"]["format"] != ss14map.MAP_FORMAT:
        problems.append(f"format {document['meta']['format']}, expected {ss14map.MAP_FORMAT}")
    if document["tilemap"].get(0) != ss14map.SPACE_TILE:
        problems.append("tile id 0 is not Space")
    if document["maps"] != [ss14map.MAP_ENTITY_UID] or document["grids"] != [ss14map.GRID_ENTITY_UID]:
        problems.append("maps/grids do not point at the map and grid entities")

    grid = document["entities"][0]["entities"][1]["components"]
    types = [component["type"] for component in grid]
    for required in ("MapGrid", "DecalGrid", "Transform", "MetaData"):
        if required not in types:
            problems.append(f"grid entity has no {required}")

    uids = [
        entity["uid"]
        for group in document["entities"]
        for entity in group["entities"]
    ]
    if len(uids) != len(set(uids)):
        problems.append("duplicate entity uids")

    return Result("rendering: valid map document", not problems, "; ".join(problems) or f"{len(uids)} entities, uids unique")


def check_chunk_roundtrip(repo_root: str) -> Result:
    """Re-encoding a chunk from a real map must reproduce it byte for byte."""
    maps_dir = os.path.join(repo_root, "Resources", "Maps")
    checked = failed = 0
    sampled = 0

    for root, _, files in os.walk(maps_dir):
        for name in sorted(files):
            if not name.endswith(".yml") or sampled >= MAX_MAPS_SAMPLED:
                continue
            with open(os.path.join(root, name), encoding="utf-8") as handle:
                text = handle.read()
            if "version: 7" not in text:
                continue  # older chunks use a shorter record
            sampled += 1
            for encoded in re.findall(r"tiles: ([A-Za-z0-9+/=]+)\n", text)[:50]:
                try:
                    tiles = ss14map.decode_chunk(encoded)
                except ValueError:
                    continue
                buffer = bytearray(len(tiles) * ss14map.TILE_RECORD.size)
                for position, record in enumerate(tiles):
                    ss14map.TILE_RECORD.pack_into(buffer, position * ss14map.TILE_RECORD.size, *record)
                checked += 1
                if base64.b64encode(bytes(buffer)).decode("ascii") != encoded:
                    failed += 1

    if not checked:
        return Result("chunks: round-trip vs repo maps", False, "no format-7 chunks found to check")
    return Result(
        "chunks: round-trip vs repo maps",
        failed == 0,
        f"{checked - failed}/{checked} byte-identical across {sampled} maps",
    )


def check_chunk_indexing() -> Result:
    """A tile must land in the cell it was put in, carrying all of its fields.

    Both halves matter. The cells catch an index or offset mistake; the variant
    and rotationMirroring catch a field being dropped on the way out, which is
    exactly what happened when the last byte of the record was assumed to be
    padding and 29 of this repo's chunks stopped matching.
    """
    builder = ss14map.MapBuilder("- type: MetaData", "- type: MetaData", "0.0.0")
    # position -> (variant, rotationMirroring)
    probes = {
        (0, 0): (0, 0),
        (15, 15): (1, 3),
        (16, 0): (2, 7),
        (-1, -1): (3, 1),
        (-16, 5): (1, 5),
        (3, 9): (2, 0),
    }
    for (x, y), (variant, rotation) in probes.items():
        builder.set_tile(x, y, "Plating", variant, rotation)

    tilemap = builder.build_tilemap()
    names = {number: name for name, number in tilemap.items()}
    decoded = {}
    for (chunk_x, chunk_y), encoded in builder._encode_chunks(tilemap).items():
        for index, (type_id, _, variant, rotation) in enumerate(ss14map.decode_chunk(encoded)):
            if type_id:
                x = chunk_x * ss14map.CHUNK_SIZE + index % ss14map.CHUNK_SIZE
                y = chunk_y * ss14map.CHUNK_SIZE + index // ss14map.CHUNK_SIZE
                decoded[(x, y)] = (variant, rotation)

    if decoded != probes:
        misplaced = sorted(set(probes) ^ set(decoded))
        if misplaced:
            return Result("chunks: cell indexing", False, f"cells in the wrong place: {misplaced[:6]}")
        wrong = [f"{p}: {decoded[p]} != {probes[p]}" for p in probes if decoded[p] != probes[p]]
        return Result("chunks: cell indexing", False, f"fields lost: {'; '.join(wrong[:4])}")
    return Result("chunks: cell indexing", True, f"{len(probes)} probes, negative chunks, variant and rotation kept")


def _bare_components_in(text: str) -> set[str]:
    """Component names written with no fields under them."""
    lines = text.split("\n")
    bare = set()
    for index, line in enumerate(lines):
        match = re.match(r"^(\s*)- type: (\w+)\s*$", line)
        if match is None:
            continue
        indent = len(match.group(1))
        following = lines[index + 1] if index + 1 < len(lines) else ""
        has_fields = following.strip() and (len(following) - len(following.lstrip())) > indent
        if not has_fields:
            bare.add(match.group(2))
    return bare


def check_template_components(repo_root: str, mapping_dir: str) -> Result:
    """Every component the grid template writes bare must survive being written bare.

    A component with a custom serializer can require fields that look optional.
    `GridAtmosphere` is one: written with no data it throws on load, because
    TileAtmosCollectionSerializer falls back to format 1 and demands a `tiles`
    key. The maps already in this repo are the evidence for what is safe -- if
    none of them ever writes a component bare, neither should we.
    """
    with open(os.path.join(mapping_dir, "grid_template.yml"), encoding="utf-8") as handle:
        template = yaml.safe_load(handle)

    wanted = _bare_components_in(template["map_entity"]) | _bare_components_in(template["grid_entity"])
    if not wanted:
        return Result("template: components load bare", True, "template writes no bare components")

    bare_in_maps: set[str] = set()
    seen_at_all: set[str] = set()
    maps_dir = os.path.join(repo_root, "Resources", "Maps")
    for root, _, files in os.walk(maps_dir):
        for name in files:
            if not name.endswith(".yml"):
                continue
            with open(os.path.join(root, name), encoding="utf-8") as handle:
                text = handle.read()
            bare_in_maps |= _bare_components_in(text)
            seen_at_all |= set(re.findall(r"^\s*- type: (\w+)", text, re.M))

    # Only judge components the repo's own maps actually use; anything else we
    # have no evidence about either way.
    risky = sorted(name for name in wanted & seen_at_all if name not in bare_in_maps)
    if risky:
        return Result(
            "template: components load bare",
            False,
            f"never written bare by any map in this repo, so probably needs data: {', '.join(risky)}",
        )
    return Result("template: components load bare", True, f"{len(wanted)} bare components, all seen bare in real maps")


def check_no_empty_chunks(mapping_set, index) -> Result:
    """Chunks holding nothing but Space must not be written at all.

    Space is a tile like any other in the mapping tables, so a map with a lot of
    it -- a station sitting in the middle of a 255x255 .dmm -- fills chunk after
    chunk with pure Space. The engine loads every one of them and warns about it;
    converting MetaStation once produced 143 such chunks out of 256.
    """
    builder = ss14map.MapBuilder("- type: MetaData", "- type: MetaData", "0.0.0")
    builder.set_tile(0, 0, "Plating")
    # Far enough away to land in a chunk of its own, and made of nothing.
    for offset in range(4):
        builder.set_tile(100 + offset, 100, ss14map.SPACE_TILE)

    tilemap = builder.build_tilemap()
    encoded = builder._encode_chunks(tilemap)
    empty = [
        key for key, chunk in encoded.items()
        if all(record[0] == 0 for record in ss14map.decode_chunk(chunk))
    ]
    if empty:
        return Result(
            "chunks: no empty chunks",
            False,
            f"{len(empty)} of {len(encoded)} chunks hold nothing but Space: {sorted(empty)}",
        )
    if not encoded:
        return Result("chunks: no empty chunks", False, "no chunks written at all")
    return Result("chunks: no empty chunks", True, f"{len(encoded)} chunk(s) written, the all-Space one dropped")


def check_problem_reporting(mapping_set, index) -> Result:
    """A path with no decision must be reported once, not once per code path.

    Applying the table complains that a row is blank; walking the map then
    complains that the same path has no rule. Both are true and both are the
    same problem, and adding the lists together told people 4051 paths needed
    attention when 2026 did.
    """
    paths = [
        "/obj/nothing/one",
        "/obj/nothing/two",
        "/obj/nothing/three",
    ]
    table = {path: {"dmm_path": path, "kind": "entity", "ss14_id": "", "color": ""} for path in paths}

    dmm2yml = dmm2yml_module()
    fresh = mapping_rules.load(os.path.join(os.path.dirname(os.path.abspath(__file__)), "mapping"))
    problems = dmm2yml.apply_table(table, fresh, index)

    # The same paths, now as if the walk had also found them unresolved.
    survey = dmm2yml.Survey()
    for number, path in enumerate(paths):
        survey.note_unresolved(path, "entity", number, number, {})
    problems += dmm2yml.collect_problems(survey)

    lines = dmm2yml.format_problems(problems)
    reported = [line.split(":", 1)[0] for line in lines]

    if len(reported) != len(set(reported)):
        duplicated = sorted({p for p in reported if reported.count(p) > 1})
        return Result("problems: one line per path", False, f"reported twice: {duplicated}")
    if sorted(reported) != sorted(paths):
        return Result("problems: one line per path", False, f"reported {sorted(reported)}, expected {sorted(paths)}")
    return Result("problems: one line per path", True, f"{len(paths)} unresolved paths, {len(lines)} lines")


def check_protoindex_indentation() -> Result:
    """The prototype scanner must not assume every list starts at column 0.

    Every prototype file in this repo opens its list at column 0 except one --
    Entities/Structures/Furniture/sink.yml indents the whole thing by two
    spaces, which is valid YAML (a top-level sequence only needs consistent
    indentation) but made every entity in that file invisible to the index,
    Sink included, until the scanner tracked each type marker's own indent
    instead of assuming two spaces from the left margin.
    """
    sample = (
        "  - type: entity\n"
        "    id: IndentedWidget\n"
        "    name: indented widget\n"
        "  - type: entity\n"
        "    id: IndentedAbstractWidget\n"
        "    abstract: true\n"
    )
    with tempfile.TemporaryDirectory() as directory:
        os.makedirs(os.path.join(directory, "sub"))
        with open(os.path.join(directory, "sub", "indented.yml"), "w", encoding="utf-8") as handle:
            handle.write(sample)
        index = protoindex.build(directory)

    problems = []
    if not index.has(protoindex.ENTITY, "IndentedWidget"):
        problems.append("a concrete entity in an indented list was not found")
    if "IndentedAbstractWidget" in index.entities:
        problems.append("an abstract entity in an indented list was not excluded")

    return Result(
        "dictionaries: indented prototype lists",
        not problems,
        "; ".join(problems) or "an indented '- type: entity' list still parses",
    )


def check_protoindex_trailing_comments() -> Result:
    """A trailing '# comment' on an id: line must not become part of the id.

    Found while mapping /obj/item/toy/plush/lizard_plushie: tgstation's own
    plushies.yml writes 'id: PlushieLizard #Weh!' -- a bare inline comment,
    valid YAML, common throughout Resources/Prototypes (242 occurrences).
    FIELD_LINE captured everything after the colon verbatim, so the indexed
    id became "PlushieLizard #Weh!" and index.has(ENTITY, "PlushieLizard")
    came back False even though the entity is real and non-abstract --
    the same failure shape as the indented-list bug above, just on the
    value side of the field instead of the indent.
    """
    sample = (
        "- type: entity\n"
        "  id: CommentedWidget #Weh!\n"
        "  name: commented widget\n"
        "- type: entity\n"
        "  id: CommentedAbstractWidget\n"
        "  abstract: true # not placeable\n"
    )
    with tempfile.TemporaryDirectory() as directory:
        with open(os.path.join(directory, "commented.yml"), "w", encoding="utf-8") as handle:
            handle.write(sample)
        index = protoindex.build(directory)

    problems = []
    if not index.has(protoindex.ENTITY, "CommentedWidget"):
        problems.append("an id: line with a trailing comment was not found")
    if "CommentedAbstractWidget" in index.entities:
        problems.append("an abstract: true with a trailing comment was not excluded")

    return Result(
        "dictionaries: trailing comments on id/abstract lines",
        not problems,
        "; ".join(problems) or "a trailing '# comment' on id/abstract lines is stripped",
    )


def check_entity_name_quoting() -> Result:
    """A MetaData name with YAML-special characters must not corrupt the map.

    "Danger: Conveyor Access" -- a real name from a converted map -- written out
    unquoted turns `name: Danger: Conveyor Access` into a nested mapping as far
    as a YAML parser is concerned, and the whole file stops loading. Converting
    MetaStation.dmm is what surfaced this; the fixture map has no named entity
    dangerous enough to catch it on its own.
    """
    builder = ss14map.MapBuilder("- type: MetaData", "- type: MetaData", "0.0.0")
    tricky = {
        "plain": "fancy table",
        "colon": "Danger: Conveyor Access",
        "apostrophe": "O'Brien's Locker",
        "hash": "#1 Fan Club",
    }
    for name in tricky.values():
        builder.add_entity("Table", 0.5, 0.5, name=name)

    document = builder.render()
    try:
        parsed = yaml.safe_load(document)
    except yaml.YAMLError as error:
        return Result("rendering: entity names quote safely", False, f"output is not valid YAML: {error}")

    got_names = {
        c["name"]
        for group in parsed["entities"]
        if group["proto"] == "Table"
        for entity in group["entities"]
        for c in entity["components"]
        if c["type"] == "MetaData" and "name" in c
    }
    missing = set(tricky.values()) - got_names
    if missing:
        return Result("rendering: entity names quote safely", False, f"names lost or mangled: {sorted(missing)}")
    return Result("rendering: entity names quote safely", True, f"{len(tricky)} tricky names round-trip")


def check_gas_pipe_autofit(mapping_set, index, prototypes_dir) -> Result:
    """A /smart gas pipe run must auto-fit from real tile adjacency, including
    bending toward a placed device's own open port -- see gaspipes.py/
    pipefitting.py/pipenodes.py and dmm2yml.walk()'s pipe interception.

    Fixture is an L-shaped supply-colour run on tg layer 1: one leg a bare
    pipe-to-pipe straight, the other ending one tile short of a vent pump (a
    real NodeContainer device, dir=SOUTH, also on layer 1) instead of another
    pipe -- so this checks device_ports registration and rotation too, not
    just pipe-to-pipe fitting (already covered on its own by pipefitting.
    py's own test suite). A second case swaps that vent for a *bare* one
    (tg's default layer 3, mismatched against the still-layer-1 pipe) and
    checks the opposite: no bend, no borrowed colour -- device_ports itself
    carries no layer information, so every fitting pass used to see every
    device regardless of its real layer, letting two differently-layered
    runs both bend into (and look fused at) the same device; see place_gas_
    pipes()'s own docstring for the reported case this came from.

    Also checks that a vent gets its own AtmosPipeLayers override from its
    *own* tg path (gaspipes.device_piping_layer), never from whichever pipe
    colour happens to be its nearest neighbour -- and that AtmosPipeColor,
    purely cosmetic on this engine, is only ever borrowed from a run that is
    actually on that same, already-known-correct layer -- see _tag_devices()
    and _device_color()'s own docstrings for why.

    A further, standalone case checks that an unmapped tg layer is dropped,
    not silently placed into whichever slot happens to be free. A last one
    checks gaspipes.parse_gas_pipe_path's shape coverage directly: bridge_pipe
    and layer_manifold parse (folded into the ordinary same-colour/layer
    run -- see that module's docstring for why there is nothing more faithful
    a static conversion could do), multiz does not (no SS14 destination
    exists at all -- a different kind of gap, see ignore.yml's comment).
    """
    dmm2yml = dmm2yml_module()
    problems = []

    for path, want_shape in (
        ("/obj/machinery/atmospherics/pipe/bridge_pipe/supply/layer2", "bridge_pipe"),
        ("/obj/machinery/atmospherics/pipe/layer_manifold/scrubbers/layer4", "layer_manifold"),
    ):
        parsed = gaspipes.parse_gas_pipe_path(path)
        if parsed is None or parsed.shape != want_shape:
            problems.append(f"{path}: parsed as {parsed!r}, expected shape={want_shape!r}")
    for path in (
        "/obj/machinery/atmospherics/pipe/multiz/supply",
        "/obj/machinery/atmospherics/pipe/heat_exchange/junction",
    ):
        if gaspipes.parse_gas_pipe_path(path, allow_all_colors=True) is not None:
            problems.append(f"{path}: expected to stay unhandled (no SS14 destination), but it parsed")

    fixture = (
        '"A" = (\n/obj/machinery/atmospherics/components/unary/vent_pump/layer1{dir = 2},\n'
        '/turf/open/floor/iron,\n/area/station)\n'
        '"B" = (\n/turf/open/floor/iron,\n/area/station)\n'
        '"C" = (\n/obj/machinery/atmospherics/pipe/smart/simple/supply/layer1,\n'
        '/turf/open/floor/iron,\n/area/station)\n'
        '"D" = (\n/obj/machinery/atmospherics/pipe/smart/simple/supply/layer1,\n'
        '/turf/open/floor/iron,\n/area/station)\n\n'
        '(1,1,1) = {"\nAB\nCD\n"}\n'
    )
    with tempfile.TemporaryDirectory() as directory:
        path = os.path.join(directory, "fixture.dmm")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(fixture)
        dmm = dmmparser.parse(path)

    template = yaml.safe_load(
        open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "mapping", "grid_template.yml"),
             encoding="utf-8")
    )
    builder = ss14map.MapBuilder(template["map_entity"], template["grid_entity"], "0.0.0")
    pipenode_index = pipenodes.build(prototypes_dir)
    survey = dmm2yml.walk(dmm, mapping_set, index, 1, builder, "deterministic", pipenode_index=pipenode_index)

    if not survey.gas_pipe_atoms:
        problems.append("no gas pipe atoms were intercepted by walk() -- ignore.yml swallowing /smart again?")
    else:
        dmm2yml.place_gas_pipes(survey, builder, {1: "Primary", 2: "Secondary", 3: "Tertiary"})

    placed = {(e.proto, e.x, e.y): e for e in builder.entities if e.proto.startswith("GasPipe")}
    bend = placed.get(("GasPipeBend", 0.5, 0.5))
    straight = placed.get(("GasPipeStraight", 1.5, 0.5))

    if bend is None:
        problems.append(f"expected GasPipeBend at (0.5,0.5), got: {sorted(placed)}")
    else:
        if bend.rotation != ss14map.rotation_for_dir(mapping_rules.NORTH):
            problems.append(f"bend rotation {bend.rotation!r}, expected facing north (toward the vent's south-facing port)")
        if not any("AtmosPipeColor" in c and "#0055CCFF" in c for c in bend.extra_components):
            problems.append(f"bend missing AtmosPipeColor #0055CCFF: {bend.extra_components}")

    if straight is None:
        problems.append(f"expected GasPipeStraight at (1.5,0.5), got: {sorted(placed)}")
    elif straight.rotation != ss14map.rotation_for_dir(mapping_rules.EAST):
        problems.append(f"straight rotation {straight.rotation!r}, expected facing east")

    # The vent's own path (layer1) matches the pipe network it physically
    # touches (also layer1/supply), so it needs no AtmosPipeLayers override
    # (Primary is the engine default already) but does pick up the colour.
    vent = next((e for e in builder.entities if e.proto == "GasVentPump"), None)
    if vent is None:
        problems.append("expected a GasVentPump entity in the fixture output")
    elif any("AtmosPipeLayers" in c for c in vent.extra_components):
        problems.append(f"vent_pump/layer1 is already Primary, should carry no AtmosPipeLayers override: {vent.extra_components}")
    elif not any("AtmosPipeColor" in c and "#0055CCFF" in c for c in vent.extra_components):
        problems.append(f"vent_pump/layer1 next to a same-layer supply run should borrow its colour: {vent.extra_components}")

    # Now the mismatched case this bug was reported from: a *bare* vent
    # (tg's default layer 3) sitting in the exact same spot next to the same
    # layer-1 pipe run -- it must NOT pull that pipe into a bend (device_
    # ports has to be filtered to the fitting pass's own layer), and must
    # not borrow that pipe's colour either.
    mismatched_fixture = (
        '"A" = (\n/obj/machinery/atmospherics/components/unary/vent_pump{dir = 2},\n'
        '/turf/open/floor/iron,\n/area/station)\n'
        '"B" = (\n/turf/open/floor/iron,\n/area/station)\n'
        '"C" = (\n/obj/machinery/atmospherics/pipe/smart/simple/supply/layer1,\n'
        '/turf/open/floor/iron,\n/area/station)\n'
        '"D" = (\n/turf/open/floor/iron,\n/area/station)\n\n'
        '(1,1,1) = {"\nAB\nCD\n"}\n'
    )
    with tempfile.TemporaryDirectory() as directory:
        path = os.path.join(directory, "fixture.dmm")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(mismatched_fixture)
        dmm_mismatch = dmmparser.parse(path)
    builder_mismatch = ss14map.MapBuilder(template["map_entity"], template["grid_entity"], "0.0.0")
    survey_mismatch = dmm2yml.walk(
        dmm_mismatch, mapping_set, index, 1, builder_mismatch, "deterministic", pipenode_index=pipenode_index
    )
    dmm2yml.place_gas_pipes(survey_mismatch, builder_mismatch, {1: "Primary", 2: "Secondary", 3: "Tertiary"})
    mismatch_pipe = next((e for e in builder_mismatch.entities if e.proto.startswith("GasPipe")), None)
    if mismatch_pipe is None:
        problems.append("expected a GasPipe* entity in the mismatched-layer fixture output")
    elif mismatch_pipe.proto != "GasPipeStraight":
        problems.append(
            f"a layer-3 (default) vent must not pull a layer-1 pipe into a bend toward it: "
            f"{mismatch_pipe.proto} at ({mismatch_pipe.x},{mismatch_pipe.y})"
        )
    mismatch_vent = next((e for e in builder_mismatch.entities if e.proto == "GasVentPump"), None)
    if mismatch_vent is None:
        problems.append("expected a GasVentPump entity in the mismatched-layer fixture output")
    else:
        if not any("AtmosPipeLayers" in c and "Tertiary" in c for c in mismatch_vent.extra_components):
            problems.append(f"bare vent (tg layer 3 default) should get AtmosPipeLayers: Tertiary: {mismatch_vent.extra_components}")
        if any("AtmosPipeColor" in c for c in mismatch_vent.extra_components):
            problems.append(f"a layer-3 vent next to an unrelated layer-1 pipe must stay uncoloured: {mismatch_vent.extra_components}")

    # Now the opposite case: a vent whose OWN path explicitly declares
    # layer2, sitting next to a pipe of a *different* colour and layer
    # (supply/layer1) -- its own path must win, not its neighbour.
    explicit_layer_fixture = (
        '"A" = (\n/obj/machinery/atmospherics/components/unary/vent_pump/layer2{dir = 2},\n'
        '/turf/open/floor/iron,\n/area/station)\n'
        '"B" = (\n/turf/open/floor/iron,\n/area/station)\n'
        '"C" = (\n/obj/machinery/atmospherics/pipe/smart/simple/supply/layer1,\n'
        '/turf/open/floor/iron,\n/area/station)\n'
        '"D" = (\n/turf/open/floor/iron,\n/area/station)\n\n'
        '(1,1,1) = {"\nAB\nCD\n"}\n'
    )
    with tempfile.TemporaryDirectory() as directory:
        path = os.path.join(directory, "fixture.dmm")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(explicit_layer_fixture)
        dmm2 = dmmparser.parse(path)
    builder2 = ss14map.MapBuilder(template["map_entity"], template["grid_entity"], "0.0.0")
    survey2 = dmm2yml.walk(dmm2, mapping_set, index, 1, builder2, "deterministic", pipenode_index=pipenode_index)
    dmm2yml.place_gas_pipes(survey2, builder2, {1: "Primary", 2: "Secondary", 3: "Tertiary"})
    vent2 = next((e for e in builder2.entities if e.proto == "GasVentPump"), None)
    if vent2 is None:
        problems.append("expected a GasVentPump entity in the explicit-layer fixture output")
    elif not any("AtmosPipeLayers" in c and "Secondary" in c for c in vent2.extra_components):
        problems.append(
            f"vent_pump/layer2 must get AtmosPipeLayers: Secondary from its own path, not its "
            f"Primary-layer neighbour's: {vent2.extra_components}"
        )
    elif any("AtmosPipeColor" in c for c in vent2.extra_components):
        problems.append(
            f"vent_pump/layer2 next to a Primary-layer (mismatched) pipe must stay uncoloured: "
            f"{vent2.extra_components}"
        )

    # Now the positive case: the vent's own layer (Secondary, from its path)
    # actually matches its neighbour's (scrubbers/layer2 -> Secondary too) --
    # colour is safe to borrow here, same engine-cosmetic reasoning as above,
    # just no longer blocked by a layer mismatch.
    matching_layer_fixture = (
        '"A" = (\n/obj/machinery/atmospherics/components/unary/vent_pump/layer2{dir = 2},\n'
        '/turf/open/floor/iron,\n/area/station)\n'
        '"B" = (\n/turf/open/floor/iron,\n/area/station)\n'
        '"C" = (\n/obj/machinery/atmospherics/pipe/smart/simple/scrubbers/layer2,\n'
        '/turf/open/floor/iron,\n/area/station)\n'
        '"D" = (\n/turf/open/floor/iron,\n/area/station)\n\n'
        '(1,1,1) = {"\nAB\nCD\n"}\n'
    )
    with tempfile.TemporaryDirectory() as directory:
        path = os.path.join(directory, "fixture.dmm")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(matching_layer_fixture)
        dmm4 = dmmparser.parse(path)
    builder4 = ss14map.MapBuilder(template["map_entity"], template["grid_entity"], "0.0.0")
    survey4 = dmm2yml.walk(dmm4, mapping_set, index, 1, builder4, "deterministic", pipenode_index=pipenode_index)
    dmm2yml.place_gas_pipes(survey4, builder4, {1: "Primary", 2: "Secondary", 3: "Tertiary"})
    vent4 = next((e for e in builder4.entities if e.proto == "GasVentPump"), None)
    if vent4 is None:
        problems.append("expected a GasVentPump entity in the matching-layer fixture output")
    else:
        if not any("AtmosPipeLayers" in c and "Secondary" in c for c in vent4.extra_components):
            problems.append(f"vent_pump/layer2 missing AtmosPipeLayers: Secondary: {vent4.extra_components}")
        if not any("AtmosPipeColor" in c and "#990000FF" in c for c in vent4.extra_components):
            problems.append(
                f"vent_pump/layer2 next to a same-layer scrubbers run should borrow its colour "
                f"(#990000FF): {vent4.extra_components}"
            )

    # A tg atom commonly runs a plain pipe segment straight through a pump/
    # scrubber's own tile for routing -- the device's own NodeContainer is
    # already that tile's pipe presence in SS14, so a second, redundant
    # GasPipe* entity must not get stacked on top of it (reported for real:
    # two sprites fighting for the same cell in the map editor). The device
    # still gets its own AtmosPipeLayers from its own path either way (tg
    # layer 3 default here -> Tertiary), independent of the skipped pipe
    # atom sharing its tile.
    overlap_fixture = (
        '"A" = (\n/obj/machinery/atmospherics/components/unary/vent_pump{dir = 2},\n'
        '/obj/machinery/atmospherics/pipe/smart/simple/scrubbers/layer2,\n'
        '/turf/open/floor/iron,\n/area/station)\n'
        '"B" = (\n/turf/open/floor/iron,\n/area/station)\n'
        '"C" = (\n/obj/machinery/atmospherics/pipe/smart/simple/scrubbers/layer2,\n'
        '/turf/open/floor/iron,\n/area/station)\n'
        '"D" = (\n/turf/open/floor/iron,\n/area/station)\n\n'
        '(1,1,1) = {"\nAB\nCD\n"}\n'
    )
    with tempfile.TemporaryDirectory() as directory:
        path = os.path.join(directory, "fixture.dmm")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(overlap_fixture)
        dmm3 = dmmparser.parse(path)
    builder3 = ss14map.MapBuilder(template["map_entity"], template["grid_entity"], "0.0.0")
    survey3 = dmm2yml.walk(dmm3, mapping_set, index, 1, builder3, "deterministic", pipenode_index=pipenode_index)
    dmm2yml.place_gas_pipes(survey3, builder3, {1: "Primary", 2: "Secondary", 3: "Tertiary"})

    on_device_tile = any(e.proto.startswith("GasPipe") and (e.x, e.y) == (0.5, 1.5) for e in builder3.entities)
    if on_device_tile:
        problems.append("a redundant GasPipe* entity was placed on the vent's own tile (0.5,1.5)")
    if builder3.gas_pipes_on_device != 1:
        problems.append(f"gas_pipes_on_device: {builder3.gas_pipes_on_device}, expected 1")
    if builder3.gas_pipes_placed != 1:
        problems.append(f"gas_pipes_placed: {builder3.gas_pipes_placed}, expected 1 (only C's own tile)")
    vent3 = next((e for e in builder3.entities if e.proto == "GasVentPump"), None)
    if vent3 is None or not any("AtmosPipeLayers" in c and "Tertiary" in c for c in vent3.extra_components):
        problems.append(
            f"vent on an overlapped device tile still must get its own (tg layer 3 default -> Tertiary) "
            f"AtmosPipeLayers: {vent3.extra_components if vent3 else None}"
        )

    # tg layer 5 has no slot in DEFAULT_LAYER_MAP -- it must be dropped, not
    # silently collide onto whichever of Primary/Secondary/Tertiary is free.
    builder2 = ss14map.MapBuilder(template["map_entity"], template["grid_entity"], "0.0.0")
    overflow_survey = dmm2yml.Survey()
    overflow_survey.gas_pipe_atoms.append((9, 9, "supply", 5))
    dmm2yml.place_gas_pipes(overflow_survey, builder2, gaspipes.DEFAULT_LAYER_MAP)
    if builder2.gas_pipes_placed or builder2.gas_pipes_dropped != 1:
        problems.append(
            f"tg layer 5 (no slot) should be dropped alone: placed={builder2.gas_pipes_placed}, "
            f"dropped={builder2.gas_pipes_dropped}"
        )

    return Result(
        "pipes: gas pipe auto-fit (neighbours + device ports + colour + layer)",
        not problems,
        "; ".join(problems) or (
            "L-run bends toward a vent's real port, a device's own path (never its neighbour) sets its "
            "layer, overflow layer dropped, "
            "bridge_pipe/layer_manifold parse, multiz does not"
        ),
    )


def run(repo_root: str, mapping_dir: str, prototypes_dir: str) -> list[Result]:
    try:
        mapping_set = mapping_rules.load(mapping_dir)
        index = protoindex.build(prototypes_dir)
    except Exception as error:
        # Nothing below can run without these; report it as one failed check
        # rather than letting the whole command crash with a bare traceback.
        return [Result("setup: mapping files and prototype index load", False, f"{type(error).__name__}: {error}")]

    checks = [
        ("parser: geometry and vars", lambda: check_parser()),
        ("rules: exact, inherited, ignored", lambda: check_rules(mapping_set)),
        ("problems: one line per path", lambda: check_problem_reporting(mapping_set, index)),
        ("audit: exact vs inherited decal rules", lambda: check_audit(mapping_set)),
        ("table: skip drops only the exact path", lambda: check_table_skip_is_exact(mapping_set, index)),
        ("preview: PNG round-trip", lambda: check_preview_png()),
        ("turfs: byState follows a per-instance icon_state", lambda: check_turf_by_state()),
        ("decals: exact_decals draws only verified exact rules", lambda: check_exact_decals()),
        ("orientation: wall vs dir", lambda: check_orientation(mapping_set)),
        ("orientation: wall: auto derives the wall side from pixel_x/pixel_y", lambda: check_pixel_direction()),
        ("turfs: a skipped turf is covered with a stopgap tile, not left as a hole", lambda: check_stopgap_tile(index)),
        ("decals: corner accents match their quadrant", lambda: check_decal_corners(mapping_set)),
        ("decals: line edges match their sprite", lambda: check_decal_line_edges(mapping_set, prototypes_dir)),
        ("decals: per-instance color= overrides the rule default", lambda: check_decal_color_override()),
        ("merge_table: combined tile+entity turf answers split correctly", lambda: check_merge_table(index)),
        ("chunks: cell indexing", lambda: check_chunk_indexing()),
        ("chunks: no empty chunks", lambda: check_no_empty_chunks(mapping_set, index)),
        ("chunks: round-trip vs repo maps", lambda: check_chunk_roundtrip(repo_root)),
        ("dictionaries: ids resolve", lambda: check_dictionaries(mapping_set, index)),
        ("ignore.yml: no prefix swallows a real mapping", lambda: check_ignore_does_not_swallow_mappings(mapping_set)),
    ]
    # Every other dictionary shipped next to the default one (mapping_goon, ...)
    # gets the same two guarantees -- they go stale just as easily.
    here = os.path.dirname(os.path.abspath(__file__))
    for extra in sorted(os.listdir(here)):
        extra_dir = os.path.join(here, extra)
        if not extra.startswith("mapping_") or not os.path.isdir(extra_dir) or os.path.abspath(extra_dir) == os.path.abspath(mapping_dir):
            continue
        extra_set = mapping_rules.load(extra_dir)
        checks += [
            (f"{extra}: ids resolve", lambda s=extra_set: check_dictionaries(s, index)),
            (f"{extra}: ignore.yml swallows no mapping", lambda s=extra_set: check_ignore_does_not_swallow_mappings(s)),
        ]
    checks += [
        ("dictionaries: indented prototype lists", lambda: check_protoindex_indentation()),
        ("dictionaries: trailing comments on id/abstract lines", lambda: check_protoindex_trailing_comments()),
        ("conversion: fixture map", lambda: check_conversion(mapping_set, index)),
        ("pipes: gas pipe auto-fit", lambda: check_gas_pipe_autofit(mapping_set, index, prototypes_dir)),
        ("rendering: valid map document", lambda: check_rendering(mapping_set, index)),
        ("rendering: entity names quote safely", lambda: check_entity_name_quoting()),
        ("template: components load bare", lambda: check_template_components(repo_root, mapping_dir)),
    ]

    results = []
    for name, check in checks:
        try:
            results.append(check())
        except Exception as error:  # a check that cannot run is a check that failed
            results.append(Result(name, False, f"{type(error).__name__}: {error}"))
    return results
