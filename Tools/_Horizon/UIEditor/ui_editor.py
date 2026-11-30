#!/usr/bin/env python3
"""
SS14 UI Editor — визуальный редактор интерфейсов, логики (блоки/узлы) и предметов для Space Station 14.

Отдельная программа: работает с любой сборкой SS14 (папкой репозитория), сборки выбираются в самом редакторе.
Запуск:  python ui_editor.py   (или START.bat / start.sh)  →  http://127.0.0.1:8714

Сервер слушает только localhost. Пишет только .xaml / .xaml.cs / .logic.cs внутри Content.* выбранной сборки
и сгенерированные им же файлы предметов (с пометкой «Сгенерировано SS14 UI Editor»).
Только стандартная библиотека Python 3.8+.
"""

import argparse
import json
import mimetypes
import os
import re
import sys
import threading
import webbrowser
from http.server import HTTPServer, BaseHTTPRequestHandler
from socketserver import ThreadingMixIn
from urllib.parse import urlparse, parse_qs, unquote

VERSION = "1.1"
HERE = os.path.dirname(os.path.abspath(__file__))
STATIC = os.path.join(HERE, "static")
REPO = None          # папка активной сборки
PREFIX = "_Horizon"  # папка проекта внутри Content.* (например _Horizon, _NF) — для файлов предметов

SKIP_DIRS = {".git", "bin", "obj", "node_modules", "RobustToolbox", ".vs", ".idea"}
WRITE_ROOTS = ("Content.Client", "Content.Replay", "Content.Shared", "Content.Server")
ALLOWED_EXT = (".xaml", ".xaml.cs", ".logic.cs")
LOAD_ANCHOR = "RobustXamlLoader.Load(this);"
GEN_MARK = "Сгенерировано SS14 UI Editor"
PREFIX_RE = re.compile(r"^_?[A-Za-z][A-Za-z0-9_]*$")
ITEM_PATTERNS = ()
_rsi_cache = None


def item_patterns(prefix):
    """Файлы предмета, которые генерирует редактор (перезаписываются, только если созданы им же)."""
    p = re.escape(prefix)
    return (
        re.compile(r"^Content\.Shared/" + p + r"/UIItems/\w+\.cs$"),
        re.compile(r"^Content\.Server/" + p + r"/UIItems/\w+\.cs$"),
        re.compile(r"^Content\.Client/[\w./]+BoundUserInterface\.cs$"),
        re.compile(r"^Resources/Prototypes/" + p + r"/UIItems/\w+\.yml$"),
    )


# ---------------------------------------------------------------------------
#  Сборки
# ---------------------------------------------------------------------------
def config_path():
    """config.json рядом с программой (переносная установка); если папка только для чтения — в домашней."""
    local = os.path.join(HERE, "config.json")
    try:
        if os.path.exists(local) or os.access(HERE, os.W_OK):
            return local
    except OSError:
        pass
    return os.path.join(os.path.expanduser("~"), ".ss14-ui-editor.json")


def load_config():
    try:
        with open(config_path(), encoding="utf-8") as fh:
            cfg = json.load(fh)
    except (OSError, ValueError):
        cfg = {}
    cfg.setdefault("builds", [])
    cfg.setdefault("active", None)
    return cfg


def save_config(cfg):
    with open(config_path(), "w", encoding="utf-8") as fh:
        json.dump(cfg, fh, ensure_ascii=False, indent=1)


def norm(path):
    return os.path.normcase(os.path.realpath(os.path.expanduser(path)))


def _contains_text(folder, needle, ext=".cs", limit=30000):
    """Есть ли needle хотя бы в одном файле папки (с ограничением на число просмотренных файлов)."""
    seen = 0
    for root, dirs, files in os.walk(folder):
        dirs[:] = [d for d in dirs if d not in SKIP_DIRS]
        for f in files:
            if not f.endswith(ext):
                continue
            seen += 1
            if seen > limit:
                return None
            try:
                with open(os.path.join(root, f), encoding="utf-8", errors="ignore") as fh:
                    if needle in fh.read():
                        return True
            except OSError:
                pass
    return False


def detect_build(path):
    """Проверяет, что папка — сборка SS14, и предлагает папки проекта."""
    if not path or not os.path.isdir(path):
        return {"ok": False, "reason": "папка не найдена"}
    missing = [d for d in ("Content.Client", "Content.Shared", "Content.Server", "Resources") if not os.path.isdir(os.path.join(path, d))]
    if missing:
        return {"ok": False, "reason": "это не сборка SS14: нет " + ", ".join(missing)}
    prefixes = []
    for d in sorted(os.listdir(os.path.join(path, "Content.Client"))):
        if d.startswith("_") and os.path.isdir(os.path.join(path, "Content.Client", d)) and PREFIX_RE.match(d):
            prefixes.append(d)
    suggested = "_Horizon" if "_Horizon" in prefixes else "_UIEditor"
    return {"ok": True, "name": os.path.basename(os.path.normpath(path)), "prefixes": prefixes, "suggested": suggested,
            "hasRobust": os.path.isfile(os.path.join(path, "RobustToolbox", "Robust.Client", "Robust.Client.csproj"))}


_compat_cache = {}


def compat(path):
    """Подходит ли API сборки для кода, который генерирует редактор (предметы и окна)."""
    key = norm(path)
    if key not in _compat_cache:
        checks = {
            # BoundUserInterface.CreateWindow<T>() и Subs.BuiEvents — SS14 примерно с середины 2024 г.
            "createWindow": _contains_text(os.path.join(path, "Content.Client"), "CreateWindow<"),
            "buiEvents": _contains_text(os.path.join(path, "Content.Server"), "Subs.BuiEvents<"),
            "fancyWindow": os.path.isfile(os.path.join(path, "Content.Client", "UserInterface", "Controls", "FancyWindow.xaml")),
        }
        _compat_cache[key] = checks
    return _compat_cache[key]


def langs(path):
    base = os.path.join(path, "Resources", "Locale")
    return sorted(d for d in os.listdir(base) if os.path.isdir(os.path.join(base, d))) if os.path.isdir(base) else []


def activate(build):
    """Делает сборку активной и сбрасывает кэши."""
    global REPO, PREFIX, ITEM_PATTERNS, _rsi_cache
    REPO = os.path.realpath(build["path"]) if build else None
    PREFIX = build.get("prefix") or "_UIEditor" if build else "_UIEditor"
    ITEM_PATTERNS = item_patterns(PREFIX)
    _rsi_cache = None
    _loc_cache.clear()


def active_build(cfg):
    for b in cfg["builds"]:
        if cfg["active"] and norm(b["path"]) == norm(cfg["active"]):
            return b
    return None


def find_enclosing_repo():
    """Если программа лежит внутри репозитория SS14 (Tools/...), возвращает его корень."""
    cur = HERE
    for _ in range(6):
        cur = os.path.dirname(cur)
        if detect_build(cur).get("ok"):
            return cur
    return None


def list_dir(path):
    """Содержимое папки для встроенного проводника."""
    roots = []
    if os.name == "nt":
        for letter in "ABCDEFGHIJKLMNOPQRSTUVWXYZ":
            if os.path.isdir(letter + ":\\"):
                roots.append(letter + ":\\")
    else:
        roots.append("/")
    home = os.path.expanduser("~")
    if not path:
        path = home
    path = os.path.abspath(os.path.expanduser(path))
    dirs = []
    try:
        for d in sorted(os.listdir(path), key=str.lower):
            full = os.path.join(path, d)
            if d.startswith(".") or not os.path.isdir(full):
                continue
            is_build = all(os.path.isdir(os.path.join(full, x)) for x in ("Content.Client", "Resources"))
            dirs.append({"name": d, "path": full, "build": is_build})
    except OSError as e:
        return {"path": path, "parent": os.path.dirname(path), "dirs": [], "roots": roots, "home": home, "error": str(e)}
    parent = os.path.dirname(path)
    return {"path": path, "parent": parent if parent != path else None, "dirs": dirs, "roots": roots, "home": home,
            "isBuild": detect_build(path).get("ok", False)}


def list_rsi():
    global _rsi_cache
    if _rsi_cache is None:
        base = os.path.join(REPO, "Resources", "Textures")
        out = []
        for root, dirs, _files in os.walk(base):
            for d in list(dirs):
                if d.endswith(".rsi"):
                    out.append(os.path.relpath(os.path.join(root, d), base).replace(os.sep, "/"))
                    dirs.remove(d)
        _rsi_cache = sorted(out)
    return _rsi_cache


def cs_info(full):
    """Namespace, имя класса и наличие вызова InitializeLogic() в .xaml.cs."""
    with open(full, encoding="utf-8-sig") as fh:
        text = fh.read()
    ns = re.search(r"^\s*namespace\s+([\w.]+)", text, re.M)
    cls = re.search(r"partial\s+class\s+(\w+)", text)
    return {
        "exists": True,
        "namespace": ns.group(1) if ns else None,
        "className": cls.group(1) if cls else None,
        "hasCall": "InitializeLogic();" in text,
        "hasAnchor": LOAD_ANCHOR in text,
    }


def ensure_logic_call(full):
    """Вставляет InitializeLogic(); сразу после RobustXamlLoader.Load(this); если его ещё нет."""
    with open(full, encoding="utf-8-sig", newline="") as fh:
        text = fh.read()
    if "InitializeLogic();" in text:
        return "present"
    idx = text.find(LOAD_ANCHOR)
    if idx < 0:
        return "no-anchor"
    line_start = text.rfind("\n", 0, idx) + 1
    indent = re.match(r"[ \t]*", text[line_start:]).group(0)
    nl = "\r\n" if "\r\n" in text else "\n"
    end = idx + len(LOAD_ANCHOR)
    logic_name = os.path.basename(full)[: -len(".xaml.cs")] + ".logic.cs"
    text = text[:end] + nl + indent + "InitializeLogic(); // логика из блоков: " + logic_name + text[end:]
    with open(full, "w", encoding="utf-8", newline="") as fh:
        fh.write(text)
    return "added"

_loc_cache = {}


def is_inside(base, path):
    base = os.path.realpath(base)
    path = os.path.realpath(path)
    return os.path.commonpath([base, path]) == base


def list_xaml():
    result = []
    for root, dirs, files in os.walk(REPO):
        dirs[:] = [d for d in dirs if d not in SKIP_DIRS]
        for f in files:
            if f.endswith(".xaml"):
                full = os.path.join(root, f)
                result.append(os.path.relpath(full, REPO).replace(os.sep, "/"))
    result.sort()
    return result


def _locale_stamp(base):
    """Количество и максимальное время изменения .ftl — чтобы подхватывать новые ключи без перезапуска."""
    count, latest = 0, 0.0
    for root, _dirs, files in os.walk(base):
        for f in files:
            if f.endswith(".ftl"):
                count += 1
                try:
                    latest = max(latest, os.path.getmtime(os.path.join(root, f)))
                except OSError:
                    pass
    return count, latest


def load_locale(lang):
    base = os.path.join(REPO, "Resources", "Locale", lang)
    stamp = _locale_stamp(base) if os.path.isdir(base) else None
    cached = _loc_cache.get(lang)
    if cached and cached[0] == stamp:
        return cached[1]
    data = {}
    if not os.path.isdir(base):
        _loc_cache[lang] = (stamp, data)
        return data
    key_re = re.compile(r"^([A-Za-z0-9_\-]+)\s*=\s*(.*)$")
    for root, _dirs, files in os.walk(base):
        for f in files:
            if not f.endswith(".ftl"):
                continue
            try:
                with open(os.path.join(root, f), encoding="utf-8-sig") as fh:
                    cur_key = None
                    for line in fh:
                        line = line.rstrip("\n\r")
                        m = key_re.match(line)
                        if m:
                            cur_key = m.group(1)
                            data[cur_key] = m.group(2).strip()
                            continue
                        if cur_key and line.startswith((" ", "\t")):
                            s = line.strip()
                            if s.startswith(".") or s.startswith("[") or s.startswith("*["):
                                # атрибуты / варианты — берём первый вариант, если значения нет
                                if not data[cur_key] and "]" in s:
                                    data[cur_key] = s.split("]", 1)[1].strip()
                                continue
                            if s and not data[cur_key]:
                                data[cur_key] = s
                            elif s and not data[cur_key].endswith("->"):
                                data[cur_key] += " " + s
                        else:
                            cur_key = None
            except OSError:
                pass
    _loc_cache[lang] = (stamp, data)
    return data


class Handler(BaseHTTPRequestHandler):
    server_version = "SHUIEditor/1.0"

    def log_message(self, fmt, *args):
        if os.environ.get("UI_EDITOR_VERBOSE"):
            sys.stderr.write("[ui-editor] " + fmt % args + "\n")

    # --- helpers -------------------------------------------------------
    def _send(self, code, body, ctype="application/json; charset=utf-8"):
        if isinstance(body, str):
            body = body.encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def _json(self, obj, code=200):
        self._send(code, json.dumps(obj, ensure_ascii=False))

    def _error(self, code, msg):
        self._json({"error": msg}, code)

    def _check_origin(self):
        # Запрещаем запись со сторонних сайтов (CSRF на localhost)
        origin = self.headers.get("Origin")
        if origin is None:
            return True
        host = self.headers.get("Host", "")
        return urlparse(origin).netloc == host

    # --- GET -----------------------------------------------------------
    def do_GET(self):
        url = urlparse(self.path)
        q = parse_qs(url.query)
        path = unquote(url.path)

        if path == "/api/info":
            cfg = load_config()
            b = active_build(cfg)
            info = {"server": True, "version": VERSION, "build": b}
            if b:
                info["compat"] = compat(b["path"])
                info["langs"] = langs(b["path"])
            return self._json(info)

        if path == "/api/builds":
            cfg = load_config()
            return self._json({"builds": cfg["builds"], "active": cfg["active"]})

        if path == "/api/detect":
            return self._json(detect_build(q.get("path", [""])[0]))

        if path == "/api/fs":
            return self._json(list_dir(q.get("path", [""])[0]))

        if path.startswith("/api/") and path != "/api/blockmodules" and REPO is None:
            return self._error(409, "не выбрана сборка SS14")
        if path.startswith("/tex/") and REPO is None:
            return self._error(404, "не выбрана сборка")

        if path == "/api/files":
            return self._json({"files": list_xaml()})

        if path == "/api/file":
            rel = q.get("path", [""])[0]
            full = os.path.join(REPO, rel)
            if not rel.endswith(ALLOWED_EXT) or not is_inside(REPO, full):
                return self._error(400, "bad path")
            if not os.path.isfile(full):
                return self._error(404, "not found")
            with open(full, encoding="utf-8-sig") as fh:
                return self._json({"path": rel, "content": fh.read()})

        if path == "/api/locale":
            lang = q.get("lang", ["ru-RU"])[0]
            if not re.fullmatch(r"[A-Za-z\-]+", lang):
                return self._error(400, "bad lang")
            return self._json(load_locale(lang))

        if path == "/api/csinfo":
            rel = q.get("path", [""])[0]
            full = os.path.join(REPO, rel)
            if not rel.endswith(".xaml.cs") or not is_inside(REPO, full):
                return self._error(400, "bad path")
            if not os.path.isfile(full):
                return self._json({"exists": False})
            return self._json(cs_info(full))

        if path == "/api/rsi":
            rel = q.get("path", [""])[0]
            if not rel:
                return self._json({"rsi": list_rsi()})
            base = os.path.join(REPO, "Resources", "Textures")
            meta = os.path.join(base, rel, "meta.json")
            if not rel.endswith(".rsi") or not is_inside(base, meta) or not os.path.isfile(meta):
                return self._error(404, "not found")
            with open(meta, encoding="utf-8-sig") as fh:
                data = json.load(fh)
            return self._json({"states": [st.get("name") for st in data.get("states", [])]})

        if path == "/api/blockmodules":
            mdir = os.path.join(STATIC, "blocks", "modules")
            names = sorted(f for f in os.listdir(mdir) if f.endswith(".js")) if os.path.isdir(mdir) else []
            return self._json({"modules": names})

        if path.startswith("/tex/"):
            rel = path[len("/tex/"):].lstrip("/")
            base = os.path.join(REPO, "Resources")
            full = os.path.join(base, rel)
            if not is_inside(base, full) or not os.path.isfile(full):
                # /Textures/... — пути в XAML начинаются от Resources
                return self._error(404, "not found")
            ctype = mimetypes.guess_type(full)[0] or "application/octet-stream"
            if not ctype.startswith("image/"):
                return self._error(400, "not an image")
            with open(full, "rb") as fh:
                return self._send(200, fh.read(), ctype)

        # static
        if path in ("", "/"):
            path = "/index.html"
        full = os.path.join(STATIC, path.lstrip("/"))
        if not is_inside(STATIC, full) or not os.path.isfile(full):
            return self._error(404, "not found")
        ctype = mimetypes.guess_type(full)[0] or "application/octet-stream"
        if ctype.startswith("text/") or ctype.endswith("javascript"):
            ctype += "; charset=utf-8"
        with open(full, "rb") as fh:
            self._send(200, fh.read(), ctype)

    # --- POST ----------------------------------------------------------
    def do_POST(self):
        if not self._check_origin():
            return self._error(403, "bad origin")
        url = urlparse(self.path)
        if url.path not in ("/api/save", "/api/ensure-logic-call") and not url.path.startswith("/api/builds/"):
            return self._error(404, "not found")
        length = int(self.headers.get("Content-Length", "0"))
        if length > 8 * 1024 * 1024:
            return self._error(413, "too large")
        try:
            data = json.loads(self.rfile.read(length).decode("utf-8"))
        except ValueError:
            return self._error(400, "bad json")

        if url.path.startswith("/api/builds/"):
            return self._builds_post(url.path[len("/api/builds/"):], data)
        if REPO is None:
            return self._error(409, "не выбрана сборка SS14")

        rel = str(data.get("path", "")).replace("\\", "/").lstrip("/")
        if url.path == "/api/ensure-logic-call":
            full = os.path.join(REPO, rel)
            if not rel.endswith(".xaml.cs") or rel.split("/")[0] not in WRITE_ROOTS or not is_inside(REPO, full):
                return self._error(400, "bad path")
            if not os.path.isfile(full):
                return self._json({"result": "missing"})
            return self._json({"result": ensure_logic_call(full)})
        content = data.get("content")
        overwrite = bool(data.get("overwrite", True))
        if not isinstance(content, str):
            return self._error(400, "no content")
        full = os.path.join(REPO, rel)
        if any(p.match(rel) for p in ITEM_PATTERNS):
            # сгенерированный файл предмета: не трогаем то, что написано руками
            if GEN_MARK not in content[:300]:
                return self._error(400, "файл предмета должен быть сгенерирован редактором")
            if os.path.isfile(full):
                with open(full, encoding="utf-8-sig") as fh:
                    if GEN_MARK not in fh.read(400):
                        return self._error(409, "файл " + rel + " написан вручную — не перезаписываю")
        else:
            if not rel.endswith(ALLOWED_EXT):
                return self._error(400, "можно сохранять только .xaml, .xaml.cs и .logic.cs")
            if not rel.split("/")[0] in WRITE_ROOTS:
                return self._error(400, "сохранять можно только внутри " + ", ".join(WRITE_ROOTS))
        if not is_inside(REPO, full):
            return self._error(400, "bad path")
        if os.path.exists(full) and not overwrite:
            return self._json({"path": rel, "skipped": True})
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "w", encoding="utf-8", newline="\n") as fh:
            fh.write(content)
        return self._json({"path": rel, "saved": True})


    def _builds_post(self, action, data):
        cfg = load_config()
        path = str(data.get("path", "")).strip()
        if action == "add":
            path = os.path.abspath(os.path.expanduser(path))
            det = detect_build(path)
            if not det["ok"]:
                return self._error(400, det["reason"])
            prefix = str(data.get("prefix") or det["suggested"]).strip()
            if not PREFIX_RE.match(prefix):
                return self._error(400, "папка проекта: латиница, цифры и _ (например _Horizon)")
            cfg["builds"] = [b for b in cfg["builds"] if norm(b["path"]) != norm(path)]
            cfg["builds"].append({"name": str(data.get("name") or det["name"]).strip() or det["name"], "path": path, "prefix": prefix})
            cfg["active"] = path
        elif action == "select":
            if not any(norm(b["path"]) == norm(path) for b in cfg["builds"]):
                return self._error(404, "нет такой сборки")
            if not detect_build(path)["ok"]:
                return self._error(400, "папка сборки больше не найдена: " + path)
            cfg["active"] = path
        elif action == "update":
            prefix = str(data.get("prefix", "")).strip()
            if prefix and not PREFIX_RE.match(prefix):
                return self._error(400, "папка проекта: латиница, цифры и _ (например _Horizon)")
            for b in cfg["builds"]:
                if norm(b["path"]) == norm(path):
                    if data.get("name"):
                        b["name"] = str(data["name"]).strip()
                    if prefix:
                        b["prefix"] = prefix
        elif action == "remove":
            cfg["builds"] = [b for b in cfg["builds"] if norm(b["path"]) != norm(path)]
            if cfg["active"] and norm(cfg["active"]) == norm(path):
                cfg["active"] = cfg["builds"][0]["path"] if cfg["builds"] else None
        else:
            return self._error(404, "not found")
        save_config(cfg)
        activate(active_build(cfg))
        return self._json({"builds": cfg["builds"], "active": cfg["active"]})


class Server(ThreadingMixIn, HTTPServer):
    daemon_threads = True


def main():
    ap = argparse.ArgumentParser(description="SS14 UI Editor")
    ap.add_argument("--port", type=int, default=8714)
    ap.add_argument("--no-browser", action="store_true", help="не открывать браузер")
    ap.add_argument("--build", help="папка сборки SS14 (добавить и сделать активной)")
    args = ap.parse_args()

    cfg = load_config()
    add = args.build or (find_enclosing_repo() if not cfg["builds"] else None)
    if add:
        det = detect_build(os.path.abspath(add))
        if det["ok"]:
            path = os.path.abspath(add)
            if not any(norm(b["path"]) == norm(path) for b in cfg["builds"]):
                cfg["builds"].append({"name": det["name"], "path": path, "prefix": det["suggested"]})
            cfg["active"] = path
            save_config(cfg)
        else:
            print("Сборка не добавлена: " + det["reason"])
    activate(active_build(cfg))

    try:
        srv = Server(("127.0.0.1", args.port), Handler)
    except OSError:
        print("Порт %d занят — возможно, редактор уже запущен. Откройте http://127.0.0.1:%d/" % (args.port, args.port))
        if not args.no_browser:
            webbrowser.open("http://127.0.0.1:%d/" % args.port)
        return
    url = "http://127.0.0.1:%d/" % args.port
    print("SS14 UI Editor %s: %s" % (VERSION, url))
    print("Сборка: " + (REPO or "не выбрана (выберите в редакторе)"))
    print("Настройки: " + config_path())
    print("Ctrl+C или закрыть это окно — остановить")
    if not args.no_browser:
        threading.Timer(0.5, lambda: webbrowser.open(url)).start()
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
