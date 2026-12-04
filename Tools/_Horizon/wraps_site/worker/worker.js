// Лайки библиотеки скинов: один клик, без регистрации.
// Привязки: DB (база D1). Переменные: ALLOWED_ORIGIN, SITE_URL. Секрет: SALT.
const VOTER = /^[0-9a-f-]{36}$/i;
let ready = false, skins = null, skinsAt = 0;

async function init(env) {
  if (ready) return;
  await env.DB.batch([
    env.DB.prepare('CREATE TABLE IF NOT EXISTS likes (skin INTEGER NOT NULL, voter TEXT NOT NULL, iphash TEXT NOT NULL, created INTEGER NOT NULL, PRIMARY KEY (skin, voter))'),
    env.DB.prepare('CREATE INDEX IF NOT EXISTS likes_ip ON likes (skin, iphash)'),
    env.DB.prepare('CREATE TABLE IF NOT EXISTS actions (iphash TEXT NOT NULL, at INTEGER NOT NULL)'),
    env.DB.prepare('CREATE INDEX IF NOT EXISTS actions_ip ON actions (iphash, at)'),
  ]);
  ready = true;
}

async function sha(text) {
  const buf = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text));
  return [...new Uint8Array(buf)].map(b => b.toString(16).padStart(2, '0')).join('').slice(0, 32);
}

// Скин должен быть в библиотеке сайта (список кешируется на 5 минут).
async function skinExists(env, skin) {
  if (!env.SITE_URL) return true;
  if (!skins || Date.now() - skinsAt > 300000) {
    try {
      const r = await fetch(env.SITE_URL.replace(/\/$/, '') + '/data/library.json', { cf: { cacheTtl: 60 } });
      const d = await r.json();
      skins = new Set((d.skins || []).map(s => s.issue));
      skinsAt = Date.now();
    } catch (e) {
      return true; // сайт недоступен — не ломаем лайки
    }
  }
  return skins.has(skin);
}

export default {
  async fetch(req, env, ctx) {
    const origin = req.headers.get('Origin') || '';
    const allowed = (env.ALLOWED_ORIGIN || '').split(',').map(s => s.trim()).filter(Boolean);
    const cors = allowed.includes(origin) ? {
      'Access-Control-Allow-Origin': origin, 'Access-Control-Allow-Methods': 'GET, POST, OPTIONS',
      'Access-Control-Allow-Headers': 'Content-Type', 'Access-Control-Max-Age': '86400', 'Vary': 'Origin',
    } : { 'Vary': 'Origin' };
    const json = (data, status = 200, extra = {}) =>
      new Response(JSON.stringify(data), { status, headers: { 'Content-Type': 'application/json; charset=utf-8', ...cors, ...extra } });

    if (req.method === 'OPTIONS') return new Response(null, { status: 204, headers: cors });
    await init(env);
    const url = new URL(req.url);

    // Счётчики всех скинов: { "12": 5, ... }
    if (req.method === 'GET' && url.pathname === '/likes') {
      const { results } = await env.DB.prepare('SELECT skin, COUNT(*) AS n FROM likes GROUP BY skin').all();
      return json(Object.fromEntries(results.map(r => [r.skin, r.n])), 200, { 'Cache-Control': 'public, max-age=15' });
    }

    // Какие скины лайкнул этот браузер.
    if (req.method === 'GET' && url.pathname === '/mine') {
      const voter = url.searchParams.get('voter') || '';
      if (!VOTER.test(voter)) return json({ error: 'voter' }, 400);
      const { results } = await env.DB.prepare('SELECT skin FROM likes WHERE voter = ?').bind(voter).all();
      return json(results.map(r => r.skin));
    }

    // Поставить или снять лайк: { skin, voter } -> { skin, count, liked }
    if (req.method === 'POST' && url.pathname === '/like') {
      if (!cors['Access-Control-Allow-Origin']) return json({ error: 'origin' }, 403);
      let body;
      try { body = await req.json(); } catch (e) { return json({ error: 'json' }, 400); }
      const skin = Number(body.skin), voter = String(body.voter || '');
      if (!Number.isInteger(skin) || skin < 1 || skin > 1e7 || !VOTER.test(voter)) return json({ error: 'bad request' }, 400);

      const iphash = await sha((req.headers.get('CF-Connecting-IP') || '0') + (env.SALT || ''));
      const now = Date.now();
      const recent = await env.DB.prepare('SELECT COUNT(*) AS n FROM actions WHERE iphash = ? AND at > ?').bind(iphash, now - 60000).first('n');
      if (recent >= 30) return json({ error: 'Слишком часто, подождите минуту' }, 429);
      if (!(await skinExists(env, skin))) return json({ error: 'Нет такого скина' }, 404);
      await env.DB.prepare('INSERT INTO actions (iphash, at) VALUES (?, ?)').bind(iphash, now).run();

      let liked;
      const had = await env.DB.prepare('SELECT 1 FROM likes WHERE skin = ? AND voter = ?').bind(skin, voter).first();
      if (had) {
        await env.DB.prepare('DELETE FROM likes WHERE skin = ? AND voter = ?').bind(skin, voter).run();
        liked = false;
      } else {
        const perIp = await env.DB.prepare('SELECT COUNT(*) AS n FROM likes WHERE skin = ? AND iphash = ?').bind(skin, iphash).first('n');
        if (perIp >= 3) return json({ error: 'С этого адреса уже хватает лайков на этот скин' }, 429);
        await env.DB.prepare('INSERT OR IGNORE INTO likes (skin, voter, iphash, created) VALUES (?, ?, ?, ?)').bind(skin, voter, iphash, now).run();
        liked = true;
      }
      ctx.waitUntil(env.DB.prepare('DELETE FROM actions WHERE at < ?').bind(now - 3600000).run());
      const count = await env.DB.prepare('SELECT COUNT(*) AS n FROM likes WHERE skin = ?').bind(skin).first('n');
      return json({ skin, count, liked });
    }

    return json({ error: 'not found' }, 404);
  },
};
