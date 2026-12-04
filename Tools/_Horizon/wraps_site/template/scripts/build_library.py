#!/usr/bin/env python3
"""
Бот библиотеки скинов: собирает data/library.json из issues с меткой «skin».

Для каждого открытого issue (кроме помеченных «hidden») разбирает форму, проверяет YAML обёртки,
ставит метку skin-ok / skin-invalid и оставляет один комментарий с результатом (обновляется при правке issue).
Лайки — реакции 👍 на issue.

Только стандартная библиотека Python. Переменные окружения:
    GITHUB_TOKEN, GITHUB_REPOSITORY  — в Actions задаются сами;
    WRAPS_FIXTURE=путь.json          — взять issues из файла (проверка без сети), комментарии и метки только печатаются;
    DRY_RUN=1                        — ничего не менять на GitHub, только собрать library.json.
"""
import datetime
import hashlib
import json
import os
import re
import sys
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
API = "https://api.github.com"
REPO = os.environ.get("GITHUB_REPOSITORY", "")
TOKEN = os.environ.get("GITHUB_TOKEN", "")
FIXTURE = os.environ.get("WRAPS_FIXTURE")
DRY = bool(FIXTURE) or os.environ.get("DRY_RUN") == "1"
MARK = "<!-- wrap-bot"

META = json.loads((ROOT / "data" / "meta.json").read_text(encoding="utf-8"))
OFFICIAL = {w["id"]: w for w in json.loads((ROOT / "data" / "official.json").read_text(encoding="utf-8"))}
PATTERNS = set(META["patterns"]) | {"Custom"}
AREAS = {"Barrel", "Grip", "Stripes", "Butt", "Dark"}
SOURCES = {"Gray", "White", "Red", "Yellow", "Green", "Blue"}
COLORS = {"primary", "secondary", "tertiary", "trim", "parts", "parts2", "parts3", "fade", "accent", "inhandColor"}
RANGES = {"strength": (0, 1), "brightness": (0.1, 5), "alpha": (0.05, 1), "patternScale": (0.05, 10), "detail": (0.25, 8),
          "flatten": (0, 1), "cellShade": (0, 1), "partsThreshold": (0, 1), "fadeDetails": (0, 1)}
FIELDS = COLORS | set(RANGES) | {"pattern", "metallic", "partsAreas", "fadeAxis", "remap", "paletteBody", "paletteAccent"}
HEX = re.compile(r"^#[0-9A-Fa-f]{6}$")
MAX_GLSL = 4000


def api(method, path, body=None):
    req = urllib.request.Request(API + path, method=method, data=json.dumps(body).encode() if body is not None else None,
                                 headers={"Authorization": f"Bearer {TOKEN}", "Accept": "application/vnd.github+json",
                                          "X-GitHub-Api-Version": "2022-11-28", "User-Agent": "wrap-library-bot"})
    with urllib.request.urlopen(req, timeout=30) as r:
        data = r.read()
        return json.loads(data) if data else None


def fetch_issues():
    if FIXTURE:
        return json.loads(Path(FIXTURE).read_text(encoding="utf-8"))
    issues, page = [], 1
    while True:
        batch = api("GET", f"/repos/{REPO}/issues?labels=skin&state=all&per_page=100&page={page}")
        issues += [i for i in batch if "pull_request" not in i]
        if len(batch) < 100:
            return issues
        page += 1


def sections(body):
    """Поля формы issue: «### Заголовок» → текст (без ```-ограждений и «_No response_»)."""
    out, cur = {}, None
    for line in (body or "").replace("\r", "").split("\n"):
        m = re.match(r"^###\s+(.+?)\s*$", line)
        if m:
            cur = m.group(1)
            out[cur] = []
        elif cur:
            out[cur].append(line)
    res = {}
    for k, lines in out.items():
        text = "\n".join(lines).strip()
        m = re.match(r"^```[\w-]*\n(.*?)\n?```$", text, re.S)
        if m:
            text = m.group(1).strip("\n")
        res[k] = "" if text == "_No response_" else text
    return res


def scalar(v):
    v = re.sub(r"\s+#.*$", "", v).strip()
    if len(v) >= 2 and v[0] == v[-1] and v[0] in "\"'":
        return v[1:-1]
    if v in ("true", "false"):
        return v == "true"
    if v.startswith("[") and v.endswith("]"):
        return [x for x in (scalar(p) for p in v[1:-1].split(",")) if x != ""]
    try:
        return float(v) if re.fullmatch(r"-?\d+(\.\d+)?([eE]-?\d+)?", v) else v
    except ValueError:
        return v


def parse_yaml(text):
    """То же подмножество YAML, что parseYaml в wrap-gl.js: одна запись weaponWrap."""
    entry, nest = None, None
    for raw in text.replace("\r", "").split("\n"):
        if not raw.strip() or raw.strip().startswith("#"):
            continue
        m = re.match(r"^-\s+(\w+):\s*(.*)$", raw)
        if m:
            if entry is not None:
                raise ValueError("в одном скине должна быть одна запись «- type: weaponWrap»")
            entry, nest = {m.group(1): scalar(m.group(2))}, None
            continue
        if entry is None:
            continue
        m = re.match(r"^ {2}(\w+):\s*(.*)$", raw)
        if m:
            v = re.sub(r"\s+#.*$", "", m.group(2)).strip()
            if v == "":
                nest = m.group(1)
                entry[nest] = None
            else:
                nest = None
                entry[m.group(1)] = scalar(v)
            continue
        m = re.match(r"^\s{2,}-\s*(.*)$", raw)
        if nest and m:
            entry[nest] = (entry[nest] if isinstance(entry[nest], list) else []) + [scalar(m.group(1))]
            continue
        m = re.match(r"^\s{4,}(\w+):\s*(.*)$", raw)
        if nest and m:
            if not isinstance(entry[nest], dict):
                entry[nest] = {}
            entry[nest][m.group(1)] = scalar(m.group(2))
            continue
        raise ValueError(f"не понял строку: {raw.strip()[:60]}")
    if entry is None:
        raise ValueError("не найдена запись «- type: weaponWrap»")
    return entry


def validate(entry, glsl):
    errors = []
    if entry.get("type", "weaponWrap") != "weaponWrap":
        errors.append("type должен быть weaponWrap")
    base = {}
    if entry.get("parent"):
        if entry["parent"] not in OFFICIAL:
            errors.append(f"parent «{entry['parent']}» — нет такой обёртки в игре")
        else:
            base = {k: v for k, v in OFFICIAL[entry["parent"]].items() if k in FIELDS}
    wid = str(entry.get("id", ""))
    if not re.fullmatch(r"[A-Za-z][A-Za-z0-9_]{1,40}", wid):
        errors.append("id: латиница и цифры, 2–41 символ, с буквы")
    wrap = dict(base)
    for k, v in entry.items():
        if k in ("type", "id", "name", "parent"):
            continue
        if k not in FIELDS:
            errors.append(f"неизвестное поле «{k}»")
            continue
        wrap[k] = v
    for k in COLORS & wrap.keys():
        if not (isinstance(wrap[k], str) and HEX.match(wrap[k])):
            errors.append(f"{k}: нужен цвет вида \"#RRGGBB\"")
    for k, (lo, hi) in RANGES.items():
        if k in wrap:
            if isinstance(wrap[k], int) and not isinstance(wrap[k], bool):
                wrap[k] = float(wrap[k])
            if not isinstance(wrap[k], float) or not lo <= wrap[k] <= hi:
                errors.append(f"{k}: число от {lo} до {hi}")
    pattern = wrap.get("pattern", "Solid")
    if pattern not in PATTERNS:
        errors.append(f"pattern: неизвестный узор «{pattern}»")
    if "metallic" in wrap and not isinstance(wrap["metallic"], bool):
        errors.append("metallic: true или false")
    if "partsAreas" in wrap and not (isinstance(wrap["partsAreas"], list) and set(wrap["partsAreas"]) <= AREAS):
        errors.append(f"partsAreas: список из {', '.join(sorted(AREAS))}")
    if "fadeAxis" in wrap and wrap["fadeAxis"] not in ("Right", "Down"):
        errors.append("fadeAxis: Right или Down")
    if "remap" in wrap:
        r = wrap["remap"]
        if not isinstance(r, dict) or not set(r) <= SOURCES or not all(isinstance(c, str) and HEX.match(c) for c in r.values()):
            errors.append(f"remap: {{{', '.join(sorted(SOURCES))}}} → \"#RRGGBB\"")
    for k in ("paletteBody", "paletteAccent"):
        if k in wrap and not (isinstance(wrap[k], list) and len(wrap[k]) == 4 and all(isinstance(c, str) and HEX.match(c) for c in wrap[k])):
            errors.append(f"{k}: ровно 4 цвета \"#RRGGBB\"")
    if pattern == "Custom":
        if not glsl:
            errors.append("pattern Custom: добавьте код в поле «Свой узор (GLSL)»")
        elif len(glsl) > MAX_GLSL:
            errors.append(f"GLSL длиннее {MAX_GLSL} символов")
        elif re.search(r"^\s*#", glsl, re.M):
            errors.append("GLSL: директивы препроцессора (#…) не поддерживаются")
        elif "customPattern" not in glsl:
            errors.append("GLSL: нужна функция customPattern(...)")
    for k in ("strength", "brightness", "alpha", "patternScale", "detail", "flatten", "cellShade", "partsThreshold", "fadeDetails"):
        if isinstance(wrap.get(k), float) and wrap[k].is_integer():
            wrap[k] = int(wrap[k])
    wrap["id"] = wid
    return wrap, errors


def report(issue, ok, errors, digest):
    """Метка и один комментарий бота на версию issue (повторно не пишет, если содержимое не менялось)."""
    labels = {lb["name"] for lb in issue.get("labels", [])}
    want, drop = ("skin-ok", "skin-invalid") if ok else ("skin-invalid", "skin-ok")
    text = (f"{MARK} {digest} -->\n" + ("✅ Скин принят и появится в библиотеке в течение пары минут."
            if ok else "❌ Скин не прошёл проверку:\n\n" + "\n".join(f"- {e}" for e in errors) +
            "\n\nИсправьте описание issue (✏️ → Edit) — бот проверит снова."))
    if DRY:
        print(f"#{issue['number']}: {'OK' if ok else 'ОШИБКИ'} — {'; '.join(errors) or 'принят'}")
        return
    n = issue["number"]
    if want not in labels:
        api("POST", f"/repos/{REPO}/issues/{n}/labels", {"labels": [want]})
    if drop in labels:
        try:
            api("DELETE", f"/repos/{REPO}/issues/{n}/labels/{drop}")
        except Exception:
            pass
    comments = api("GET", f"/repos/{REPO}/issues/{n}/comments?per_page=100") or []
    mine = [c for c in comments if (c.get("body") or "").startswith(MARK)]
    if mine and digest in mine[-1]["body"]:
        return
    if mine:
        api("PATCH", f"/repos/{REPO}/issues/comments/{mine[-1]['id']}", {"body": text})
    else:
        api("POST", f"/repos/{REPO}/issues/{n}/comments", {"body": text})


def main():
    if not FIXTURE and not (REPO and TOKEN):
        sys.exit("нужны GITHUB_REPOSITORY и GITHUB_TOKEN (или WRAPS_FIXTURE для проверки)")
    skins = []
    for issue in fetch_issues():
        labels = {lb["name"] for lb in issue.get("labels", [])}
        if issue.get("state") != "open" or "hidden" in labels:
            continue
        f = sections(issue.get("body"))
        name = (f.get("Название") or issue.get("title", "").removeprefix("Скин:").strip())[:60]
        glsl = f.get("Свой узор (GLSL)", "")
        digest = hashlib.sha1((issue.get("body") or "").encode()).hexdigest()[:12]
        try:
            wrap, errors = validate(parse_yaml(f.get("YAML обёртки", "")), glsl)
        except ValueError as e:
            wrap, errors = None, [str(e)]
        if not name:
            errors.append("пустое название")
        report(issue, not errors, errors, digest)
        if errors:
            continue
        skins.append({
            "issue": issue["number"], "url": issue["html_url"], "ru": name,
            "author": (f.get("Ник в игре") or issue["user"]["login"])[:40], "login": issue["user"]["login"],
            "description": (f.get("Описание") or "")[:300], "likes": (issue.get("reactions") or {}).get("+1", 0),
            "created": issue["created_at"], "glsl": glsl if wrap.get("pattern") == "Custom" else "", "wrap": wrap,
        })
    skins.sort(key=lambda s: (-s["likes"], s["created"]))
    out = ROOT / "data" / "library.json"
    old = json.loads(out.read_text(encoding="utf-8")) if out.exists() else {}
    if old.get("skins") == skins:
        print(f"без изменений: {len(skins)} скинов")
        return
    now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    out.write_text(json.dumps({"updated": now, "skins": skins}, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
    print(f"library.json: {len(skins)} скинов")


if __name__ == "__main__":
    main()
