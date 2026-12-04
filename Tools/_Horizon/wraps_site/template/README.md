# Обёртки оружия StarHorizon

Сайт на GitHub Pages:
- **Каталог** (`index.html`): все обёртки из игры на настоящих спрайтах.
- **Редактор** (`editor.html`): собрать свою обёртку, накидать варианты, написать свой узор на GLSL, получить YAML для `wraps.yml`.
- **Библиотека** (`library.html`): скины игроков с лайками.

Превью считает настоящий игровой шейдер `weapon_wrap.swsl`, переведённый в WebGL2.

## Как устроена библиотека
- Скин — это issue по форме «Скин обёртки» с меткой `skin`. Кнопка «Выложить в библиотеку» в редакторе сама заполняет форму.
- Бот (`.github/workflows/library.yml` → `scripts/build_library.py`) проверяет YAML, ставит метку `skin-ok` или `skin-invalid`, отвечает комментарием и пересобирает `data/library.json`.
- Лайк — кнопка 👍 на карточке, без регистрации. Лайки хранит Cloudflare Worker (`Tools/_Horizon/wraps_site/worker/worker.js` в StarHorizon, база D1), его адрес — `likesApi` в `data/config.json`.
- Если `likesApi` пустой, лайк — 👍 на issue: счётчики обновляются раз в час, а на странице подтягиваются вживую через публичный API GitHub.
- Модерация: закрыть issue или поставить метку `hidden`. После этого скин пропадает из библиотеки при следующей сборке. Можно запустить вручную: Actions → «Библиотека скинов» → Run workflow.

## Первый запуск
1. **Settings → Pages → Build and deployment → Source: GitHub Actions.**
2. **Issues → Labels:** создать `skin`, `skin-ok`, `skin-invalid`, `hidden`. Метку `skin` форма ставит сама, но она должна существовать.
3. **Settings → Actions → General → Workflow permissions:** Read and write.
4. Запушить в `main`. Воркфлоу соберёт библиотеку и опубликует сайт по адресу `https://<владелец>.github.io/<репозиторий>/`.

## Обновление из StarHorizon
Каталог, редактор, `data/official.json`, `data/meta.json`, `assets/` генерируются в репозитории игры:

```bash
python3 Tools/_Horizon/weapon_wrap_site.py site
```

Воркфлоу `.github/workflows/wraps-site.yml` в StarHorizon делает это сам при изменении обёрток или шейдера и пушит сюда. Для этого в StarHorizon нужны:
- **переменная** `WRAPS_SITE_REPO` = `владелец/репозиторий` (Settings → Secrets and variables → Actions → Variables);
- **секрет** `WRAPS_SITE_TOKEN`: fine-grained PAT с доступом только к этому репозиторию, права Contents и Workflows: Read and write. Workflows нужны, потому что синхронизация обновляет `.github/workflows`.

При синхронизации `data/library.json` и этот README не затираются. Форма, воркфлоу и бот (`.github/`, `scripts/`) обновляются из StarHorizon.

## Проверка бота локально
```bash
WRAPS_FIXTURE=issues.json python3 scripts/build_library.py
```
`issues.json` — ответ `GET /repos/.../issues`. Комментарии и метки в этом режиме только печатаются.
