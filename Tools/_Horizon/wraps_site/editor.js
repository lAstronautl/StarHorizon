// _Horizon: интерфейс редактора обёрток (движок — wrap-gl.js).
'use strict';
function blank() { return { id: 'MyWrap', ru: 'Моя обёртка', en: 'My Wrap', ...structuredClone(DEFAULTS), pattern: 'Camo',
  primary: '#4A5A3A', secondary: '#2A3220', tertiary: '#8A9A6A' }; }
let cur = normalize(store.get('current', null) || blank());
let customCode = store.get('code', CUSTOM_EXAMPLE);

// ---------- панель полей ----------
const panel = document.getElementById('panel');
let fid = 0, binders = [];
function slider(key, label, min, max, step, tip) {
  const id = 'f' + (fid++);
  const r = el('input', { type: 'range', id, min, max, step });
  const n = el('input', { type: 'number', class: 'num', min, max, step, 'aria-label': label });
  r.addEventListener('input', () => { change({ [key]: +r.value }); n.value = r.value; });
  n.addEventListener('change', () => { if (n.value !== '' && isFinite(+n.value)) change({ [key]: +n.value }); });
  binders.push(() => { r.value = cur[key]; n.value = cur[key]; });
  return el('div', { class: 'f', title: tip || '' }, el('label', { for: id }, el('b', {}, label)), el('div', { class: 'row' }, r, n));
}
function color(key, label, optional, tip) {
  const pick = el('input', { type: 'color', 'aria-label': label });
  const hex = el('input', { class: 'hex', 'aria-label': label + ' hex', spellcheck: 'false' });
  const on = optional ? el('input', { type: 'checkbox', 'aria-label': 'Включить: ' + label }) : null;
  const row = el('div', { class: 'row' }, pick, hex);
  const fallback = () => cur[key] || (key === 'secondary' ? cur.primary : key === 'tertiary' ? sec(cur) : key === 'parts2' ? (cur.parts || '#FFFFFF') : key === 'parts3' ? (cur.parts2 || cur.parts || '#FFFFFF') : '#808080');
  binders.push(() => {
    const v = cur[key]; const shown = v || fallback();
    pick.value = shown.toLowerCase(); hex.value = v ? v : ''; hex.placeholder = v ? '' : (optional ? 'выкл' : shown);
    if (on) { on.checked = !!v; row.classList.toggle('off', !v); }
  });
  pick.addEventListener('input', () => change({ [key]: pick.value.toUpperCase() }));
  hex.addEventListener('change', () => { const t = hex.value.trim(); if (!t && optional) change({ [key]: null }); else if (hexOk(t)) change({ [key]: normHex(t) }); else sync(); });
  if (on) on.addEventListener('change', () => change({ [key]: on.checked ? fallback() : null }));
  return el('div', { class: 'f', title: tip || '' }, el('div', { class: 'lbl' }, on ? el('label', { class: 'check' }, on, el('b', {}, label)) : el('b', {}, label)), row);
}
function group(title, open, ...kids) { return el('details', open ? { open: '' } : {}, el('summary', {}, title), el('div', { class: 'fields' }, ...kids)); }
function buildPanel() {
  binders = []; panel.textContent = '';
  const sel = el('select', { id: 'pattern', 'aria-label': 'Узор' });
  const names = Object.keys(PATTERNS).sort((a, b) => (PATTERN_RU[a] || a).localeCompare(PATTERN_RU[b] || b, 'ru'));
  sel.append(el('option', { value: 'Custom' }, 'Свой (GLSL) ✦'));
  for (const n of names) sel.append(el('option', { value: n }, `${PATTERN_RU[n] || n}${ANIMATED.has(PATTERNS[n]) ? ' ▶' : ''} — ${n}`));
  sel.addEventListener('change', () => change({ pattern: sel.value }));
  binders.push(() => { sel.value = cur.pattern; });
  const stepPattern = d => { const opts = [...sel.options].map(o => o.value); const i = opts.indexOf(cur.pattern); change({ pattern: opts[(i + d + opts.length) % opts.length] }); };
  const metal = el('input', { type: 'checkbox' }); metal.addEventListener('change', () => change({ metallic: metal.checked })); binders.push(() => { metal.checked = !!cur.metallic; });

  panel.append(
    group('Узор и цвета', true,
      el('div', { class: 'f' }, el('div', { class: 'lbl' }, el('b', {}, 'Узор'), el('span', {}, '▶ — анимированный')),
        el('div', { class: 'row' }, sel, el('button', { class: 'btn', type: 'button', 'aria-label': 'Предыдущий узор', onclick: () => stepPattern(-1) }, '←'),
          el('button', { class: 'btn', type: 'button', 'aria-label': 'Следующий узор', onclick: () => stepPattern(1) }, '→'))),
      color('primary', 'Основной цвет', false, 'primary — фон узора'),
      color('secondary', 'Второй цвет', true, 'secondary — если выключен, берётся основной'),
      color('tertiary', 'Третий цвет', true, 'tertiary — если выключен, берётся второй'),
      el('label', { class: 'check' }, metal, 'Металлик (блики сильнее)')),
    group('Свет и масштаб', true,
      slider('strength', 'Сила перекраски', 0, 1, 0.01, 'strength: 0 — исходный спрайт, 1 — полностью цвет обёртки'),
      slider('brightness', 'Яркость', 0.3, 3, 0.05, 'brightness: множитель яркости спрайта перед перекраской'),
      slider('flatten', 'Плоскость', 0, 1, 0.05, 'flatten: 0 — узор повторяет объём спрайта, 1 — плоские чистые цвета'),
      slider('patternScale', 'Масштаб узора', 0.1, 3, 0.0001, 'patternScale: меньше — крупнее рисунок'),
      slider('detail', 'Детализация', 0.25, 4, 0.25, 'detail: делит пиксель спрайта на ячейки (2 — вдвое мельче)'),
      slider('cellShade', 'Разброс ячеек', 0, 1, 0.01, 'cellShade: случайная яркость ячеек (для сот)'),
      slider('alpha', 'Непрозрачность', 0.1, 1, 0.01, 'alpha')),
    group('Детали оружия', false, partsBlock()),
    group('Переход цвета', false,
      color('fade', 'Цвет перехода', true, 'fade: корпус плавно переходит в этот цвет'),
      slider('fadeDetails', 'Детали в переходе', 0, 1, 0.05, 'fadeDetails: 0 — светящиеся детали остаются, 1 — как корпус'),
      axisBlock()),
    group('Диоды и кант', false,
      color('accent', 'Диоды и стекло', true, 'accent: цвет диодов (обёртки АнКо)'),
      color('trim', 'Кант', true, 'trim: цвет обводки корпуса')),
    group('Замена цветов спрайта', false, ...SOURCES.map(remapField)),
    group('Палитра 8 цветов (пиксельные)', false, paletteBlock()),
    group('Цвет в руках', false, color('inhandColor', 'Цвет в руках и на спине', true, 'inhandColor: общий тон спрайта в руках'),
      el('button', { class: 'btn', type: 'button', onclick: autoInhand }, 'Взять средний цвет превью')),
  );
  sync();
}
function partsBlock() {
  const chips = el('div', { class: 'chips' });
  for (const a of Object.keys(AREAS)) {
    const c = el('input', { type: 'checkbox' });
    c.addEventListener('change', () => { const s = new Set(cur.partsAreas); c.checked ? s.add(a) : s.delete(a); change({ partsAreas: Object.keys(AREAS).filter(x => s.has(x)) }); });
    binders.push(() => { c.checked = (cur.partsAreas || []).includes(a); });
    chips.append(el('label', { class: 'check' }, c, AREA_RU[a]));
  }
  return [color('parts', 'Цвет деталей', true, 'parts: выбранные части красятся отдельно'), color('parts2', 'Второй цвет деталей', true, 'parts2: для полосок и приклада'),
    color('parts3', 'Третий цвет деталей', true, 'parts3'), el('div', { class: 'f' }, el('div', { class: 'lbl' }, el('b', {}, 'Какие части')), chips),
    slider('partsThreshold', 'Порог тёмных деталей', 0, 0.6, 0.01, 'partsThreshold: до какой яркости пиксель считается тёмной деталью')];
}
function axisBlock() {
  const s = el('select', { 'aria-label': 'Направление перехода' }, el('option', { value: 'Right' }, 'к стволу (вправо)'), el('option', { value: 'Down' }, 'к рукояти (вниз)'));
  s.addEventListener('change', () => change({ fadeAxis: s.value })); binders.push(() => { s.value = cur.fadeAxis; });
  return el('div', { class: 'f' }, el('div', { class: 'lbl' }, el('b', {}, 'Направление')), s);
}
function remapField(s) {
  const pick = el('input', { type: 'color', 'aria-label': SOURCE_RU[s] });
  const on = el('input', { type: 'checkbox' });
  const row = el('div', { class: 'row' }, el('label', { class: 'check', style: 'min-width:120px' }, on, SOURCE_RU[s] + ' →'), pick);
  const upd = v => { const r = { ...cur.remap }; if (v) r[s] = v; else delete r[s]; change({ remap: r }); };
  on.addEventListener('change', () => upd(on.checked ? pick.value.toUpperCase() : null));
  pick.addEventListener('input', () => upd(pick.value.toUpperCase()));
  binders.push(() => { const v = cur.remap[s]; on.checked = !!v; pick.value = (v || '#FF2020').toLowerCase(); row.classList.toggle('off', !v); });
  return row;
}
function paletteBlock() {
  const on = el('input', { type: 'checkbox' });
  const body = [], acc = [];
  const defPal = key => key === 'paletteBody' ? ['#1A1C20', '#3A3E46', '#6A707C', '#A8AEB8'] : ['#6A1010', '#B01818', '#F03030', '#FF9090'];
  const row = (arr, key) => el('div', { class: 'row' }, ...[0, 1, 2, 3].map(i => {
    const p = el('input', { type: 'color', 'aria-label': `${key} ${i}` });
    p.addEventListener('input', () => { const v = [...(cur[key] || defPal(key))]; v[i] = p.value.toUpperCase(); change({ [key]: v }); });
    arr.push(p); return p;
  }));
  const box = el('div', { class: 'fields', style: 'padding:0' }, el('div', { class: 'hint' }, 'Корпус: 4 тона от тёмного к светлому'), row(body, 'paletteBody'),
    el('div', { class: 'hint' }, 'Акцент: диоды и узор'), row(acc, 'paletteAccent'));
  on.addEventListener('change', () => change(on.checked ? { paletteBody: defPal('paletteBody'), paletteAccent: defPal('paletteAccent') } : { paletteBody: null, paletteAccent: null }));
  binders.push(() => {
    const p = hasPalette(cur); on.checked = p; box.classList.toggle('off', !p);
    body.forEach((x, i) => x.value = ((p ? cur.paletteBody : defPal('paletteBody'))[i]).toLowerCase());
    acc.forEach((x, i) => x.value = ((p ? cur.paletteAccent : defPal('paletteAccent'))[i]).toLowerCase());
  });
  return [el('label', { class: 'check' }, on, 'Включить палитру'), box];
}
function sync() { for (const b of binders) b(); syncMeta(); }

// ---------- история и изменения ----------
let undo = [], redo = [], lastPush = 0;
const snapshot = () => JSON.stringify(cur);
function commit() { store.set('current', cur); sync(); renderAll(); updateYaml(); }
function change(patch, opts = {}) {
  const now = Date.now();
  if (now - lastPush > 600 || opts.forceHistory) { undo.push(snapshot()); if (undo.length > 50) undo.shift(); redo = []; }
  lastPush = now; Object.assign(cur, patch); commit();
}
function setWrapState(w) { undo.push(snapshot()); if (undo.length > 50) undo.shift(); redo = []; cur = normalize(w); lastPush = 0; commit(); }
function doUndo() { if (!undo.length) return; redo.push(snapshot()); cur = JSON.parse(undo.pop()); commit(); }
function doRedo() { if (!redo.length) return; undo.push(snapshot()); cur = JSON.parse(redo.pop()); commit(); }
document.getElementById('undo').onclick = doUndo; document.getElementById('redo').onclick = doRedo;
document.addEventListener('keydown', e => {
  if (!(e.ctrlKey || e.metaKey) || e.target.tagName === 'TEXTAREA' || (e.target.tagName === 'INPUT' && e.target.type !== 'range' && e.target.type !== 'checkbox')) return;
  if (e.key.toLowerCase() === 'z' && !e.shiftKey) { e.preventDefault(); doUndo(); }
  else if (e.key.toLowerCase() === 'y' || (e.key.toLowerCase() === 'z' && e.shiftKey)) { e.preventDefault(); doRedo(); }
});

// ---------- превью ----------
const bigC = document.getElementById('big'), smallC = document.getElementById('small'), strip = document.getElementById('strip');
const variantsBox = document.getElementById('variants');
let gunIdx = store.get('gun', 0), useAnco = store.get('anco', false), paused = false, speed = 1, t0 = performance.now(), tPaused = 0;
const gunList = () => useAnco ? GUNS_ANCO : GUNS;
const time = () => paused ? tPaused : ((performance.now() - t0) / 1000) * speed + tPaused;
function buildStrip() {
  strip.textContent = '';
  gunList().forEach((g, i) => {
    const c = el('canvas');
    const b = el('button', { type: 'button', 'aria-pressed': String(i === gunIdx), onclick: () => { gunIdx = i; store.set('gun', i); buildStrip(); renderAll(); } }, c, g.name);
    b._c = c; strip.append(b);
  });
}
function bigScale(g) { const tx = texCache.get(g.base); if (!tx) return 8; return Math.max(2, Math.min(14, Math.floor(Math.min(620, bigC.parentElement.clientWidth - 140) / tx.w))); }
function renderAll() {
  const list = gunList(); if (gunIdx >= list.length) gunIdx = 0;
  const t = time(), g = list[gunIdx];
  renderGun(bigC, g, cur, t, bigScale(g), customCode);
  renderGun(smallC, g, cur, t, 2, customCode);
  [...strip.children].forEach((b, i) => renderGun(b._c, list[i], cur, t, 4, customCode));
  for (const b of variantsBox.children) renderGun(b._c, g, b._w, t, 4, customCode);
  for (const it of document.querySelectorAll('.saved .item')) renderGun(it._c, g, it._w, t, 2, it._code || customCode);
}
function loop() {
  const anyAnim = isAnimated(cur) || [...variantsBox.children].some(b => isAnimated(b._w));
  if (!paused && anyAnim) renderAll();
  requestAnimationFrame(loop);
}
function syncMeta() {
  document.getElementById('title').textContent = cur.ru || cur.id;
  document.getElementById('subtitle').textContent = `${cur.id} · ${patternName(cur.pattern)}${isAnimated(cur) ? ' · анимация' : ''}`;
  for (const [k, id] of [['id', 'wid'], ['ru', 'wru'], ['en', 'wen']]) { const e = document.getElementById(id); if (document.activeElement !== e) e.value = cur[k] || ''; }
  document.getElementById('undo').disabled = !undo.length; document.getElementById('redo').disabled = !redo.length;
}
for (const [k, id] of [['id', 'wid'], ['ru', 'wru'], ['en', 'wen']]) document.getElementById(id).addEventListener('input', e => {
  let v = e.target.value; if (k === 'id') v = v.replace(/[^A-Za-z0-9_]/g, ''); change({ [k]: v });
});
function autoInhand() {
  const d = smallC.getContext('2d').getImageData(0, 0, smallC.width, smallC.height).data;
  let r = 0, g = 0, b = 0, n = 0;
  for (let i = 0; i < d.length; i += 4) if (d[i + 3] > 200) { r += d[i]; g += d[i + 1]; b += d[i + 2]; n++; }
  if (n) change({ inhandColor: toHex([r / n / 255, g / n / 255, b / n / 255]) }, { forceHistory: true });
}
document.getElementById('anco').addEventListener('change', e => { useAnco = e.target.checked; store.set('anco', useAnco); gunIdx = 0; buildStrip(); renderAll(); });
document.getElementById('light').addEventListener('change', e => document.getElementById('stage').classList.toggle('light', e.target.checked));
document.getElementById('pause').addEventListener('change', e => { if (e.target.checked) { tPaused = time(); paused = true; } else { paused = false; t0 = performance.now(); } renderAll(); });
document.getElementById('speed').addEventListener('input', e => { tPaused = time(); t0 = performance.now(); speed = +e.target.value; });

// ---------- поиск обёрток из игры ----------
const find = document.getElementById('find'), results = document.getElementById('results');
let hits = [], hitIdx = 0;
function showResults() {
  const q = find.value.trim().toLowerCase();
  hits = WRAPS.filter(w => !q || w.id.toLowerCase().includes(q) || w.ru.toLowerCase().includes(q) || w.en.toLowerCase().includes(q) || (w.pattern || '').toLowerCase().includes(q) || (PATTERN_RU[w.pattern] || '').includes(q)).slice(0, 60);
  hitIdx = 0; results.textContent = '';
  hits.forEach((w, i) => results.append(el('button', { type: 'button', class: i === 0 ? 'on' : '', onmousedown: e => { e.preventDefault(); openWrap(w); } },
    el('span', {}, w.ru + (w.drawn ? ' (рисованный)' : '')), el('small', {}, w.id))));
  results.hidden = !hits.length;
}
find.addEventListener('focus', showResults); find.addEventListener('input', showResults);
find.addEventListener('blur', () => setTimeout(() => results.hidden = true, 100));
find.addEventListener('keydown', e => {
  if (!hits.length) return;
  if (e.key === 'ArrowDown' || e.key === 'ArrowUp') { e.preventDefault(); hitIdx = (hitIdx + (e.key === 'ArrowDown' ? 1 : -1) + hits.length) % hits.length; [...results.children].forEach((b, i) => b.classList.toggle('on', i === hitIdx)); results.children[hitIdx]?.scrollIntoView({ block: 'nearest' }); }
  else if (e.key === 'Enter' && hits[hitIdx]) { openWrap(hits[hitIdx]); find.blur(); }
  else if (e.key === 'Escape') find.blur();
});
function openWrap(w) { const o = structuredClone(w); delete o.drawn; setWrapState(o); find.value = ''; results.hidden = true; toast('Открыта: ' + w.ru); }
document.getElementById('new').onclick = () => setWrapState(blank());

// ---------- варианты ----------
function hsl(h) { const [r, g, b] = rgb(h); const mx = Math.max(r, g, b), mn = Math.min(r, g, b); let H = 0, S = 0; const L = (mx + mn) / 2; const d = mx - mn;
  if (d > 1e-6) { S = d / (1 - Math.abs(2 * L - 1)); H = mx === r ? ((g - b) / d) % 6 : mx === g ? (b - r) / d + 2 : (r - g) / d + 4; H = (H * 60 + 360) % 360; } return [H, S, L]; }
function fromHsl(H, S, L) { S = Math.max(0, Math.min(1, S)); L = Math.max(0, Math.min(1, L)); const C = (1 - Math.abs(2 * L - 1)) * S, X = C * (1 - Math.abs((H / 60) % 2 - 1)), m = L - C / 2;
  const [r, g, b] = H < 60 ? [C, X, 0] : H < 120 ? [X, C, 0] : H < 180 ? [0, C, X] : H < 240 ? [0, X, C] : H < 300 ? [X, 0, C] : [C, 0, X]; return toHex([r + m, g + m, b + m]); }
const rnd = (a, b) => a + Math.random() * (b - a);
const pickOne = a => a[Math.floor(rnd(0, a.length))];
const MUT_KEYS = ['primary', 'secondary', 'tertiary', 'parts', 'parts2', 'parts3', 'fade', 'accent', 'trim'];
function shiftHue(w, dh, ds = 0, dl = 0) { for (const k of MUT_KEYS) if (w[k]) { const [h, s, l] = hsl(w[k]); w[k] = fromHsl((h + dh + 360) % 360, s + ds, l + dl); }
  if (hasPalette(w)) for (const k of ['paletteBody', 'paletteAccent']) w[k] = w[k].map(c => { const [h, s, l] = hsl(c); return fromHsl((h + dh + 360) % 360, s, l); }); }
function harmony(w) {
  const base = rnd(0, 360), offs = pickOne([[0, 30, -30], [0, 180, 200], [0, 120, 240], [0, 0, 0]]);
  const ls = pickOne([[rnd(0.08, 0.3), rnd(0.35, 0.6), rnd(0.6, 0.85)], [rnd(0.5, 0.7), rnd(0.15, 0.3), rnd(0.75, 0.9)]]);
  ['primary', 'secondary', 'tertiary'].forEach((k, i) => w[k] = fromHsl((base + offs[i] + 360) % 360, rnd(0.45, 0.95), ls[i]));
}
function shape(w) {
  w.patternScale = pickOne([0.25, 0.3333, 0.4, 0.5, 0.6667, 0.75, 1, 1.25]);
  w.brightness = +rnd(0.9, 1.8).toFixed(2); w.detail = pickOne([1, 1, 2, 3]); w.flatten = pickOne([0, 0.5, 0.8, 1]);
}
function mutate(mode) {
  const w = normalize(structuredClone(cur));
  const m = mode === 'mix' ? pickOne(['hue', 'harmony', 'shuffle', 'shape', 'hue+shape']) : mode;
  if (m.includes('hue')) shiftHue(w, rnd(20, 340), rnd(-0.15, 0.15), rnd(-0.08, 0.08));
  if (m === 'harmony') harmony(w);
  if (m === 'shuffle') { const c = [w.primary, sec(w), ter(w)].sort(() => Math.random() - 0.5); [w.primary, w.secondary, w.tertiary] = c; }
  if (m.includes('shape')) shape(w);
  if (m === 'pattern') w.pattern = pickOne(Object.keys(PATTERNS));
  return w;
}
document.getElementById('roll').onclick = () => {
  variantsBox.textContent = '';
  const mode = document.getElementById('vmode').value;
  for (let i = 0; i < 12; i++) {
    const w = mutate(mode); const c = el('canvas');
    const b = el('button', { type: 'button', onclick: () => setWrapState({ ...w, id: cur.id, ru: cur.ru, en: cur.en }) }, c, patternName(w.pattern));
    b._c = c; b._w = w; variantsBox.append(b);
  }
  renderAll();
};

// ---------- YAML ----------
function rollYaml(w) {
  return `- type: entity\n  parent: BaseWeaponWrapRoll\n  id: WeaponWrapRoll${w.id}\n  name: "рулон плёнки «${w.ru}»"\n  description: ""\n  components:\n  - type: WeaponWrapItem\n    wrap: ${w.id}\n  - type: StaticPrice\n    price: 500\n`;
}
function updateYaml() { document.getElementById('yaml').value = toYaml(cur); }
document.getElementById('copy').onclick = () => copy(toYaml(cur));
document.getElementById('copyAll').onclick = () => {
  let s = '# Resources/Prototypes/_Horizon/WeaponWrap/wraps.yml\n' + toYaml(cur) + '\n# Resources/Prototypes/_Horizon/Entities/Objects/Tools/weapon_wraps.yml\n' + rollYaml(cur) +
    `\n# Resources/Locale/ru-RU/_Horizon/weapon-wrap.ftl\nweapon-wrap-${kebab(cur.id)} = ${cur.ru}\n# Resources/Locale/en-US/_Horizon/weapon-wrap.ftl\nweapon-wrap-${kebab(cur.id)} = ${cur.en}\n`;
  if (cur.pattern === 'Custom') s += '\n// Свой узор (перенести в weapon_wrap.swsl новой веткой):\n' + customCode;
  copy(s);
};
document.getElementById('doImport').onclick = () => {
  const err = document.getElementById('importErr'); err.hidden = true;
  try {
    const list = parseYaml(document.getElementById('import').value);
    if (!list.length) throw new Error('Не найдено ни одной записи «- type: weaponWrap».');
    const saved = store.get('saved', []);
    for (const w of list) { const i = saved.findIndex(s => s.id === w.id); if (i >= 0) saved[i] = w; else saved.push(w); }
    store.set('saved', saved); renderSaved(); setWrapState(list[0]); toast(`Импортировано: ${list.length}`);
  } catch (e) { err.textContent = e.message; err.hidden = false; }
};

// ---------- выкладка в библиотеку ----------
const publishBtn = document.getElementById('publish');
if (CONFIG.repo) {
  publishBtn.hidden = false;
  publishBtn.onclick = () => {
    const glsl = cur.pattern === 'Custom' ? customCode : '';
    const q = new URLSearchParams({ template: 'skin.yml', title: `Скин: ${cur.ru}`, name: cur.ru, yaml: toYaml(cur), glsl });
    let url = `https://github.com/${CONFIG.repo}/issues/new?${q}`;
    if (url.length > 7500) {
      // Слишком длинно для адресной строки: открываем форму без YAML, а его кладём в буфер.
      q.delete('yaml'); q.delete('glsl'); url = `https://github.com/${CONFIG.repo}/issues/new?${q}`;
      copy(toYaml(cur) + (glsl ? '\n' + glsl : ''), 'YAML скопирован: вставьте его в форму');
    }
    window.open(url, '_blank', 'noopener');
  };
}

// ---------- свой узор ----------
const codeEl = document.getElementById('code');
codeEl.value = customCode;
let codeTimer = 0;
function recompile() {
  const r = getProgram(customCode);
  const err = document.getElementById('glslErr'), okm = document.getElementById('glslOk');
  err.hidden = !r.error; okm.hidden = !!r.error; err.textContent = r.error || ''; renderAll();
}
codeEl.addEventListener('input', () => { customCode = codeEl.value; store.set('code', customCode); clearTimeout(codeTimer); codeTimer = setTimeout(recompile, 400); });
codeEl.addEventListener('keydown', e => { if (e.key === 'Tab' && !e.shiftKey) { e.preventDefault(); codeEl.setRangeText('    ', codeEl.selectionStart, codeEl.selectionEnd, 'end'); codeEl.dispatchEvent(new Event('input')); } });
document.getElementById('useCustom').onclick = () => change({ pattern: 'Custom' }, { forceHistory: true });
document.getElementById('resetCode').onclick = () => { codeEl.value = CUSTOM_EXAMPLE; codeEl.dispatchEvent(new Event('input')); };

// ---------- мои обёртки ----------
function renderSaved() {
  const box = document.getElementById('saved'); box.textContent = '';
  const saved = store.get('saved', []);
  if (!saved.length) box.append(el('p', { class: 'hint' }, 'Пока пусто. Нажмите «Сохранить у себя» или импортируйте YAML.'));
  saved.forEach((w, i) => {
    const c = el('canvas');
    const it = el('div', { class: 'item' }, c, el('span', { class: 'nm' }, `${w.ru} · ${w.id}`),
      el('button', { class: 'btn', type: 'button', onclick: () => { if (w.code) { codeEl.value = w.code; codeEl.dispatchEvent(new Event('input')); } const o = { ...w }; delete o.code; setWrapState(o); } }, 'Открыть'),
      el('button', { class: 'btn', type: 'button', 'aria-label': 'Удалить ' + w.ru, onclick: () => { const s = store.get('saved', []); s.splice(i, 1); store.set('saved', s); renderSaved(); } }, '✕'));
    it._c = c; it._w = normalize(w); it._code = w.code; box.append(it);
  });
  renderAll();
}
document.getElementById('save').onclick = () => {
  const saved = store.get('saved', []); const i = saved.findIndex(s => s.id === cur.id);
  const o = structuredClone(cur); if (cur.pattern === 'Custom') o.code = customCode;
  if (i >= 0) saved[i] = o; else saved.push(o);
  store.set('saved', saved); renderSaved(); toast('Сохранено: ' + cur.ru);
};
document.getElementById('exportMine').onclick = () => copy(store.get('saved', []).map(w => toYaml(normalize(w))).join('\n'));

// ---------- ссылка-рецепт ----------
document.getElementById('share').onclick = () => {
  const o = { w: cur }; if (cur.pattern === 'Custom') o.code = customCode;
  copy(location.href.split('#')[0] + '#w=' + encode(o), 'Ссылка скопирована');
};
function readHash() {
  const m = location.hash.match(/#w=([\w-]+)/); if (!m) return;
  try { const o = decode(m[1]); if (o.code) { customCode = o.code; codeEl.value = o.code; store.set('code', o.code); } cur = normalize({ ru: o.w.id, en: o.w.id, ...o.w }); store.set('current', cur); } catch (e) { }
}

// ---------- вкладки ----------
for (const b of document.querySelectorAll('.tabs button')) b.addEventListener('click', () => {
  for (const o of document.querySelectorAll('.tabs button')) o.setAttribute('aria-selected', String(o === b));
  for (const p of document.querySelectorAll('[data-pane]')) p.hidden = p.dataset.pane !== b.dataset.tab;
});

// ---------- старт ----------
(async () => {
  if (!gl) document.querySelector('.center').prepend(el('p', { class: 'err' }, 'Браузер не поддерживает WebGL2 — превью недоступно.'));
  readHash();
  document.getElementById('anco').checked = useAnco;
  buildPanel(); updateYaml();
  await loadGuns(GUNS); await loadGuns(GUNS_ANCO);
  buildStrip(); renderSaved(); recompile(); document.getElementById('roll').click();
  window.addEventListener('resize', renderAll);
  requestAnimationFrame(loop);
})();
