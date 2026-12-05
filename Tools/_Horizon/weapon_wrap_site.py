#!/usr/bin/env python3
"""
_Horizon: сайт обёрток оружия для GitHub Pages — каталог, визуальный редактор и библиотека скинов игроков.

Превью в редакторе и библиотеке считает НАСТОЯЩИЙ игровой шейдер weapon_wrap.swsl, переведённый в WebGL2,
поэтому после правки шейдера или wraps.yml достаточно пересобрать сайт.

Использование:
    python3 Tools/_Horizon/weapon_wrap_site.py папка_сайта     # весь сайт (index, editor, library, assets, data)
    python3 Tools/_Horizon/weapon_wrap_editor.py editor.html   # только редактор одним файлом

Репозиторий библиотеки (owner/name) берётся из переменной окружения WRAPS_SITE_REPO
или из Tools/_Horizon/wraps_site/config.json. Как всё развернуть — wraps_site/template/README.md.
"""
import io
import json
import os
import re
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import weapon_wrap_preview as wp  # noqa: E402
import weapon_wrap_catalog as catalog  # noqa: E402
import yaml  # noqa: E402
from PIL import Image  # noqa: E402

HERE = Path(__file__).resolve().parent / "wraps_site"
SHADER = wp.ROOT / "Resources" / "Textures" / "_Horizon" / "Shaders" / "weapon_wrap.swsl"
ZLIB_ENGINE = wp.ROOT / "RobustToolbox" / "Robust.Client" / "Graphics" / "Clyde" / "Shaders" / "z-library.glsl"
FTL_EN = wp.ROOT / "Resources" / "Locale" / "en-US" / "_Horizon" / "weapon-wrap.ftl"
ZLIB_RE = re.compile(r"highp vec4 zFromSrgb.*?\n}\n\s*highp vec4 zToSrgb.*?\n}\n", re.S)

# Поля прототипа, которые влияют на шейдер (снаряды, звуки и т. п. редактор не трогает).
FIELDS = ["pattern", "primary", "secondary", "tertiary", "metallic", "strength", "brightness", "alpha",
          "patternScale", "detail", "flatten", "cellShade", "trim", "parts", "parts2", "parts3", "partsAreas",
          "partsThreshold", "fade", "fadeDetails", "fadeAxis", "accent", "remap", "paletteBody", "paletteAccent",
          "inhandColor"]

CUSTOM_EXAMPLE = """// Свой узор. Возвращает цвет корпуса в точке, яркость и объём спрайта шейдер добавит сам.
// pix   — координаты в пикселях спрайта (уже с учётом «Масштаба» и «Детализации»)
// local — 0..1 по кадру: x вправо (к стволу), y вниз
// l     — яркость исходного пикселя 0..1,  t — время в секундах
// glow  — доля «светящегося» цвета 0..1 (не темнеет в тенях)
// Доступно: primary, secondary, tertiary, wrapHash(vec2), wrapNoise(vec2), wrapFbm(vec2), wrapHsv2Rgb(h, s, v)
vec3 customPattern(vec2 pix, vec2 local, float l, float t, inout float glow)
{
    float n = wrapFbm(pix / 6.0 + vec2(t * 0.15, 0.0));
    float band = smoothstep(0.42, 0.5, fract(n * 3.0 + local.x));
    glow = band * 0.6;
    return mix(primary, mix(secondary, tertiary, local.x), band);
}
"""

FONTS = ('<link rel="preconnect" href="https://fonts.googleapis.com">\n'
         '<link rel="stylesheet" href="https://fonts.googleapis.com/css2?family=Inter:wght@400;500;600'
         '&family=JetBrains+Mono:wght@400&family=Unbounded:wght@500;600&display=swap">\n')
PAGES = [("index.html", "Каталог"), ("editor.html", "Редактор"), ("library.html", "Библиотека")]


def site_config():
    cfg = json.loads((HERE / "config.json").read_text(encoding="utf-8"))
    repo = os.environ.get("WRAPS_SITE_REPO", "").strip() or cfg.get("repo", "")
    likes = (os.environ.get("WRAPS_LIKES_API", "").strip() or cfg.get("likesApi", "")).rstrip("/")
    out = {"repo": repo} if re.fullmatch(r"[\w.-]+/[\w.-]+", repo or "") else {}
    if re.fullmatch(r"https://[\w.-]+(:\d+)?(/[\w./-]*)?", likes or ""):
        out["likesApi"] = likes  # воркер лайков (wraps_site/worker/worker.js); без него лайк — 👍 на issue
    return out


def zlib_srgb():
    """zFromSrgb/zToSrgb: из движка, если сабмодуль есть, иначе из копии (для CI). Копия обязана совпадать."""
    copy = ZLIB_RE.search((HERE / "zlib_srgb.glsl").read_text(encoding="utf-8")).group(0)
    if ZLIB_ENGINE.exists():
        engine = ZLIB_RE.search(ZLIB_ENGINE.read_text(encoding="utf-8")).group(0)
        if engine.strip() != copy.strip():
            raise SystemExit("wraps_site/zlib_srgb.glsl устарела: скопируйте zFromSrgb/zToSrgb из z-library.glsl движка")
    return copy


def glsl_source():
    """weapon_wrap.swsl -> фрагментный шейдер GLSL ES 3.00 (те же замены, что в команде проверки check2.frag)."""
    body = SHADER.read_text(encoding="utf-8")
    body = re.sub(r"^(uniform [^=;]*)=[^;]*;", r"\1;", body, flags=re.M)
    branch = "    if (pattern > 0.5 && pattern < 1.5)"
    assert branch in body, "не найдена первая ветка узоров"
    # Узор 999 — «свой» из редактора: функция customPattern подставляется на место //@CUSTOM@.
    body = body.replace(branch, "    if (pattern > 998.5)\n    {\n        c = customPattern(pix, local, l, TIME, glow);\n    }\n"
                                "    else if (pattern > 0.5 && pattern < 1.5)", 1)
    body = body.replace("void fragment()", "//@CUSTOM@\n\nvoid wrapFragment()", 1)
    head = ("#version 300 es\nprecision highp float;\n"
            "uniform sampler2D TEXTURE;\nuniform highp vec2 TEXTURE_PIXEL_SIZE;\nuniform highp float TIME;\n"
            "in highp vec2 UV;\nin highp vec2 UV2;\nout highp vec4 fragColor;\nhighp vec4 COLOR;\n")
    # Текстура в WebGL не sRGB: чтобы шейдер получил то же, что в движке, переводим в линейное и обратно.
    head += zlib_srgb() + "#define zTexture(uv) zFromSrgb(texture(TEXTURE, uv))\n"
    return head + body + "\nvoid main()\n{\n    wrapFragment();\n    fragColor = zToSrgb(COLOR);\n}\n"


def load_raw_wraps():
    """Обёртки из wraps.yml с полями как в YAML (наследование parent раскрыто) и названиями ru/en."""
    data = yaml.safe_load(wp.WRAPS.read_text(encoding="utf-8"))
    names = {}
    for path, lang in ((wp.FTL, "ru"), (FTL_EN, "en")):
        if path.exists():
            for line in path.read_text(encoding="utf-8").splitlines():
                if " = " in line and not line.startswith("#"):
                    k, v = line.split(" = ", 1)
                    names.setdefault(k.strip(), {})[lang] = v.strip()
    raw = {p["id"]: p for p in data if p.get("type") == "weaponWrap"}

    def resolve(p):
        parents = p.get("parent")
        if not parents:
            return dict(p)
        merged = {}
        for par in ([parents] if isinstance(parents, str) else parents):
            merged.update(resolve(raw[par]))
        merged.update({k: v for k, v in p.items() if k != "parent"})
        return merged

    out = []
    for p in data:
        if p.get("type") != "weaponWrap" or p.get("abstract"):
            continue
        r = resolve(p)
        n = names.get(r.get("name", ""), {})
        w = {"id": r["id"], "ru": n.get("ru", r["id"]), "en": n.get("en", r["id"]),
             "drawn": bool(r.get("sprites") or r.get("transformSprite"))}
        w.update({k: r[k] for k in FIELDS if k in r})
        out.append(w)
    return out


def sprite_png(rsi, state):
    if state is None:
        return None
    path = wp.TEX / rsi / f"{state}.png"
    if not path.exists():
        return None
    meta = json.loads((wp.TEX / rsi / "meta.json").read_text())
    buf = io.BytesIO()
    Image.open(path).convert("RGBA").crop((0, 0, meta["size"]["x"], meta["size"]["y"])).save(buf, "PNG")
    return buf.getvalue()


def guns(lst, put):
    """put(bytes, имя) -> ссылка на картинку (data: URI или путь к файлу)."""
    res = []
    for g in lst:
        slug = re.sub(r"[^a-z0-9]+", "-", g[1].lower().replace(".rsi", "")).strip("-")
        item = {"name": g[0]}
        for key, state in (("base", g[2]), ("mag", g[3])):
            png = sprite_png(g[1], state)
            item[key] = put(png, f"{slug}-{state}.png") if png else None
        res.append(item)
    return res


def wrap_data(put, config):
    return {
        "shader": glsl_source(), "official": load_raw_wraps(), "patterns": wp.PATTERNS,
        "patternRu": {k: v for k, v in catalog.PATTERN_RU.items() if k in wp.PATTERNS},
        "animated": sorted(wp.ANIMATED), "customExample": CUSTOM_EXAMPLE,
        "guns": guns(wp.GUNS, put), "gunsAnco": guns(wp.GUNS_ANCO, put), "config": config,
    }


def nav(current):
    links = "".join(f'<a href="{href}"{" aria-current=page" if href == current else ""}>{title}</a>' for href, title in PAGES)
    return f'<nav class="nav" aria-label="Разделы">{links}</nav>'


def page(title, body, head_extra, scripts):
    return f'<!doctype html>\n<html lang="ru">\n<head>\n<meta charset="utf-8">\n<meta name="viewport" content="width=device-width, initial-scale=1">\n' \
           f'<title>{title}</title>\n{FONTS}{head_extra}</head>\n<body>\n{body}\n{scripts}\n</body>\n</html>\n'


def read(name):
    return (HERE / name).read_text(encoding="utf-8")


def build_editor_single(out):
    """Редактор одним файлом (всё вшито): для артефакта или чтобы открыть без сервера."""
    import base64
    data = wrap_data(lambda b, _: "data:image/png;base64," + base64.b64encode(b).decode(), site_config())
    body = read("editor.html").replace("__NAV__", "")
    scripts = (f"<script>window.WRAP_DATA = {json.dumps(data, ensure_ascii=False)};</script>\n"
               f"<script>{read('wrap-gl.js')}</script>\n<script>{read('editor.js')}</script>")
    out.write_text(page("Редактор обёрток", body, f"<style>{read('site.css')}</style>\n", scripts), encoding="utf-8")
    print(f"saved {out} ({out.stat().st_size // 1024} KB)")


# Загрузчик для страниц сайта: тянет данные, кладёт их в window.WRAP_DATA и по очереди подключает скрипты.
LOADER = """<script>
(async () => {
  const json = p => fetch(p).then(r => { if (!r.ok) throw new Error(p + ': ' + r.status); return r.json(); });
  try {
    const [meta, official, shader, config] = await Promise.all([json('data/meta.json'), json('data/official.json'),
      fetch('assets/shader.glsl').then(r => r.text()), json('data/config.json').catch(() => ({}))]);
    window.WRAP_DATA = { ...meta, official, shader, config };
    for (const src of __SCRIPTS__) await new Promise((ok, fail) => { const s = document.createElement('script'); s.src = src; s.onload = ok; s.onerror = () => fail(new Error(src)); document.body.append(s); });
  } catch (e) {
    const p = document.createElement('p'); p.className = 'err'; p.style.padding = '16px';
    p.textContent = 'Не удалось загрузить данные страницы (' + e.message + '). Откройте сайт через веб-сервер, а не как файл.';
    document.body.prepend(p);
  }
})();
</script>"""

CATALOG_NAV_CSS = """<style>
.site-nav { display: flex; flex-wrap: wrap; gap: 4px 12px; align-items: center; padding: 12px max(16px, env(safe-area-inset-left, 0px));
  border-bottom: 1px solid #2E333E; background: #17191F; font-family: "Inter", system-ui, sans-serif; }
.site-nav b { font-family: "Unbounded", system-ui, sans-serif; font-size: 15px; color: #E4E7ED; margin-right: 8px; }
.site-nav a { color: #959CAA; text-decoration: none; padding: 5px 10px; border-radius: 6px; border: 1px solid transparent; font-size: 14px; }
.site-nav a:hover { color: #E4E7ED; }
.site-nav a[aria-current=page] { color: #E4E7ED; background: #22262F; border-color: #2E333E; }
.site-nav a:focus-visible { outline: 2px solid #F0B23C; outline-offset: 2px; }
</style>"""


def build_site(outdir):
    outdir = Path(outdir)
    assets, data = outdir / "assets", outdir / "data"
    for d in (assets / "sprites", data):
        d.mkdir(parents=True, exist_ok=True)

    def put(b, name):
        (assets / "sprites" / name).write_bytes(b)
        return "assets/sprites/" + name

    config = site_config()
    full = wrap_data(put, config)
    (assets / "shader.glsl").write_text(full.pop("shader"), encoding="utf-8")
    (data / "official.json").write_text(json.dumps(full.pop("official"), ensure_ascii=False), encoding="utf-8")
    (data / "config.json").write_text(json.dumps(full.pop("config"), ensure_ascii=False), encoding="utf-8")
    (data / "meta.json").write_text(json.dumps(full, ensure_ascii=False), encoding="utf-8")
    if not (data / "library.json").exists():
        (data / "library.json").write_text('{"updated": null, "skins": []}\n', encoding="utf-8")
    for name in ("wrap-gl.js", "editor.js", "library.js", "site.css"):
        (assets / name).write_text(read(name), encoding="utf-8")

    css = '<link rel="stylesheet" href="assets/site.css">\n'
    for fname, title, body, scripts in (
            ("editor.html", "Редактор обёрток", read("editor.html"), ["assets/wrap-gl.js", "assets/editor.js"]),
            ("library.html", "Библиотека скинов", read("library.html"), ["assets/wrap-gl.js", "assets/library.js"])):
        html = page(title, body.replace("__NAV__", nav(fname)), css, LOADER.replace("__SCRIPTS__", json.dumps(scripts)))
        (outdir / fname).write_text(html, encoding="utf-8")

    # Каталог: картинки отдельными файлами, сверху навигация сайта.
    catalog.ASSETS = (assets / "catalog", "assets/catalog/")
    links = "".join(f'<a href="{h}"{" aria-current=page" if h == "index.html" else ""}>{t}</a>' for h, t in PAGES)
    catalog.build(outdir / "index.html", nav=CATALOG_NAV_CSS + f'<nav class="site-nav" aria-label="Разделы"><b>StarHorizon</b>{links}</nav>')
    catalog.ASSETS = None
    (outdir / ".nojekyll").write_text("", encoding="utf-8")
    size = sum(f.stat().st_size for f in outdir.rglob("*") if f.is_file())
    print(f"site: {outdir} ({size // 1024} KB, репозиторий библиотеки: {config.get('repo') or 'не задан'})")


if __name__ == "__main__":
    build_site(sys.argv[1] if len(sys.argv) > 1 else "site")
