# MODLOG: заводы в духе Mindustry

Журнал работы по циклу `mod-any-game` из [universal-modder](https://github.com/rehan-remade/universal-modder).
Что делает модуль, описано в `README.md`. Здесь записано, как его проверять и обо что спотыкались.

## Маршрут
- Поиск по базе знаний (`um kb search`): заметок по SS14/RobustToolbox нет. Есть заметка по Mindustry
  (её мод-API) и по Factorio-конвейерам в Minecraft (идеи блокировки и сканирования).
- Выбран `mashup-mods` → Pattern 1 «port the content». Правила Mindustry переписаны как родной
  контент SS14: C#-система, YAML-рецепты, собственные спрайты. Mindustry не запускается и не
  поставляется. Passthrough (две игры одновременно) отвергнут: нужна механика, а не внешний вид.
- Не ломать то, что уже есть: конвейеры SS14 используются как есть, разгрузчик умеет
  разгружать бункер существующего `OreMiningDrill`.

## Оракул: интеграционные тесты
`Content.IntegrationTests/Tests/_Horizon/FactoryTest.cs`, 13 тестов на настоящем сервере:

| Тест | Что доказывает |
|---|---|
| `OreFromCrateEndsUpAsSheetsInCollector` | Целая линия через настоящий конвейер: ящик → разгрузчик → лента → плавильня → приёмник |
| `SmelterTurnsOreIntoSheets`, `AlloyFurnaceNeedsBothInputs` | Рецепты, в том числе с двумя входами |
| `UnpoweredMachineDoesNothing` | Без питания машина стоит |
| `BlockedOutputStallsAndResumes` | Заваленный выход останавливает машину, после расчистки она продолжает |
| `BufferTakesOnlyWhatRecipesNeed` | Буфер берёт не больше 10 крафтов и не трогает ненужное |
| `RotatedMachineOutputsWhereItsArrowPoints` | Выход по стрелке после поворота |
| `UnloaderEmptiesCrateBehindIt`, `UnloaderFilterPullsOnlyOneKind` | Разгрузчик и его фильтр |
| `LockedRecipeIsTheOnlyOneRun` | Закреплённый рецепт |
| `DrillMinesAdjacentVeins`, `DrillMinesTheDominantOre` | Бур, выбор руды, порода не разрушается |
| `CollectorStoresDeliveredItems` | Приёмник |

Запуск:
```
dotnet build Content.IntegrationTests/Content.IntegrationTests.csproj
dotnet test Content.IntegrationTests/Content.IntegrationTests.csproj --no-build \
  --filter "FullyQualifiedName~FactoryTest" --logger trx
```
Ещё проверено:
- `MaterialArbitrageTest` проходит;
- YAML-линтер не находит ошибок в новых файлах;
- `um publish check` по всем 36 файлам против клона Mindustry: PASS, ни одного скопированного файла.

**Не проверено:** игра живым человеком, внешний вид при настоящем освещении, баланс.

## Ресурсы и турели Mindustry (второй этап)
- По просьбе пользователя использованы текстуры Mindustry. Это свободное ПО под GPL-3.0, оно
  разрешает распространение, а GPLv3 совместима с AGPL-3.0 репозитория. В `meta.json` стоит честная
  лицензия `GPL-3.0` с авторством. Схема `.github/rsi-schema.json` перечисляет только CC-лицензии,
  но CI её не проверяет, а в репозитории уже есть RSI с лицензиями вне этого списка.
- `um publish check` против клона Mindustry даёт PASS, но это **не** означает «файлов Mindustry нет»:
  конвертер пересохраняет PNG, и побайтная проверка их не видит. Арт из Mindustry есть, и он
  помечен лицензией.
- Ещё 6 тестов: все прототипы спавнятся, цепочка металлолом → песок → кремний, бур добывает медь
  Mindustry, Дуо заряжается с клетки и стреляет, Дуо и Дуга сами (ИИ) стреляют по враждебному карпу.
  Итого 19 тестов, все проходят.

## Мост с настоящим Mindustry (ветка `mindustry-bridge`)
- Полный порт Mindustry в SS14 не делаем: это воссоздание чужой игры. Вместо него маршрут
  `mashup-mods` Pattern 2 (passthrough): обе игры работают, между ними ходят предметы. Контракт, по
  гайду написанный до кода: `Content.Server/_Horizon/MindustryBridge/CONTRACT.md`; запуск: `README.md` там же.
- Сервер Mindustry собран из исходников (`./gradlew server:dist`, коммит `19a0f40`). GitHub Releases из
  контейнера закрыт (403).
- Мод `Tools/_Horizon/MindustryBridge` (Java, `gradle jar -PmindustryDir=...`): TCP на 127.0.0.1, JSON по
  строкам, токен, `ack`/`nack`, повторы по id.
- Оракул: 4 теста против поддельного Mindustry и 1 сквозной против настоящего сервера (прошёл).

## Грабли
1. **Все интеграционные тесты (и YAML-линтер) падают при старте пула в чистом окружении** с ошибкой
   «migration 'AdminLogs' cannot be executed in a transaction». EF пишет WARN при миграции SQLite, а
   пул валит тест на любом WARN. Существующие тесты падают так же. Для локального прогона можно
   временно поднять `FailureLogLevel` до `Error` в `PoolManager.cs`. В репозиторий это не закоммичено.
2. **Тест «Skipped» без причины.** Пара не возвращена в пул, срабатывает `Assert.Warn("Test was
   dirty-disposed.")`, а vstest показывает предупреждение как Skipped. Каждый тест должен
   заканчиваться `await pair.CleanReturnAsync();`.
3. **Предмет лежит на работающем конвейере и не едет.** На тестовой сетке нет гравитации, а в
   невесомости конвейеры SS14 ничего не двигают. В тестах гравитация включается в `MakeFloor`. На
   станциях она есть.
4. **Разгрузчик не видит ящик позади себя.** Ящики обычно не заякорены, поэтому поиск идёт через
   `EntityLookupSystem` по клетке, а не через заякоренные сущности.
5. **Сборка `Robust.Shared` с сотнями CS0246** (Lidgren, NetSerializer): нужны вложенные сабмодули,
   `git submodule update --init --recursive` внутри `RobustToolbox`.
6. **Запуск в контейнере** (если понадобится): нет IPv6, поэтому `--cvar net.bindto=0.0.0.0`;
   `auth.mode` — число (`2`). Клиенту под Xvfb нужен `ALSOFT_DRIVERS=null`, иначе он падает на
   загрузке звуков с ключом 0.

7. **Турель со штатным ИИ не стреляет в тесте**, хотя заряжена: HTN даже не строит план. В
   StarHorizon NPC засыпают, когда рядом нет игроков (`npc.pause_when_no_players_in_range`,
   проверка раз в 2 с), а на тестовой карте игроков нет. В тестах турелей этот cvar выключается
   (`KeepNpcsAwake`). В игре турели работают, пока рядом есть игрок.
8. **`MaterialArbitrageTest` падает** с `KeyNotFoundException: 'upgraded'` — на чистом коммите
   без изменений фабрики тоже. Это сломанные графы апгрейда мехов, к фабрике отношения не имеет.

9. **Сборка Mindustry падает с 429 Too Many Requests от Maven Central.** Это троттлинг общего IP прокси,
   он плавает. Помогли init-скрипт Gradle с Plugin Portal первым (`pluginManagement.repositories {
   gradlePluginPortal(); mavenCentral() }`), сборка в один поток (`--max-workers=1`) и повтор с паузой.
10. **Неверный токен пишет `[ERRO]`, и тест на него падает от самого лога.** В этом тесте пул
    переключается на `RTCVars.FailureLogLevel = Fatal` (из `Robust.UnitTesting`; пара откатит).

11. **Мост SS14 молчит, хотя cvar включены.** Сервер SS14 без игроков стоит на паузе, и системы не
    тикают. Мост подключается, когда заходит первый игрок.
12. **Клиент Mindustry пишет «Incompatible mods: missing horizon-bridge».** Клиент отключает моды с
    `minGameVersion` ниже 154 как устаревшие, а сервер этого не проверяет. В `mod.hjson` теперь `154`.
13. **Аплинк в Mindustry ничего не принимает, у тайла `build == null`.** `Block.hasBuilding()` верно только
    при `update || destructible`, а у блока оба были `false`. Теперь оба `true`.
14. **На клиенте Mindustry конвейер у аплинка выглядит забитым, хотя сервер забирает предметы.** Клиент
    сам симулирует конвейеры, а моста у него нет. На сетевом клиенте `acceptItem` теперь возвращает `true`
    (решает сервер). Баги 12–14 нашлись только на скриншотах с настоящими клиентами; после них сквозной
    тест ставит настоящий аплинк через `js`.

## Дальше
- Баланс времени крафта, потребления и стоимости постройки.
- Сортировщик и переливной затвор (sorter и overflow gate из Mindustry).
- Возможно, открывать машины через исследования, а не бесплатной постройкой.
