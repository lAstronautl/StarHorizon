"""Visual table editor: see each unmapped SS13 object and pick its SS14 id.

    python3 dmm2yml.py editor maps/neon.dmm --mapping-dir mapping_goon [--table neon.csv]

Opens a local web page (http://127.0.0.1:8714 by default). Every path the
mapping files don't cover yet is a card showing its own sprite (drawn from
the source codebase's .dmi), where it sits on the map, and the sprite of
whatever SS14 id is typed next to it, with search that shows candidates as
pictures. Answers are checked against Resources/Prototypes as they are
typed, saved to the same CSV `convert --table` reads, and can be written
straight into the mapping files (`merge`).

Pure standard library: a local HTTP server and one HTML page.
"""

from __future__ import annotations

import csv
import json
import os
import threading
import urllib.parse
from dataclasses import asdict, dataclass
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import dmirender
import dmm2yml
import dmmparser
import mappings as mapping_rules
import preview
import protoindex

HERE = os.path.dirname(os.path.abspath(__file__))
SPRITE = 64     # card sprite size, px
CONTEXT = 16    # px per tile in the "where is it" map crop
CONTEXT_RADIUS = 5


@dataclass
class Row:
    path: str
    kind: str
    count: int
    example: str
    suggestion: str
    value: str = ""
    color: str = ""
    notes: str = ""


class Editor:
    def __init__(self, dmm_path: str, mapping_dir: str, prototypes: str, codebase: str | None,
                 z: int | None, log=print):
        self.dmm_path = os.path.abspath(dmm_path)
        self.mapping_dir = mapping_dir
        self.prototypes = prototypes
        self.lock = threading.Lock()
        log("reading the map...")
        self.dmm = dmmparser.parse(self.dmm_path)
        self.z = z if z is not None else self.dmm.z_levels[0]
        log("indexing SS14 prototypes...")
        self.index = protoindex.build(prototypes)
        resources = os.path.dirname(os.path.abspath(prototypes))
        self.sprites = preview.Sprites(resources, SPRITE)
        repo = codebase or os.path.dirname(os.path.dirname(self.dmm_path))
        log(f"reading DM types from {repo}/code ...")
        self.types = dmirender.DmTypes(os.path.join(repo, "code"))
        self.icons = dmirender.Icons(repo, SPRITE)
        self.context_icons = dmirender.Icons(repo, CONTEXT)
        # first placement of every path on this z-level, for the map crop and sprite vars
        self.examples: dict[str, tuple[int, int, dict]] = {}
        for (x, y, z), key in sorted(self.dmm.grid.items()):
            if z == self.z:
                for atom in self.dmm.definitions[key]:
                    self.examples.setdefault(atom.path, (x, y, atom.vars))
        self.rows: dict[str, Row] = {}
        self.table_path = ""
        self.scan()

    # ------------------------------------------------------------ rows

    def scan(self) -> int:
        mapping_set = mapping_rules.load(self.mapping_dir)
        survey = dmm2yml.walk(self.dmm, mapping_set, self.index, self.z, None, "deterministic")
        fresh = {}
        for report in survey.unresolved.values():
            old = self.rows.get(report.path)
            fresh[report.path] = Row(
                path=report.path, kind=report.kind, count=report.count, example=report.example,
                suggestion=dmm2yml.suggest_for(self.index, report.path, report.kind),
                value=old.value if old else "", color=old.color if old else "", notes=report.notes,
            )
        with self.lock:
            self.rows = fresh
        return len(fresh)

    def load_table(self, path: str) -> tuple[int, int]:
        table = dmm2yml.read_table(path)
        applied = added = 0
        with self.lock:
            for dmm_path, values in table.items():
                row = self.rows.get(dmm_path)
                if row is None:
                    row = self.rows[dmm_path] = Row(
                        path=dmm_path, kind=values.get("kind") or "entity", count=int(values.get("count") or 0),
                        example=values.get("example", ""), suggestion=values.get("suggestion", ""),
                    )
                    added += 1
                else:
                    applied += 1
                row.value = values.get("ss14_id", "")
                row.color = values.get("color", "")
            self.table_path = path
        return applied, added

    def save_table(self, path: str) -> int:
        with self.lock:
            rows = sorted(self.rows.values(), key=lambda r: (-r.count, r.path))
        with open(path, "w", encoding="utf-8-sig", newline="") as handle:
            writer = csv.DictWriter(handle, fieldnames=dmm2yml.CSV_COLUMNS)
            writer.writeheader()
            for row in rows:
                writer.writerow({
                    "dmm_path": row.path, "kind": row.kind, "count": row.count, "example": row.example,
                    "suggestion": row.suggestion, "ss14_id": row.value, "color": row.color, "notes": row.notes,
                })
        self.table_path = path
        return len(rows)

    def merge(self) -> tuple[int, list[str]]:
        lines: list[str] = []
        with self.lock:
            table = {
                row.path: {"dmm_path": row.path, "kind": row.kind, "ss14_id": row.value, "color": row.color}
                for row in self.rows.values() if row.value.strip()
            }
        written = dmm2yml.merge_table(table, self.mapping_dir, self.index, lines.append)
        self.scan()  # merged paths now resolve and drop out of the list
        return written, lines

    def check(self, row: Row) -> dict:
        result = mapping_rules.classify_answer(row.kind, row.value, self.index)
        return {"state": result.state, "problem": result.problem or ""}

    def row_json(self, row: Row) -> dict:
        data = asdict(row)
        data.update(self.check(row))
        data["target_kind"] = target_kind(row.kind)
        return data

    def set_value(self, path: str, value: str, color: str | None = None) -> dict:
        with self.lock:
            row = self.rows[path]
            row.value = value.strip()
            if color is not None:
                row.color = color.strip()
        return self.row_json(row)

    # ------------------------------------------------------------ pictures

    def sprite13(self, path: str) -> bytes | None:
        variables = self._example_vars(path)
        got = dmirender.atom_frame(path, variables, self.types, self.icons)
        if got is None:
            return None
        frame, width, height, tint = got
        canvas = bytearray(width * height * 4)
        dmirender._blit_any(canvas, width, frame, width, height, 0, 0, tint)
        return preview.encode_png(width, height, canvas)

    def context13(self, path: str) -> bytes | None:
        position = self._example_position(path)
        if position is None:
            return None
        x, y = position
        r = CONTEXT_RADIUS
        width, height, canvas, _ = dmirender.paint(
            self.dmm, self.z, self.types, self.context_icons, (x - r, x + r, y - r, y + r))
        # frame the cell the example sits in
        s = CONTEXT
        left, top = r * s, r * s
        for i in range(s):
            for px, py in ((left + i, top), (left + i, top + s - 1), (left, top + i), (left + s - 1, top + i)):
                if 0 <= px < width and 0 <= py < height:
                    canvas[(py * width + px) * 4:(py * width + px) * 4 + 4] = b"\xff\x30\x30\xff"
        return preview.encode_png(width, height, canvas)

    def sprite14(self, kind: str, proto: str) -> bytes | None:
        s = SPRITE
        frame = None
        if kind == "tile":
            frame = self.sprites.tile_frame(proto, 0)
        elif kind == "decal":
            if proto in self.sprites.decals:
                frame = self.sprites.rsi_frame(*self.sprites.decals[proto])
        else:
            ref = self.sprites.entity_sprite(proto)
            if ref is not None:
                frame = self.sprites.rsi_frame(ref.rsi, ref.state)
                if frame is not None and ref.color:
                    tinted = bytearray(s * s * 4)
                    preview._blit(tinted, s, frame, s, 0, 0, preview._parse_color(ref.color))
                    frame = tinted
        return preview.encode_png(s, s, frame) if frame is not None else None

    def search(self, kind: str, text: str) -> list[str]:
        return self.index.search(kind, text, limit=24) if text else []

    def _example_position(self, path: str) -> tuple[int, int] | None:
        found = self.examples.get(path)
        return (found[0], found[1]) if found else None

    def _example_vars(self, path: str) -> dict:
        found = self.examples.get(path)
        return found[2] if found else {}


def target_kind(kind: str) -> str:
    return {"turf": "tile", "decal": "decal"}.get(kind, "entity")


class Handler(BaseHTTPRequestHandler):
    editor: Editor = None  # set by serve()

    def log_message(self, *args):  # quiet
        pass

    def _send(self, body: bytes, kind: str, status=HTTPStatus.OK, cache: bool = False) -> None:
        self.send_response(status)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "max-age=3600" if cache else "no-store")
        self.end_headers()
        self.wfile.write(body)

    def _json(self, data, status=HTTPStatus.OK) -> None:
        self._send(json.dumps(data, ensure_ascii=False).encode("utf-8"), "application/json; charset=utf-8", status)

    def _png(self, body: bytes | None) -> None:
        if body is None:
            self._send(b"", "image/png", HTTPStatus.NOT_FOUND)
        else:
            self._send(body, "image/png", cache=True)

    def do_GET(self):
        url = urllib.parse.urlparse(self.path)
        q = {k: v[0] for k, v in urllib.parse.parse_qs(url.query).items()}
        e = self.editor
        if url.path in ("/", "/index.html"):
            with open(os.path.join(HERE, "editor.html"), "rb") as handle:
                return self._send(handle.read(), "text/html; charset=utf-8")
        if url.path == "/api/rows":
            with e.lock:
                rows = [e.row_json(row) for row in sorted(e.rows.values(), key=lambda r: (-r.count, r.path))]
            return self._json({"map": e.dmm_path, "z": e.z, "mapping_dir": os.path.abspath(e.mapping_dir),
                               "table": e.table_path, "rows": rows})
        if url.path == "/api/sprite13":
            return self._png(e.sprite13(q.get("path", "")))
        if url.path == "/api/context13":
            return self._png(e.context13(q.get("path", "")))
        if url.path == "/api/sprite14":
            return self._png(e.sprite14(q.get("kind", "entity"), q.get("id", "")))
        if url.path == "/api/search":
            return self._json(e.search(q.get("kind", "entity"), q.get("q", "")))
        self._send(b"not found", "text/plain", HTTPStatus.NOT_FOUND)

    def do_POST(self):
        length = int(self.headers.get("Content-Length") or 0)
        try:
            data = json.loads(self.rfile.read(length) or b"{}")
        except json.JSONDecodeError:
            return self._json({"error": "bad json"}, HTTPStatus.BAD_REQUEST)
        e = self.editor
        try:
            if self.path == "/api/set":
                return self._json(e.set_value(data["path"], data.get("value", ""), data.get("color")))
            if self.path == "/api/save":
                count = e.save_table(data["file"])
                return self._json({"message": f"сохранено {count} строк в {data['file']}"})
            if self.path == "/api/load":
                applied, added = e.load_table(data["file"])
                return self._json({"message": f"из таблицы: применено {applied}, добавлено {added}"})
            if self.path == "/api/merge":
                written, lines = e.merge()
                return self._json({"message": f"записано правил в словарь: {written}", "log": lines})
            if self.path == "/api/rescan":
                return self._json({"message": f"незакрытых путей: {e.scan()}"})
        except (KeyError, OSError, ValueError, dmmparser.DmmParseError, mapping_rules.MappingError) as error:
            return self._json({"error": f"{type(error).__name__}: {error}"}, HTTPStatus.BAD_REQUEST)
        self._json({"error": "unknown endpoint"}, HTTPStatus.NOT_FOUND)


def serve(editor: Editor, host: str, port: int) -> ThreadingHTTPServer:
    Handler.editor = editor
    return ThreadingHTTPServer((host, port), Handler)
