// _Horizon: общий движок страниц обёрток (редактор и библиотека).
// Рисует оружие НАСТОЯЩИМ игровым шейдером weapon_wrap.swsl, переведённым в WebGL2 (assets/shader.glsl),
// и умеет читать/писать записи weaponWrap в формате wraps.yml.
// Данные приходят в window.WRAP_DATA (вшиты в страницу или загружены из data/*.json).
'use strict';
const D = window.WRAP_DATA;
const SHADER = D.shader, WRAPS = D.official, GUNS = D.guns, GUNS_ANCO = D.gunsAnco, PATTERNS = D.patterns;
const PATTERN_RU = D.patternRu, ANIMATED = new Set(D.animated), CUSTOM_EXAMPLE = D.customExample;
const CONFIG = D.config || {};

// ---------- модель ----------
const DEFAULTS = { pattern: 'Solid', primary: '#FFFFFF', secondary: null, tertiary: null, metallic: false, strength: 0.92,
  brightness: 1, alpha: 1, patternScale: 1, detail: 1, flatten: 0, cellShade: 0, trim: null, parts: null, parts2: null, parts3: null,
  partsAreas: ['Barrel', 'Grip', 'Stripes'], partsThreshold: 0.22, fade: null, fadeDetails: 1, fadeAxis: 'Right', accent: null,
  remap: {}, paletteBody: null, paletteAccent: null, inhandColor: null };
const AREAS = { Barrel: 1, Grip: 2, Stripes: 4, Butt: 8, Dark: 16 };
const AREA_RU = { Barrel: 'ствол', Grip: 'рукоять', Stripes: 'полоски', Butt: 'приклад', Dark: 'тёмные детали' };
const SOURCES = ['Gray', 'White', 'Red', 'Yellow', 'Green', 'Blue'];
const SOURCE_RU = { Gray: 'серый', White: 'белый', Red: 'красный', Yellow: 'жёлтый', Green: 'зелёный', Blue: 'синий' };
const CUSTOM_ID = 999;
const COLOR_FIELDS = ['primary', 'secondary', 'tertiary', 'trim', 'parts', 'parts2', 'parts3', 'fade', 'accent', 'inhandColor'];
const store = {
  get(k, d) { try { const v = localStorage.getItem('wrapEditor.' + k); return v == null ? d : JSON.parse(v); } catch (e) { return d; } },
  set(k, v) { try { localStorage.setItem('wrapEditor.' + k, JSON.stringify(v)); } catch (e) { } },
};
function normalize(w) {
  const o = { ...structuredClone(DEFAULTS), ...structuredClone(w) };
  if (!o.remap) o.remap = {};
  for (const k of COLOR_FIELDS) if (o[k]) o[k] = normHex(o[k]);
  return o;
}
function normHex(h) { h = String(h).trim().replace(/^#/, ''); if (h.length === 3) h = h.split('').map(c => c + c).join(''); return '#' + h.slice(0, 6).toUpperCase(); }
const hexOk = h => /^#?([0-9a-fA-F]{6}|[0-9a-fA-F]{3})$/.test(String(h).trim());
const rgb = h => { h = normHex(h); return [1, 3, 5].map(i => parseInt(h.slice(i, i + 2), 16) / 255); };
const toHex = a => '#' + a.map(v => Math.round(Math.max(0, Math.min(1, v)) * 255).toString(16).padStart(2, '0')).join('').toUpperCase();
const sec = w => w.secondary || w.primary;
const ter = w => w.tertiary || sec(w);
const patternId = name => name === 'Custom' ? CUSTOM_ID : (PATTERNS[name] ?? 0);
const isAnimated = w => w.pattern === 'Custom' || ANIMATED.has(PATTERNS[w.pattern]);
const hasPalette = w => Array.isArray(w.paletteBody) && w.paletteBody.length >= 4 && Array.isArray(w.paletteAccent) && w.paletteAccent.length >= 4;
const patternName = p => p === 'Custom' ? 'свой узор (GLSL)' : (PATTERN_RU[p] || p);

// ---------- WebGL ----------
const glc = document.createElement('canvas');
const gl = glc.getContext('webgl2', { premultipliedAlpha: false, preserveDrawingBuffer: true, antialias: false });
const VS = `#version 300 es
in vec2 pos; out highp vec2 UV; out highp vec2 UV2;
void main() { UV = vec2(pos.x, 1.0 - pos.y); UV2 = pos; gl_Position = vec4(pos * 2.0 - 1.0, 0.0, 1.0); }`;
const PLAIN = `#version 300 es
precision highp float; uniform sampler2D TEXTURE; in highp vec2 UV; in highp vec2 UV2; out vec4 fragColor;
void main() { fragColor = texture(TEXTURE, UV); }`;
const userLineOffset = SHADER.slice(0, SHADER.indexOf('//@CUSTOM@')).split('\n').length - 1;
let plain = null;
const programs = new Map(); // код своего узора -> программа (или ошибка)
function compile(type, src) {
  const s = gl.createShader(type); gl.shaderSource(s, src); gl.compileShader(s);
  if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) { const log = gl.getShaderInfoLog(s); gl.deleteShader(s); throw new Error(log); }
  return s;
}
function link(vs, fs) {
  const p = gl.createProgram(); gl.attachShader(p, compile(gl.VERTEX_SHADER, vs)); gl.attachShader(p, compile(gl.FRAGMENT_SHADER, fs));
  gl.bindAttribLocation(p, 0, 'pos'); gl.linkProgram(p);
  if (!gl.getProgramParameter(p, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(p));
  p.loc = {}; return p;
}
// Программа шейдера со своим узором code. Возвращает { prog } или { error } с номерами строк пользовательского кода.
function getProgram(code) {
  code = code || CUSTOM_EXAMPLE;
  if (programs.has(code)) return programs.get(code);
  let r;
  try { r = { prog: link(VS, SHADER.replace('//@CUSTOM@', code)) }; }
  catch (e) {
    r = { error: String(e.message).replace(/ERROR: 0:(\d+):/g, (m, n) => { const u = +n - userLineOffset; return u >= 1 ? `строка ${u}:` : `шейдер ${n}:`; }) };
  }
  if (programs.size > 40) { for (const [k, v] of programs) { if (v.prog) gl.deleteProgram(v.prog); programs.delete(k); break; } }
  programs.set(code, r); return r;
}
if (gl) {
  const buf = gl.createBuffer(); gl.bindBuffer(gl.ARRAY_BUFFER, buf);
  gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([0, 0, 1, 0, 0, 1, 1, 1]), gl.STATIC_DRAW);
  gl.enableVertexAttribArray(0); gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);
  plain = link(VS, PLAIN);
}
function u(p, name) { if (!(name in p.loc)) p.loc[name] = gl.getUniformLocation(p, name); return p.loc[name]; }
function set1(p, n, v) { const l = u(p, n); if (l) gl.uniform1f(l, v); }
function set3(p, n, v) { const l = u(p, n); if (l) gl.uniform3fv(l, v); }
function set4(p, n, v) { const l = u(p, n); if (l) gl.uniform4fv(l, v); }
// Зеркало WeaponWrapSystem.CreateShader.
function setWrap(p, w, accentOnly) {
  set3(p, 'primary', rgb(w.primary)); set3(p, 'secondary', rgb(sec(w))); set3(p, 'tertiary', rgb(ter(w)));
  set1(p, 'pattern', patternId(w.pattern)); set1(p, 'metallic', w.metallic ? 1 : 0);
  set1(p, 'strength', accentOnly ? 0 : w.strength); set1(p, 'brightness', w.brightness); set1(p, 'alpha', w.alpha);
  set1(p, 'patternScale', w.patternScale); set1(p, 'detail', w.detail); set1(p, 'flatten', accentOnly ? 0 : w.flatten);
  set3(p, 'trim', rgb(w.trim || '#FFFFFF')); set1(p, 'trimMode', w.trim && !accentOnly ? 1 : 0);
  const parts = w.parts || '#FFFFFF', parts2 = w.parts2 || parts;
  set3(p, 'parts', rgb(parts)); set3(p, 'parts2', rgb(parts2)); set3(p, 'parts3', rgb(w.parts3 || parts2));
  set1(p, 'partsMode', w.parts && !accentOnly ? 1 : 0);
  set1(p, 'partsAreas', (w.partsAreas || []).reduce((m, a) => m | (AREAS[a] || 0), 0)); set1(p, 'partsThreshold', w.partsThreshold);
  set3(p, 'fade', rgb(w.fade || '#000000')); set1(p, 'fadeMode', w.fade ? 1 : 0); set1(p, 'fadeDetails', w.fadeDetails);
  set1(p, 'fadeAxis', w.fadeAxis === 'Down' ? 1 : 0); set1(p, 'cellShade', w.cellShade);
  set3(p, 'accent', rgb(w.accent || '#FFFFFF')); set1(p, 'accentMode', w.accent ? 1 : 0);
  for (const s of SOURCES) { const c = w.remap && w.remap[s]; set4(p, 'remap' + s, c ? [...rgb(c), 1] : [0, 0, 0, 0]); }
  const pal = hasPalette(w);
  set1(p, 'paletteMode', pal ? 1 : 0);
  for (let i = 0; i < 4; i++) { set3(p, 'paletteBody' + i, pal ? rgb(w.paletteBody[i]) : [0, 0, 0]); set3(p, 'paletteAccent' + i, pal ? rgb(w.paletteAccent[i]) : [0, 0, 0]); }
}

// Текстуры спрайтов.
const texCache = new Map();
function loadImg(src) { return new Promise(r => { const i = new Image(); i.onload = () => r(i); i.onerror = () => r(null); i.src = src; }); }
async function loadGuns(list) {
  if (!gl) return;
  for (const g of list) {
    for (const k of ['base', 'mag']) {
      if (!g[k] || texCache.has(g[k])) continue;
      const img = await loadImg(g[k]); if (!img) continue;
      const t = gl.createTexture(); gl.bindTexture(gl.TEXTURE_2D, t);
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, img);
      for (const [a, b] of [[gl.TEXTURE_MIN_FILTER, gl.NEAREST], [gl.TEXTURE_MAG_FILTER, gl.NEAREST], [gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE], [gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE]]) gl.texParameteri(gl.TEXTURE_2D, a, b);
      texCache.set(g[k], { t, w: img.width, h: img.height });
    }
  }
}
function drawLayer(p, tex, w, t, accentOnly) {
  gl.useProgram(p); gl.activeTexture(gl.TEXTURE0); gl.bindTexture(gl.TEXTURE_2D, tex.t);
  const l = u(p, 'TEXTURE'); if (l) gl.uniform1i(l, 0);
  if (p !== plain) { setWrap(p, w, accentOnly); set1(p, 'TIME', t); gl.uniform2f(u(p, 'TEXTURE_PIXEL_SIZE'), 1 / tex.w, 1 / tex.h); }
  gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
}
// Рисует оружие с обёрткой w в 2D-канвас out (scale — экранных пикселей на пиксель спрайта).
// code — свой GLSL-узор (нужен, только если w.pattern === 'Custom').
function renderGun(out, gun, w, t, scale, code) {
  if (!gl) return;
  const base = texCache.get(gun.base); if (!base) return;
  const pr = getProgram(w.pattern === 'Custom' ? code : null);
  const prog = pr.prog || getProgram(null).prog; if (!prog) return;
  const W = base.w * scale, H = base.h * scale;
  if (glc.width !== W || glc.height !== H) { glc.width = W; glc.height = H; }
  gl.viewport(0, 0, W, H); gl.clearColor(0, 0, 0, 0); gl.clear(gl.COLOR_BUFFER_BIT);
  gl.enable(gl.BLEND); gl.blendFuncSeparate(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA, gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
  drawLayer(prog, base, w, t, false);
  const mag = gun.mag && texCache.get(gun.mag);
  if (mag) {
    // Как render_gun в превью: палитра красит магазин целиком, диоды/замена — только акцент, иначе как есть.
    if (hasPalette(w)) drawLayer(prog, mag, w, t, false);
    else if (w.accent || Object.keys(w.remap || {}).length) drawLayer(prog, mag, w, t, true);
    else drawLayer(plain, mag, w, t, false);
  }
  if (out.width !== W || out.height !== H) { out.width = W; out.height = H; }
  const ctx = out.getContext('2d'); ctx.clearRect(0, 0, W, H); ctx.drawImage(glc, 0, 0);
}

// ---------- YAML ----------
const ORDER = ['pattern', 'primary', 'secondary', 'tertiary', 'metallic', 'strength', 'brightness', 'alpha', 'patternScale', 'detail', 'flatten', 'cellShade',
  'trim', 'parts', 'parts2', 'parts3', 'partsAreas', 'partsThreshold', 'fade', 'fadeDetails', 'fadeAxis', 'accent', 'remap', 'paletteBody', 'paletteAccent', 'inhandColor'];
const kebab = s => s.replace(/([a-z0-9])([A-Z])/g, '$1-$2').toLowerCase();
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);
function toYaml(w) {
  let y = `- type: weaponWrap\n  id: ${w.id}\n  name: weapon-wrap-${kebab(w.id)}\n`;
  for (const k of ORDER) {
    let v = w[k]; const d = DEFAULTS[k];
    if (k !== 'pattern' && k !== 'primary' && (v == null || same(v, d))) continue;
    if (k === 'remap') { if (!Object.keys(v).length) continue; y += '  remap:\n' + SOURCES.filter(s => v[s]).map(s => `    ${s}: "${v[s]}"\n`).join(''); continue; }
    if (k === 'paletteBody' || k === 'paletteAccent') { if (!hasPalette(w)) continue; y += `  ${k}: [${v.map(c => `"${c}"`).join(', ')}]\n`; continue; }
    if (k === 'partsAreas') { if (!w.parts) continue; y += `  partsAreas: [${v.join(', ')}]\n`; continue; }
    if (k === 'partsThreshold' && !w.parts) continue;
    if ((k === 'fadeDetails' || k === 'fadeAxis') && !w.fade) continue;
    if (k === 'pattern' && v === 'Custom') { y += '  pattern: Custom # свой узор (GLSL), в игре его ещё нет\n'; continue; }
    if (typeof v === 'string' && v.startsWith('#')) v = `"${v}"`;
    else if (typeof v === 'number') v = +v.toFixed(4);
    y += `  ${k}: ${v}\n`;
  }
  return y;
}
function parseScalar(v) {
  v = v.replace(/\s+#.*$/, '').trim();
  if (/^".*"$|^'.*'$/.test(v)) return v.slice(1, -1);
  if (v === 'true') return true; if (v === 'false') return false;
  if (/^\[.*\]$/.test(v)) return v.slice(1, -1).split(',').map(x => parseScalar(x)).filter(x => x !== '');
  if (v !== '' && isFinite(+v)) return +v;
  return v;
}
// Записи weaponWrap из текста wraps.yml (подмножество YAML: ключ: значение, [списки], вложенные remap и списки «- x»).
function parseYaml(text) {
  const entries = []; let curE = null, nest = null;
  for (const raw of text.replace(/\r/g, '').split('\n')) {
    if (!raw.trim() || raw.trim().startsWith('#')) continue;
    let m;
    if ((m = raw.match(/^-\s+(\w+):\s*(.*)$/))) { curE = { [m[1]]: parseScalar(m[2]) }; entries.push(curE); nest = null; continue; }
    if (!curE) continue;
    if ((m = raw.match(/^ {2}(\w+):\s*(.*)$/))) { const v = m[2].replace(/\s+#.*$/, '').trim(); if (v === '') { nest = m[1]; curE[nest] = null; } else { nest = null; curE[m[1]] = parseScalar(v); } continue; }
    if (nest && (m = raw.match(/^\s{2,}-\s*(.*)$/))) { if (!Array.isArray(curE[nest])) curE[nest] = []; curE[nest].push(parseScalar(m[1])); continue; }
    if (nest && (m = raw.match(/^\s{4,}(\w+):\s*(.*)$/))) { if (!curE[nest] || Array.isArray(curE[nest])) curE[nest] = {}; curE[nest][m[1]] = parseScalar(m[2]); continue; }
  }
  return entries.filter(e => !e.type || e.type === 'weaponWrap').map(e => {
    let base = {};
    if (e.parent) { const p = WRAPS.find(w => w.id === e.parent) || (store.get('saved', []).find(w => w.id === e.parent)); if (p) base = structuredClone(p); }
    delete base.ru; delete base.en;
    const o = { ...base, ...e }; delete o.type; delete o.parent; delete o.drawn;
    const known = WRAPS.find(w => w.id === o.id);
    o.ru = o.ru || (known ? known.ru : o.id); o.en = o.en || (known ? known.en : o.id);
    if (o.pattern && !(o.pattern in PATTERNS) && o.pattern !== 'Custom') throw new Error(`Неизвестный узор «${o.pattern}» в ${o.id}`);
    for (const k of Object.keys(o)) if (!(k in DEFAULTS) && !['id', 'ru', 'en'].includes(k)) delete o[k];
    return normalize(o);
  });
}

// ---------- рецепт (обёртка в ссылке) ----------
function encode(o) { return btoa(unescape(encodeURIComponent(JSON.stringify(o)))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, ''); }
function decode(s) { s = s.replace(/-/g, '+').replace(/_/g, '/'); return JSON.parse(decodeURIComponent(escape(atob(s)))); }

// ---------- мелочи интерфейса ----------
function el(tag, attrs = {}, ...kids) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) { if (k === 'class') e.className = v; else if (k.startsWith('on')) e.addEventListener(k.slice(2), v); else if (v !== null && v !== undefined) e.setAttribute(k, v); }
  for (const c of kids.flat()) if (c != null) e.append(c);
  return e;
}
function copy(text, msg) {
  const done = () => toast(msg || 'Скопировано');
  if (navigator.clipboard && navigator.clipboard.writeText) navigator.clipboard.writeText(text).then(done, () => fallbackCopy(text, done)); else fallbackCopy(text, done);
}
function fallbackCopy(text, done) { const t = el('textarea'); t.value = text; document.body.append(t); t.select(); try { document.execCommand('copy'); done(); } catch (e) { } t.remove(); }
let toastEl = null;
function toast(msg) { if (toastEl) toastEl.remove(); toastEl = el('div', { class: 'toast', role: 'status' }, msg); document.body.append(toastEl); const e = toastEl; setTimeout(() => e.remove(), 1800); }
const issueUrl = n => CONFIG.repo ? `https://github.com/${CONFIG.repo}/issues/${n}` : '#';
