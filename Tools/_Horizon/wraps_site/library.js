// _Horizon: библиотека скинов игроков. Скин — issue в репозитории сайта.
// Лайк — кнопка на карточке через воркер лайков (CONFIG.likesApi, Tools/_Horizon/wraps_site/worker/worker.js),
// без регистрации: голос браузера — случайный id в localStorage. Без воркера лайк — 👍 на issue,
// а живые 👍 подтягиваются из публичного API GitHub. data/library.json собирает бот (scripts/build_library.py).
'use strict';
const grid = document.getElementById("grid"), statusEl = document.getElementById("status");
const q = document.getElementById('q'), sortSel = document.getElementById('sort'), gunSel = document.getElementById('gun');
let skins = [], useAnco = false, shown = new Set();
const API = (CONFIG.likesApi || '').replace(/\/+$/, '');
const mine = new Set(), busy = new Set();
let voterId = null;
function voter() {
  if (voterId) return voterId;
  try { voterId = localStorage.getItem('wrapVoter'); } catch (e) { }
  if (!voterId || !/^[0-9a-f-]{36}$/i.test(voterId)) {
    const h = [...crypto.getRandomValues(new Uint8Array(16))].map(b => b.toString(16).padStart(2, '0')).join('');
    voterId = crypto.randomUUID ? crypto.randomUUID() : `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
    try { localStorage.setItem('wrapVoter', voterId); } catch (e) { }
  }
  return voterId;
}
function paintLike(btn, s) {
  const on = mine.has(s.issue);
  btn.setAttribute('aria-pressed', on);
  btn.title = on ? 'Убрать лайк' : 'Нравится';
  btn.textContent = '👍 ' + s.likes;
}
async function toggleLike(s, btn) {
  if (busy.has(s.issue)) return;
  busy.add(s.issue);
  const was = mine.has(s.issue), before = s.likes;
  // Сразу показываем результат, при ошибке откатываем.
  if (was) { mine.delete(s.issue); s.likes = Math.max(0, s.likes - 1); } else { mine.add(s.issue); s.likes++; }
  paintLike(btn, s);
  try {
    const r = await fetch(API + '/like', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ skin: s.issue, voter: voter() }) });
    const d = await r.json().catch(() => ({}));
    if (!r.ok) throw new Error(d.error || (r.status === 429 ? 'Слишком часто, подождите минуту' : 'Не получилось, попробуйте позже'));
    s.likes = d.count; if (d.liked) mine.add(s.issue); else mine.delete(s.issue);
  } catch (e) {
    s.likes = before; if (was) mine.add(s.issue); else mine.delete(s.issue);
    toast(e instanceof TypeError ? 'Нет связи с сервером лайков' : e.message);
  }
  busy.delete(s.issue);
  paintLike(btn, s);
}

function card(s) {
  const c = el('canvas', { 'aria-label': 'Превью: ' + s.ru });
  const likes = API ? el('button', { class: 'btn like', type: 'button', onclick: () => toggleLike(s, likes) }) : el('span', { class: 'likes' }, '👍 ' + s.likes);
  if (API) paintLike(likes, s);
  const custom = s.wrap.pattern === 'Custom';
  const showBtn = custom ? el('button', { class: 'btn', type: 'button', onclick: () => { shown.add(s.issue); showBtn.remove(); draw(art, 0); } }, 'Показать свой узор') : null;
  const art = el('div', { class: 'card' },
    el('div', { class: 'pic' }, c, showBtn),
    el('div', { class: 'meta' },
      el('div', { class: 'nm' }, s.ru),
      el('div', { class: 'by' }, `${s.author || s.login}${s.login && s.author !== s.login ? ' · @' + s.login : ''}`),
      el('div', { class: 'by' }, patternName(s.wrap.pattern) + (isAnimated(s.wrap) ? ' · анимация' : '')),
      s.description ? el('p', { class: 'desc' }, s.description) : null),
    el('div', { class: 'acts' }, likes,
      API ? el('a', { class: 'btn', href: s.url, target: '_blank', rel: 'noopener', title: 'Страница скина на GitHub' }, 'Обсудить')
        : el('a', { class: 'btn primary', href: s.url, target: '_blank', rel: 'noopener', title: 'Поставьте 👍 на странице скина на GitHub' }, 'Лайк'),
      el('a', { class: 'btn', href: 'editor.html#w=' + encode({ w: { ...s.wrap, ru: s.ru, en: s.wrap.en || s.ru }, ...(custom ? { code: s.glsl } : {}) }) }, 'В редактор'),
      el('button', { class: 'btn', type: 'button', onclick: () => copy(toYaml(s.wrap) + (custom ? '\n// GLSL:\n' + s.glsl : '')) }, 'YAML')));
  art._c = c; art._s = s; art._likes = likes;
  return art;
}
function draw(art, t) {
  const s = art._s, list = useAnco ? GUNS_ANCO : GUNS, g = list[+gunSel.value] || list[0];
  if (s.wrap.pattern === 'Custom' && !shown.has(s.issue)) { renderGun(art._c, g, { ...s.wrap, pattern: 'Solid' }, t, 4); return; }
  renderGun(art._c, g, s.wrap, t, 4, s.glsl);
}
function render() {
  const term = q.value.trim().toLowerCase();
  let list = skins.filter(s => !term || [s.ru, s.author, s.login, s.wrap.id, patternName(s.wrap.pattern)].join(' ').toLowerCase().includes(term));
  if (sortSel.value === 'new') list.sort((a, b) => b.created.localeCompare(a.created));
  else list.sort((a, b) => b.likes - a.likes || b.created.localeCompare(a.created));
  grid.textContent = '';
  for (const s of list) grid.append(card(s));
  for (const a of grid.children) draw(a, 0);
  statusEl.textContent = skins.length ? (list.length ? `Скинов: ${list.length}` : 'Ничего не найдено.') : '';
}
function fillGuns() {
  const list = useAnco ? GUNS_ANCO : GUNS; gunSel.textContent = '';
  list.forEach((g, i) => gunSel.append(el('option', { value: i }, g.name)));
}
let last = 0;
function loop(now) {
  if (now - last > 66) { // ~15 кадров в секунду хватает для превью
    last = now;
    for (const a of grid.children) if (isAnimated(a._s.wrap) && a._vis !== false) draw(a, now / 1000);
  }
  requestAnimationFrame(loop);
}
const io = 'IntersectionObserver' in window ? new IntersectionObserver(es => { for (const e of es) e.target._vis = e.isIntersecting; }) : null;
new MutationObserver(() => { if (io) for (const a of grid.children) io.observe(a); }).observe(grid, { childList: true });

async function apiLikes() {
  // Счётчики из воркера заменяют 👍 GitHub; скины без лайков — 0.
  try {
    const [r, m] = await Promise.all([fetch(API + '/likes', { cache: 'no-store' }), fetch(API + '/mine?voter=' + voter(), { cache: 'no-store' })]);
    if (!r.ok) return;
    const counts = await r.json();
    if (m.ok) for (const n of await m.json()) mine.add(n);
    for (const s of skins) s.likes = counts[s.issue] || 0;
    render();
  } catch (e) { }
}
async function liveLikes() {
  // Один запрос к публичному API: 👍 у всех открытых скинов (лимит 60 запросов в час на IP — хватит).
  try {
    const r = await fetch(`https://api.github.com/repos/${CONFIG.repo}/issues?labels=skin&state=open&per_page=100`, { headers: { Accept: 'application/vnd.github+json' } });
    if (!r.ok) return;
    const byNum = new Map((await r.json()).map(i => [i.number, i.reactions ? i.reactions['+1'] : null]));
    let changed = false;
    for (const s of skins) { const n = byNum.get(s.issue); if (n != null && n !== s.likes) { s.likes = n; changed = true; } }
    if (changed) render();
  } catch (e) { }
}

(async () => {
  document.getElementById('submit').href = CONFIG.repo ? `https://github.com/${CONFIG.repo}/issues/new?template=skin.yml` : '#';
  if (!CONFIG.repo) { statusEl.textContent = 'Библиотека ещё не настроена: не указан репозиторий сайта (data/config.json).'; document.getElementById('submit').hidden = true; }
  if (API) document.getElementById('like-hint').textContent = 'Лайк ставится кнопкой 👍 на карточке, регистрация не нужна.';
  if (!gl) { statusEl.textContent = 'Браузер не поддерживает WebGL2 — превью недоступно.'; }
  await loadGuns(GUNS); await loadGuns(GUNS_ANCO);
  fillGuns();
  try {
    const r = await fetch('data/library.json', { cache: 'no-cache' });
    if (r.ok) { const d = await r.json(); skins = (d.skins || []).map(s => ({ ...s, wrap: normalize(s.wrap) })); }
  } catch (e) { }
  if (!skins.length && CONFIG.repo) statusEl.textContent = 'Пока пусто. Будьте первым: соберите скин в редакторе и нажмите «Выложить в библиотеку».';
  if (API) for (const s of skins) s.likes = 0;
  render();
  if (API) { if (skins.length) apiLikes(); }
  else if (CONFIG.repo && skins.length) liveLikes();
  q.addEventListener('input', render); sortSel.addEventListener('change', render);
  gunSel.addEventListener('change', () => { for (const a of grid.children) draw(a, performance.now() / 1000); });
  document.getElementById('anco').addEventListener('change', e => { useAnco = e.target.checked; fillGuns(); for (const a of grid.children) draw(a, 0); });
  requestAnimationFrame(loop);
})();
