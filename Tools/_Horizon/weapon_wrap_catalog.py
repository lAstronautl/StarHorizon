#!/usr/bin/env python3
"""
_Horizon: HTML-каталог всех обёрток (скинов) оружия.

Рендерит реальные спрайты оружия с каждой обёрткой тем же алгоритмом, что и шейдер
(см. weapon_wrap_preview.py), и собирает одну самодостаточную HTML-страницу.

Использование:
    python3 Tools/_Horizon/weapon_wrap_catalog.py [выход.html]
"""
import base64
import html
import io
import re
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import weapon_wrap_preview as wp  # noqa: E402
from PIL import Image  # noqa: E402

ROLLS = wp.ROOT / "Resources" / "Prototypes" / "_Horizon" / "Entities" / "Objects" / "Tools" / "weapon_wraps.yml"

GROUPS = [
    ("solid", "Однотонные", "Сплошной цвет и градиенты, в том числе металлик.", {0, 4}),
    ("camo", "Камуфляж", "Пятнистый и цифровой камуфляж.", {1, 6}),
    ("pattern", "Узоры", "Полосы, мрамор, пятна, соты, ромбы и другие рисунки.", {2, 3, 7, 9, 10, 11, 12, 13, 16, 18, 19, 20, 21, 22, 23, 27, 28, 30, 32, 42, 43, 44, 47, 48, 49, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62, 63, 65}),
    ("animated", "Анимированные", "Узор движется прямо на оружии.", wp.ANIMATED),
]

PATTERN_RU = {
    "Solid": "сплошной", "Camo": "камуфляж", "Stripes": "полосы", "Carbon": "карбон", "Gradient": "градиент",
    "Hologram": "голограмма", "Digital": "цифровой камуфляж", "Waves": "волны", "Flames": "пламя",
    "Marble": "мрамор", "Leopard": "леопард", "Splatter": "брызги", "Hazard": "предупреждающие полосы",
    "Damascus": "дамаск", "Galaxy": "галактика", "Circuit": "микросхема", "Checker": "шахматка", "Lava": "лава",
    "Split": "раскол", "Hex": "соты", "Voronoi": "разлом", "Ribs": "рёбра", "Diamond": "ромбы", "Smoke": "дым",
    "Scanner": "сканер", "Pulse": "пульс", "Glitch": "глитч",
    "Scales": "чешуя", "Chevron": "шевроны", "Rain": "цифровой дождь",
    "Zigzag": "зигзаг", "Ripple": "рябь", "Tartan": "шотландка", "Sparkle": "искры", "Starfall": "звездопад", "Garland": "гирлянда", "Cosmos": "космос", "BlackHole": "чёрная дыра", "Confetti": "конфетти",
    "Frost": "иней", "NeonGrid": "неон-сетка", "Scanlines": "развёртка",
    "Cups": "кубки", "Speckle": "крапинки", "Tiles": "плитка", "Equalizer": "эквалайзер", "ColorBars": "настроечная таблица",
    "Opal": "опал", "Bubbles": "пузыри", "Swirl": "завихрения", "Psychedelic": "психоделия", "Facets": "грани", "Mesh": "сетка", "Halftone": "полутон", "Ink": "чернила", "Crystal": "кристаллы", "Synthwave": "ретроволна",
    "Carpet": "ковролин", "Knots": "кельтский узел", "FlameIcons": "огоньки", "Studs": "перфорация", "Stars": "звёзды", "Ore": "руда", "Panels": "панели", "Shimmer": "перелив", "Shards": "осколки", "Rift": "разлом", "Fire": "пламя", "Magma": "магма",
}


def data_uri(img, fmt="PNG", **kw):
    buf = io.BytesIO()
    img.save(buf, fmt, **kw)
    mime = "image/png" if fmt == "PNG" else "image/gif"
    return f"data:{mime};base64,{base64.b64encode(buf.getvalue()).decode()}"


def gif_uri(frames):
    # Прозрачный GIF: палитра с одним прозрачным индексом.
    pal = []
    for f in frames:
        p = f.convert("RGBA")
        alpha = p.getchannel("A")
        q = p.convert("RGB").quantize(colors=255, method=Image.Quantize.MEDIANCUT)
        q.paste(255, mask=alpha.point(lambda a: 255 if a < 128 else 0))
        pal.append(q)
    buf = io.BytesIO()
    pal[0].save(buf, "GIF", save_all=True, append_images=pal[1:], duration=90, loop=0,
                transparency=255, disposal=2)
    return f"data:image/gif;base64,{base64.b64encode(buf.getvalue()).decode()}"


def gun_image(gun, wrap, animated):
    if not animated:
        return data_uri(wp.render_gun(gun, wrap))
    return gif_uri([wp.render_gun(gun, wrap, i / 16 * 4.0) for i in range(16)])


def roll_image(wrap, animated):
    rsi = "_Horizon/Objects/Tools/weapon_wrap.rsi"

    def frame(t):
        up = wp.preview_up(wrap)
        img = wp.to_img(wp.upscale(wp.load_state(rsi, "roll"), up))
        img.alpha_composite(wp.to_img(wp.wrap_shader(wp.load_state(rsi, "film"), wrap, t, up)))
        img.alpha_composite(wp.to_img(wp.upscale(wp.load_state(rsi, "shine"), up)))
        return img

    if not animated:
        return data_uri(frame(0.0))
    return gif_uri([frame(i / 16 * 4.0) for i in range(16)])


def load_prices():
    text = ROLLS.read_text(encoding="utf-8")
    prices = {}
    for block in text.split("- type: entity"):
        m = re.search(r"wrap: (\w+)", block)
        if not m:
            continue
        p = re.search(r"price: (\d+)", block)
        prices[m.group(1)] = int(p.group(1)) if p else 250
    return prices


def hexcol(arr):
    r, g, b = (int(round(v * 255)) for v in arr)
    return f"#{r:02X}{g:02X}{b:02X}"


PIXEL_DESC = ("Тематические скины в пиксельном стиле: у каждого своя палитра из 8 цветов (4 тона корпуса и 4 тона "
              "акцента для диодов и узора) и свой рисунок — как ручная перекраска, но для любого оружия.")
RECOLOR_DESC = ("Перекраска в цвета АнКо: серый корпус становится чёрным, белые детали и зелёные диоды — красными. "
                "Остальные цвета не меняются, объём и блики сохраняются.")
REMAP_RU = {"Gray": "серый", "White": "белый", "Red": "красный", "Yellow": "жёлтый", "Green": "зелёный", "Blue": "синий"}
SPECIAL_DESC = ("Особые обёртки меняют не только вид: свои снаряды со следом, звук выстрела и музыка в двух руках; "
                "у некоторых — перелив следа, особый каждый 5-й выстрел, помехи на цели, призрачный след владельца, "
                "голографический прицел или рост от убийств (трофей). "
                "Не выпадают случайно — только рулоном (админ-спавн).")
STYLE_DESC = ("Стиль АнКо для обычного оружия: палитра из 8 цветов — 4 тёмных тона корпуса и 4 красных для диодов, "
              "узора. «Классика» — основа всего стиля: без узора, с насыщенно-красными диодами. "
              "Остальные стили наследуют её (parent) и добавляют свой узор красным поверх, "
              "не трогая тени и контур классики.")
ANCO_DESC = ("Линейка для оружия АнКо: корпус получает узор, а диоды и стекло светятся своим цветом "
             "(квадратик со свечением в описании обёртки).")

CSS = """
:root {
  /* Тёмная витрина в духе инвентаря: строки как в превью-сетке, спрайты в пиксельном масштабе. */
  --bg: #17191F;
  --row: #1D2028;
  --row-alt: #22262F;
  --line: #2E333E;
  --fg: #E4E7ED;
  --muted: #959CAA;
  --accent: #F0B23C;
  --accent-ink: #1A1408;
  --font-display: "Unbounded", "Segoe UI", system-ui, sans-serif;
  --font-body: "Inter", "Segoe UI", system-ui, sans-serif;
  --font-mono: "JetBrains Mono", ui-monospace, "Cascadia Mono", monospace;
  --cell: 96px;
  color-scheme: dark;
}
body { background: var(--bg); color: var(--fg); font-family: var(--font-body); font-size: 15px; line-height: 1.5; }
.wrap { max-width: 1240px; margin: 0 auto; padding-block: 40px 64px;
  padding-left: max(16px, env(safe-area-inset-left, 0px)); padding-right: max(16px, env(safe-area-inset-right, 0px)); }
header h1 { font-family: var(--font-display); font-weight: 600; font-size: clamp(26px, 4vw, 40px); letter-spacing: -0.01em; margin: 0 0 8px; text-wrap: balance; }
header p { color: var(--muted); max-width: 64ch; margin: 0; }
.stats { display: flex; flex-wrap: wrap; gap: 8px 24px; margin-top: 16px; color: var(--muted); font-size: 13px; }
.stats b { color: var(--fg); font-variant-numeric: tabular-nums; }

.controls { position: sticky; top: env(safe-area-inset-top, 0px); z-index: 5; background: var(--bg);
  display: flex; flex-wrap: wrap; gap: 10px; align-items: center; padding-block: 16px; margin-top: 24px; border-bottom: 1px solid var(--line); }
body::before { content: ""; position: fixed; inset: 0 0 auto; height: env(safe-area-inset-top, 0px); z-index: 10; background: var(--bg); }
.controls input { flex: 1 1 220px; min-width: 0; background: var(--row); border: 1px solid var(--line); color: var(--fg);
  border-radius: 6px; padding: 8px 12px; font: inherit; }
.controls input:focus-visible, .chip:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
.chips { display: flex; flex-wrap: wrap; gap: 6px; }
.chip { background: transparent; border: 1px solid var(--line); color: var(--muted); border-radius: 999px;
  padding: 6px 14px; font: inherit; font-size: 13px; cursor: pointer; }
.chip:hover { color: var(--fg); border-color: var(--muted); }
.chip[aria-pressed="true"] { background: var(--accent); color: var(--accent-ink); border-color: var(--accent); font-weight: 600; }

section { margin-top: 36px; }
section h2 { font-family: var(--font-display); font-weight: 500; font-size: 20px; margin: 0 0 4px; }
section > p { color: var(--muted); margin: 0 0 14px; font-size: 14px; }

.table { overflow-x: auto; border: 1px solid var(--line); border-radius: 8px; }
.grid { display: grid; grid-template-columns: minmax(230px, 1fr) repeat(var(--guns), calc(var(--cell) + 24px)); min-width: max-content; }
.head { display: contents; }
.head > div { position: sticky; top: 0; font-size: 12px; font-weight: 600; letter-spacing: 0.04em; text-transform: uppercase;
  color: var(--muted); padding: 10px 4px; text-align: center; border-bottom: 1px solid var(--line); background: var(--row); }
.head > div:first-child { text-align: left; padding-left: 16px; }
.row { display: contents; }
.row > div { background: var(--row); display: flex; align-items: center; justify-content: center; min-height: var(--cell); }
.row:nth-of-type(even) > div { background: var(--row-alt); }
.row > .info { justify-content: flex-start; gap: 12px; padding: 8px 16px; }
.roll { width: 64px; height: 64px; flex: none; image-rendering: pixelated; }
.meta { min-width: 0; display: grid; gap: 2px; }
.name { font-weight: 600; font-size: 16px; }
.sub { color: var(--muted); font-size: 12px; display: flex; flex-wrap: wrap; gap: 4px 10px; align-items: center; }
.sw { display: inline-flex; gap: 3px; }
.sw i { width: 12px; height: 12px; border-radius: 3px; border: 1px solid rgba(255, 255, 255, 0.15); }
.sw i.led { border-radius: 50%; box-shadow: 0 0 6px currentColor; border: none; }
.id { font-family: var(--font-mono); font-size: 11px; color: var(--muted); }
.price { font-variant-numeric: tabular-nums; color: var(--fg); }
.tag { font-size: 11px; border: 1px solid var(--line); border-radius: 4px; padding: 0 6px; color: var(--muted); }
.tag.live { border-color: var(--accent); color: var(--accent); }
.gun { width: var(--cell); height: var(--cell); image-rendering: pixelated; }
.ref .name { color: var(--muted); font-weight: 500; }
.empty { color: var(--muted); padding: 24px 0; }
footer { margin-top: 40px; color: var(--muted); font-size: 13px; max-width: 70ch; }
footer code { font-family: var(--font-mono); font-size: 12px; }
@media (max-width: 560px) { :root { --cell: 72px; } .roll { width: 48px; height: 48px; } .grid { grid-template-columns: minmax(190px, 1fr) repeat(var(--guns), calc(var(--cell) + 16px)); } }
@media (prefers-reduced-motion: reduce) { * { scroll-behavior: auto !important; } }
"""

JS = """
const q = document.getElementById('q');
const chips = [...document.querySelectorAll('.chip')];
let group = 'all';
function apply() {
  const term = q.value.trim().toLowerCase();
  for (const sec of document.querySelectorAll('section[data-group]')) {
    const okGroup = group === 'all' || sec.dataset.group === group;
    let shown = 0;
    for (const row of sec.querySelectorAll('.row[data-search]')) {
      const ok = okGroup && (!term || row.dataset.search.includes(term));
      for (const cell of row.children) cell.hidden = !ok;
      if (ok) shown++;
    }
    sec.hidden = shown === 0;
  }
  document.getElementById('empty').hidden = !!document.querySelector('section[data-group]:not([hidden])');
}
q.addEventListener('input', apply);
for (const c of chips) c.addEventListener('click', () => {
  group = c.dataset.group;
  for (const o of chips) o.setAttribute('aria-pressed', String(o === c));
  apply();
});
"""


def main():
    out = Path(sys.argv[1]) if len(sys.argv) > 1 else Path("weapon_wraps_catalog.html")
    wraps = wp.load_wraps()
    prices = load_prices()
    names = {v: k for k, v in wp.PATTERNS.items()}

    # (ключ фильтра, заголовок, описание, узоры, набор оружия, только АнКо)
    plan = [(k, t, d, pats, wp.GUNS, "base") for k, t, d, pats in GROUPS]
    plan += [("pixel", f"Пиксельные · {t}", PIXEL_DESC, pats, wp.GUNS, "pixel") for _, t, _, pats in GROUPS]
    plan += [("anco-style", f"Стиль АнКо · {t}", STYLE_DESC, pats, wp.GUNS, "style") for _, t, _, pats in GROUPS]
    plan += [("anco", f"АнКо · {t}", ANCO_DESC, pats, wp.GUNS_ANCO, "anco") for _, t, _, pats in GROUPS]
    plan.insert(0, ("special", "Особые", SPECIAL_DESC, set(wp.PATTERNS.values()), wp.GUNS, "special"))
    plan.insert(len(GROUPS) + 1, ("recolor", "Перекраска · обычное оружие", RECOLOR_DESC, set(wp.PATTERNS.values()), wp.GUNS, "recolor"))
    plan.insert(len(GROUPS) + 2, ("recolor", "Перекраска · оружие АнКо", RECOLOR_DESC, set(wp.PATTERNS.values()), wp.GUNS_ANCO, "recolor"))

    def line(w):
        if w.get("transform") or w.get("music") or w.get("rainbow") or w.get("trophy") or w.get("ghost"):
            return "special"
        if w["recolor"]:
            return "recolor"
        if w["pixel"]:
            return "pixel"
        return "anco" if w["anco"] else ("style" if w["style"] else "base")

    sections = []
    for key, title, desc, pats, guns, anco in plan:
        head = "".join(f"<div>{html.escape(g[0])}</div>" for g in guns)
        ref = "".join(f'<div><img class="gun" src="{data_uri(wp.render_gun(g, None))}" alt="{html.escape(g[0])} без обёртки"></div>' for g in guns)
        rows = []
        for w in (w for w in wraps if w["pattern"] in pats and line(w) == anco):
            animated = w["pattern"] in wp.ANIMATED or bool(w.get("transform"))
            pat = names[w["pattern"]]
            cols = (w["palette_body"] + w["palette_accent"]) if w.get("palette_body") is not None \
                else [w["primary"], w["secondary"], w["tertiary"]]
            uniq = []
            for c in cols:
                h = hexcol(c)
                if h not in uniq:
                    uniq.append(h)
            sw = "".join(f'<i style="background:{h}" title="{h}"></i>' for h in uniq)
            if w.get("trim") is not None:
                a = hexcol(w["trim"])
                sw += f'<i class="led" style="background:{a};color:{a}" title="кант {a}"></i>'
            for src, col in (w.get("remap") or {}).items():
                a = hexcol(col)
                sw += f'<i class="led" style="background:{a};color:{a}" title="{REMAP_RU[src]} → {a}"></i>'
            if w.get("accent") is not None:
                a = hexcol(w["accent"])
                sw += f'<i class="led" style="background:{a};color:{a}" title="диоды {a}"></i>'

            tags = []
            if w.get("remap"):
                tags.append('<span class="tag">' + ", ".join(REMAP_RU[k] + " → " + hexcol(v) for k, v in w["remap"].items()) + '</span>')
            if w.get("palette_body") is not None:
                tags.append('<span class="tag">палитра 8 цветов</span>')
            if w.get("sprites"):
                tags.append(f'<span class="tag">рисованные спрайты: {len(w["sprites"])}</span>')
            if w.get("transform"):
                tags.append('<span class="tag">превращение</span>')
            if w.get("rainbow"):
                tags.append('<span class="tag live">снаряды со следом</span>')
            if w.get("trail_colors"):
                tags.append('<span class="tag live">перелив следа</span>')
            if w.get("special_every"):
                tags.append(f'<span class="tag live">особый каждый {w["special_every"]}-й выстрел</span>')
            if w.get("hit_glitch"):
                tags.append('<span class="tag live">помехи на цели</span>')
            if w.get("ghost"):
                tags.append('<span class="tag live">призрачный след владельца</span>')
            if w.get("wield_effect"):
                tags.append('<span class="tag live">голо-прицел в двух руках</span>')
            if w.get("alpha", 1.0) < 1.0:
                tags.append(f'<span class="tag">прозрачность {int(w["alpha"] * 100)}%</span>')
            if w.get("trophy"):
                tiers = ", ".join(str(k) for k, _ in w["trophy"] if k > 0)
                tags.append(f'<span class="tag live">трофей: растёт на {tiers} убийствах</span>')
            if w.get("music"):
                tags.append('<span class="tag live">музыка в двух руках</span>')
            if w.get("shot_sound"):
                tags.append('<span class="tag">свой звук выстрела</span>')
            if w["metallic"]:
                tags.append('<span class="tag">металлик</span>')
            if animated:
                tags.append('<span class="tag live">анимация</span>')
            price = prices.get(w["id"], 250)
            search = f'{w["label"]} {w["id"]} {PATTERN_RU[pat]} {pat}'.lower()
            cells = "".join(
                f'<div><img class="gun" loading="lazy" src="{gun_image(g, w, animated)}" alt="{html.escape(g[0])}, {html.escape(w["label"])}"></div>'
                for g in guns)
            rows.append(f"""<div class="row" data-search="{html.escape(search)}">
<div class="info"><img class="roll" src="{roll_image(w, animated)}" alt="">
<div class="meta"><span class="name">{html.escape(w["label"])}</span>
<span class="sub"><span class="sw">{sw}</span>{html.escape(PATTERN_RU[pat])}{"".join(tags)}</span>
<span class="sub"><span class="price">{price} спесо</span><span class="id">WeaponWrapRoll{w["id"]}</span></span></div></div>
{cells}</div>""")
        if not rows:
            continue
        sections.append(f"""<section data-group="{key}"><h2>{title} <span class="id">{len(rows)}</span></h2><p>{desc}</p>
<div class="table"><div class="grid" style="--guns:{len(guns)}"><div class="head"><div>Обёртка</div>{head}</div>
<div class="row ref"><div class="info"><div class="meta"><span class="name">Без обёртки</span><span class="sub">исходный спрайт</span></div></div>{ref}</div>
{"".join(rows)}</div></div></section>""")

    chips = '<button class="chip" type="button" data-group="all" aria-pressed="true">Все</button>' + "".join(
        f'<button class="chip" type="button" data-group="{k}" aria-pressed="false">{t}</button>' for k, t, _, _ in GROUPS) + \
        '<button class="chip" type="button" data-group="special" aria-pressed="false">Особые</button>' + \
        '<button class="chip" type="button" data-group="pixel" aria-pressed="false">Пиксельные</button>' + \
        '<button class="chip" type="button" data-group="anco-style" aria-pressed="false">Стиль АнКо</button>' + \
        '<button class="chip" type="button" data-group="anco" aria-pressed="false">Оружие АнКо</button>'
    n_anim = sum(1 for w in wraps if w["pattern"] in wp.ANIMATED)
    page = f"""<title>Обёртки оружия StarHorizon</title>
<meta name="claude:viewport-fit-sides" content="cover">
<link rel="preconnect" href="https://fonts.googleapis.com">
<link rel="stylesheet" href="https://fonts.googleapis.com/css2?family=Inter:wght@400;500;600&family=JetBrains+Mono:wght@400&family=Unbounded:wght@500;600&display=swap">
<style>{CSS}</style>
<div class="wrap">
<header><h1>Обёртки оружия</h1>
<p>Каждая обёртка показана на настоящих спрайтах оружия. Перекраска считается тем же алгоритмом, что и шейдер <code>WeaponWrap</code> в игре: объём, блики и контур сохраняются, магазины и индикаторы не перекрашиваются. Рулон плёнки наносится кликом по огнестрельному оружию.</p>
<div class="stats"><span><b>{len(wraps)}</b> обёрток</span><span><b>{sum(1 for w in wraps if w["anco"] or w.get("trim") is not None)}</b> в стиле АнКо</span><span><b>{len(set(w["pattern"] for w in wraps))}</b> узоров</span><span><b>{n_anim}</b> анимированных</span></div></header>
<div class="controls"><input id="q" type="search" placeholder="Поиск по названию или узору" aria-label="Поиск обёрток"><div class="chips">{chips}</div></div>
{"".join(sections)}
<p class="empty" id="empty" hidden>Ничего не найдено. Измените запрос или выберите «Все».</p>
<footer>Цвета задаются в <code>Resources/Prototypes/_Horizon/WeaponWrap/wraps.yml</code>, страница пересобирается командой <code>python3 Tools/_Horizon/weapon_wrap_catalog.py</code>. В руках и на спине оружие тонируется общим цветом обёртки, узор виден на оружии в мире и в инвентаре.</footer>
</div>
<script>{JS}</script>
"""
    out.write_text(page, encoding="utf-8")
    print(f"saved {out} ({out.stat().st_size // 1024} KB)")


if __name__ == "__main__":
    main()
