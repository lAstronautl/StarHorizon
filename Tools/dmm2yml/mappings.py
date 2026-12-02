"""The substitution tables that turn SS13 paths into SS14 content.

SS13 paths are a type hierarchy, so a lookup falls back to the nearest parent
path that has a rule: a rule for ``/turf/open/floor/iron/dark`` also covers
``/turf/open/floor/iron/dark/textured_corner``.  That is what makes it possible
to cover a 2700-path map with a few hundred rules.  Which lookups were exact and
which were inherited is reported by the scan, so nothing is silently guessed.
"""

from __future__ import annotations

import os
from dataclasses import dataclass, field
from typing import Any

import yaml

import protoindex

SKIP = "skip"  # what a human writes to say "drop this on purpose"
MULTI_SEPARATOR = "+"  # how a human stacks more than one id onto one answer
NORTH, SOUTH, EAST, WEST = 1, 2, 4, 8
DIRECTIONS = (NORTH, SOUTH, EAST, WEST)
# BYOND also OR's two cardinals together for a diagonal facing. Entities in
# this converter only ever rotate 4 ways, so EntityRule/EntityVariant reject
# these -- but a handful of decals (tgstation's own /obj/effect/turf_decal/
# stripes/line, icon_state "warningline", genuinely has 8 hand-drawn dirs)
# use a diagonal dir to mean "border both of these two edges", i.e. the same
# picture as the matching cardinal corner decal. DecalRule.dirs allows these
# in addition to DIRECTIONS.
NORTHEAST, NORTHWEST, SOUTHEAST, SOUTHWEST = NORTH | EAST, NORTH | WEST, SOUTH | EAST, SOUTH | WEST
DECAL_DIRECTIONS = DIRECTIONS + (NORTHEAST, NORTHWEST, SOUTHEAST, SOUTHWEST)

# "Mounted on the north wall" and "facing north" are opposites, and SS13 and
# SS14 disagree about which one they record. SS13 writes the wall
# ("/obj/machinery/airalarm/directional/north" sits against a wall to its
# north); SS14 writes the facing, so that alarm looks south, away from it.
# A rule says which it means, and this table converts one to the other.
WALL_TO_FACING = {"north": SOUTH, "south": NORTH, "east": WEST, "west": EAST}
# Same table, but keyed and valued by the raw dir ints -- for "wall: auto"
# (EntityRule.auto_wall), where the wall side is worked out per instance
# instead of being fixed by the rule.
OPPOSITE_DIR = {NORTH: SOUTH, SOUTH: NORTH, EAST: WEST, WEST: EAST}


class MappingError(Exception):
    pass


@dataclass
class TurfRule:
    tile: str | None = None
    entity: str | None = None
    # A map can repaint one turf type per instance (icon_state = "sand" on a
    # plain /turf/unsimulated/floor); byState picks a different answer for
    # those instead of the path's own.
    by_state: dict[str, "TurfRule"] = field(default_factory=dict)

    def for_state(self, state) -> "TurfRule":
        return self.by_state.get(state, self) if isinstance(state, str) else self


@dataclass
class DecalRule:
    # Either a single id, one id per BYOND dir, or several ids on one tile.
    decal_id: str | None = None
    dirs: dict[int, str] = field(default_factory=dict)
    ids: list[str] = field(default_factory=list)
    color: str = "#FFFFFFFF"
    angle: float | None = None
    z_index: int | None = None
    cleanable: bool | None = None
    # Per-instance icon_state repaints (a stripe decal set to "bot2" in the
    # map is a different picture); same idea as TurfRule.by_state.
    by_state: dict[str, "DecalRule"] = field(default_factory=dict)

    def for_state(self, state) -> "DecalRule":
        return self.by_state.get(state, self) if isinstance(state, str) else self

    def ids_for(self, direction: int) -> list[str]:
        if self.dirs:
            return [self.dirs[direction]] if direction in self.dirs else []
        if self.ids:
            return list(self.ids)
        return [self.decal_id] if self.decal_id else []


@dataclass
class EntityVariant:
    """An override for one specific raw dir value, cardinal or diagonal.

    Used where the dmm dir does not just mean "facing" -- a disposal pipe
    segment with a diagonal dir (e.g. NORTHEAST) is BYOND's way of saying
    "this is a bend between these two directions", not "facing northeast",
    and it is a different SS14 prototype from the straight segment.
    """

    entities: list[str] = field(default_factory=list)
    direction: int | None = None


@dataclass
class EntityRule:
    entities: list[str] = field(default_factory=list)
    # The facing to use, when the path implies one that no dir var records.
    # Set from either "dir" (the way it looks) or "wall" (the side it is
    # mounted on, which is the opposite).
    direction: int | None = None
    # Some SS13 objects are tiles in SS14: /obj/structure/lattice is an object
    # there and the "Lattice" tile here.
    tile: str | None = None
    # SS13 places a wall-mounted object on the room's floor tile, next to the
    # wall. SS14 does not: an AirAlarm, APC, FireAlarm, intercom, extinguisher
    # cabinet or door signal button sits ON the wall's own tile, embedded in it
    # -- confirmed against Resources/Maps/amber.yml, where 100% of these sit on
    # the same tile as a WallSolid, never the neighbouring floor tile. A light or
    # camera, by contrast, stays on the floor (0% on a wall tile there). Setting
    # this moves the converted entity one tile toward the wall it names.
    on_wall: bool = False
    # Raw dmm dir -> a different prototype/facing entirely, for paths where
    # dir does not mean "facing" (see EntityVariant).
    by_dir: dict[int, EntityVariant] = field(default_factory=dict)
    # "wall: auto" (as opposed to a fixed wall: north/south/east/west): this
    # path is placed the pre-/directional-refactor way, where a mapper set
    # pixel_x/pixel_y by hand to shove the sprite against a wall and left
    # `dir` at its untouched default. Confirmed against tgstation's own
    # /obj/proc/get_turfs_to_mount_on() (code/datums/components/atom_mounted.dm):
    # the engine itself locates the wall from the pixel offset at Initialize,
    # not from dir -- and on this repo's own ruin maps `dir` is frequently
    # stuck at its default (SOUTH) while pixel_x/pixel_y visibly vary per
    # instance. See dmm2yml.pixel_direction_of().
    auto_wall: bool = False


@dataclass
class Resolution:
    """The outcome of looking one DMM path up in the tables."""

    rule: Any | None
    matched_path: str | None
    exact: bool
    skipped: bool = False


@dataclass
class Classification:
    """What a human-typed ss14_id answer for one path means.

    The single place that decides whether an answer is acceptable, so
    apply_table(), merge_table() and the GUI's Row.state() -- which all used
    to reimplement this by hand and had already drifted out of sync with each
    other more than once -- share one definition of "valid" instead.
    """

    state: str  # "empty" | "skip" | "ok" | "bad"
    kind: str = ""  # "turf" | "decal" | "entity", once state == "ok"
    tile: str | None = None  # turf only
    entity: str | None = None  # turf's single optional entity on top
    entities: list[str] = field(default_factory=list)  # entity-kind rule
    decal_ids: list[str] = field(default_factory=list)  # decal only
    problem: str = ""  # human-readable reason, when state == "empty"/"bad"


def classify_answer(kind: str, value: str, index: protoindex.ProtoIndex) -> Classification:
    """Work out what a table/GUI answer for a given dmm_path `kind` means.

    `kind` is "turf", "decal", or anything else (entity/mob/area, all three
    resolved against the same entity table). `value` is the raw, possibly
    ``+``-joined ss14_id string a human wrote.
    """
    value = (value or "").strip()
    if not value:
        return Classification(state="empty", problem=f"ss14_id is empty (write a prototype id, or '{SKIP}')")
    if value.lower() == SKIP:
        return Classification(state="skip")

    parts = [part.strip() for part in value.split(MULTI_SEPARATOR) if part.strip()]

    if kind == "turf":
        tile = next((part for part in parts if index.has(protoindex.TILE, part)), None)
        entities = [part for part in parts if part != tile]
        if tile is None and not entities:
            return Classification(state="bad", kind="turf", problem=f"'{value}' is neither a tile nor an entity prototype")
        unknown = [part for part in entities if not index.has(protoindex.ENTITY, part)]
        if unknown:
            return Classification(state="bad", kind="turf", problem=f"unknown entity prototype(s) {', '.join(unknown)}")
        if len(entities) > 1:
            return Classification(
                state="bad", kind="turf",
                problem=f"a turf can only carry one entity on top, got {len(entities)}: {', '.join(entities)}",
            )
        return Classification(state="ok", kind="turf", tile=tile, entity=entities[0] if entities else None)

    if kind == "decal" and parts and all(index.has(protoindex.DECAL, part) for part in parts):
        return Classification(state="ok", kind="decal", decal_ids=parts)

    # Not everything SS13 calls a decal has an SS14 decal to become -- a
    # decal-kind row falls back to the entity table here, same as resolve()
    # does for a path with no decal rule of its own.
    if not parts:
        return Classification(state="bad", kind=kind, problem=f"'{value}' is empty")
    unknown = [part for part in parts if not index.has(protoindex.ENTITY, part)]
    if unknown:
        return Classification(state="bad", kind=kind, problem=f"unknown entity prototype(s) {', '.join(unknown)}")
    return Classification(state="ok", kind="entity", entities=parts)


def _as_bool(value: Any) -> bool | None:
    return None if value is None else bool(value)


def _parse_turf(path: str, raw: Any) -> TurfRule:
    if raw is None or (isinstance(raw, str) and raw.strip().lower() == SKIP):
        return TurfRule()
    if isinstance(raw, str):
        return TurfRule(tile=raw)
    if isinstance(raw, dict):
        states_raw = raw.get("byState") or {}
        if not isinstance(states_raw, dict):
            raise MappingError(f"{path}: byState must be a mapping of icon_state -> rule")
        by_state = {str(state): _parse_turf(f"{path} byState {state}", answer) for state, answer in states_raw.items()}
        return TurfRule(tile=raw.get("tile"), entity=raw.get("entity"), by_state=by_state)
    raise MappingError(f"{path}: a turf rule must be a tile id or a mapping, got {type(raw).__name__}")


def _parse_decal(path: str, raw: Any) -> DecalRule:
    if isinstance(raw, str):
        return DecalRule(decal_id=raw)
    if not isinstance(raw, dict):
        raise MappingError(f"{path}: a decal rule must be an id or a mapping, got {type(raw).__name__}")

    dirs_raw = raw.get("dirs")
    if dirs_raw is not None and not isinstance(dirs_raw, dict):
        raise MappingError(f"{path}: dirs must be a mapping, got {type(dirs_raw).__name__}")
    dirs = {int(key): str(value) for key, value in (dirs_raw or {}).items()}
    for direction in dirs:
        if direction not in DECAL_DIRECTIONS:
            raise MappingError(f"{path}: dir {direction} is not one of {DECAL_DIRECTIONS}")

    states_raw = raw.get("byState") or {}
    if not isinstance(states_raw, dict):
        raise MappingError(f"{path}: byState must be a mapping of icon_state -> rule")
    by_state = {str(state): _parse_decal(f"{path} byState {state}", answer) for state, answer in states_raw.items()}

    return DecalRule(
        by_state=by_state,
        decal_id=raw.get("id"),
        dirs=dirs,
        ids=list(raw.get("decals") or []),
        color=raw.get("color", "#FFFFFFFF"),
        angle=raw.get("angle"),
        z_index=raw.get("zIndex"),
        cleanable=_as_bool(raw.get("cleanable")),
    )


def _parse_by_dir(path: str, raw: dict) -> dict[int, EntityVariant]:
    by_dir: dict[int, EntityVariant] = {}
    for key, variant_raw in raw.items():
        dmm_dir = int(key)
        if not isinstance(variant_raw, dict):
            raise MappingError(f"{path}: byDir[{dmm_dir}] must be a mapping, got {type(variant_raw).__name__}")

        variant_direction = variant_raw.get("dir")
        if variant_direction is not None:
            variant_direction = int(variant_direction)
            if variant_direction not in DIRECTIONS:
                raise MappingError(f"{path}: byDir[{dmm_dir}].dir {variant_direction} is not one of {DIRECTIONS}")

        if "entities" in variant_raw:
            variant_entities = [str(i) for i in variant_raw["entities"]]
        elif variant_raw.get("entity"):
            variant_entities = [str(variant_raw["entity"])]
        else:
            raise MappingError(f"{path}: byDir[{dmm_dir}] needs an entity or entities")

        by_dir[dmm_dir] = EntityVariant(entities=variant_entities, direction=variant_direction)
    return by_dir


def _parse_entity(path: str, raw: Any) -> EntityRule:
    if raw is None or (isinstance(raw, str) and raw.strip().lower() == SKIP):
        return EntityRule()
    if isinstance(raw, str):
        return EntityRule(entities=[raw])
    if isinstance(raw, list):
        return EntityRule(entities=[str(item) for item in raw])
    if isinstance(raw, dict):
        if "dir" in raw and "wall" in raw:
            raise MappingError(f"{path}: set either dir or wall, not both")

        auto_wall = False
        direction = raw.get("dir")
        if direction is not None:
            direction = int(direction)
            if direction not in DIRECTIONS:
                raise MappingError(f"{path}: dir {direction} is not one of {DIRECTIONS}")
        elif (wall := raw.get("wall")) is not None:
            if wall == "auto":
                auto_wall = True
            elif wall not in WALL_TO_FACING:
                raise MappingError(f"{path}: wall must be one of {sorted(WALL_TO_FACING)} or 'auto', got '{wall}'")
            else:
                direction = WALL_TO_FACING[wall]
        tile = raw.get("tile")
        # onWall does not require wall: here -- the shift uses whichever
        # facing is finally in play, and for a path with no /directional
        # suffix that facing comes from the atom's own dir var at conversion
        # time (see walk() in dmm2yml.py), not from a fixed override.
        on_wall = bool(raw.get("onWall", False))
        by_dir_raw = raw.get("byDir")
        if by_dir_raw is not None and not isinstance(by_dir_raw, dict):
            raise MappingError(f"{path}: byDir must be a mapping, got {type(by_dir_raw).__name__}")
        by_dir = _parse_by_dir(path, by_dir_raw or {})
        if auto_wall and by_dir:
            raise MappingError(f"{path}: wall: auto and byDir can't both be set -- walk() only consults one")
        if "entities" in raw:
            return EntityRule(
                entities=[str(i) for i in raw["entities"]],
                direction=direction,
                tile=tile,
                on_wall=on_wall,
                by_dir=by_dir,
                auto_wall=auto_wall,
            )
        return EntityRule(
            entities=[str(raw["entity"])] if raw.get("entity") else [],
            direction=direction,
            tile=tile,
            on_wall=on_wall,
            by_dir=by_dir,
            auto_wall=auto_wall,
        )
    raise MappingError(f"{path}: an entity rule must be a prototype id or a list, got {type(raw).__name__}")


class _UniqueKeyLoader(yaml.SafeLoader):
    """SafeLoader, but a repeated top-level (or nested) mapping key is an
    error instead of silently keeping the last one -- a hand-edited
    turfs.yml/decals.yml/entities.yml has no other way to notice a
    copy-paste duplicate before it quietly drops an earlier rule."""

    def construct_mapping(self, node, deep=False):
        seen: set[Any] = set()
        for key_node, _ in node.value:
            key = self.construct_object(key_node, deep=deep)
            if key in seen:
                raise MappingError(
                    f"{key_node.start_mark.name}:{key_node.start_mark.line + 1}: duplicate key {key!r}"
                )
            seen.add(key)
        return super().construct_mapping(node, deep=deep)


def _load_yaml(path: str) -> dict[str, Any]:
    if not os.path.exists(path):
        return {}
    with open(path, encoding="utf-8") as handle:
        data = yaml.load(handle, Loader=_UniqueKeyLoader)
    if data is None:
        return {}
    if not isinstance(data, dict):
        raise MappingError(f"{path}: expected a mapping at the top level")
    return data


def _lookup(table: dict[str, Any], path: str) -> tuple[Any | None, str | None, bool]:
    """Exact hit, else the longest parent path that has a rule.

    Walks up the path one segment at a time instead of scanning the table, so a
    lookup costs a handful of dict hits rather than a pass over every rule.
    """
    if path in table:
        return table[path], path, True

    parts = path.split("/")
    for cut in range(len(parts) - 1, 1, -1):
        candidate = "/".join(parts[:cut])
        if candidate in table:
            return table[candidate], candidate, False
    return None, None, False


@dataclass
class MappingSet:
    turfs: dict[str, TurfRule] = field(default_factory=dict)
    decals: dict[str, DecalRule] = field(default_factory=dict)
    entities: dict[str, EntityRule] = field(default_factory=dict)
    ignore: list[str] = field(default_factory=list)
    # Paths dropped by a table's "skip" answer. Exact paths only, unlike
    # ignore.yml's prefixes: skipping an unmapped parent must not also drop
    # its children that do have rules of their own.
    skip_paths: set[str] = field(default_factory=set)
    # settings.yml `exact_decals: true`: a decal is drawn only by a rule
    # written for its own exact path (never a parent's, never an entity
    # stand-in); anything else is dropped. For dictionaries whose decal
    # rules were checked pixel by pixel (see decalcheck.py), so a near miss
    # never reaches the map.
    exact_decals: bool = False

    def table_for(self, kind: str) -> dict[str, Any]:
        if kind == "turf":
            return self.turfs
        if kind == "decal":
            return self.decals
        return self.entities  # entity, mob and area all resolve against the same table

    def is_ignored(self, path: str) -> bool:
        return any(path == prefix or path.startswith(prefix + "/") for prefix in self.ignore)

    def resolve(self, path: str, kind: str) -> Resolution:
        if path in self.skip_paths or self.is_ignored(path):
            return Resolution(rule=None, matched_path=None, exact=True, skipped=True)

        if kind == "decal" and self.exact_decals:
            rule = self.decals.get(path)
            if rule is None:
                return Resolution(rule=None, matched_path=None, exact=True, skipped=True)
            return Resolution(rule=rule, matched_path=path, exact=True)
        rule, matched, exact = _lookup(self.table_for(kind), path)
        if rule is None and kind == "decal":
            # Not everything SS13 calls a decal has an SS14 decal to become --
            # cobwebs, for one, are entities there. Fall back to that table so a
            # rule in entities.yml still works.
            rule, matched, exact = _lookup(self.entities, path)
        if rule is None:
            return Resolution(rule=None, matched_path=None, exact=False)
        return Resolution(rule=rule, matched_path=matched, exact=exact)


def load(mapping_dir: str) -> MappingSet:
    mappings = MappingSet()

    for path, raw in _load_yaml(os.path.join(mapping_dir, "turfs.yml")).items():
        mappings.turfs[path] = _parse_turf(path, raw)
    for path, raw in _load_yaml(os.path.join(mapping_dir, "decals.yml")).items():
        mappings.decals[path] = _parse_decal(path, raw)
    for path, raw in _load_yaml(os.path.join(mapping_dir, "entities.yml")).items():
        mappings.entities[path] = _parse_entity(path, raw)

    settings_file = os.path.join(mapping_dir, "settings.yml")
    if os.path.exists(settings_file):
        settings = _load_yaml(settings_file)
        mappings.exact_decals = bool(settings.get("exact_decals", False))

    ignore_file = os.path.join(mapping_dir, "ignore.yml")
    if os.path.exists(ignore_file):
        with open(ignore_file, encoding="utf-8") as handle:
            data = yaml.safe_load(handle) or []
        if not isinstance(data, list):
            raise MappingError(f"{ignore_file}: expected a list of path prefixes")
        mappings.ignore = [str(item) for item in data]

    return mappings
