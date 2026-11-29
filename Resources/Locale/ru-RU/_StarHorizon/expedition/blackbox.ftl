expedition-blackbox-announcement = Задача: найдите чёрный ящик в глубине комплекса, активируйте его и скачайте данные. Пока данные качаются, оставайтесь рядом с ящиком: его сигнал привлечёт врагов.
expedition-blackbox-started = Скачивание данных началось ({$seconds} с). Оставайтесь в зоне {$radius} м вокруг ящика: без вас скачивание встаёт. Сигнал засекли, враги идут!
expedition-blackbox-busy = Ящик уже передаёт данные.
expedition-blackbox-done = Данные чёрного ящика скачаны. Задача выполнена!
expedition-hud-objective-activate = Активировать: {$name}
expedition-hud-objective-download = Скачать данные
expedition-hud-paused = (зона пуста)
ent-ExpeditionBlackBox = чёрный ящик
    .desc = Бортовой самописец пропавшего корабля, всё ещё подключённый к обломкам. Скачать данные получится не сразу, и его сигнал не останется незамеченным.
salvage-expedition-type-Retrieval = Чёрный ящик

salvage-expedition-type-Mining = Квота добычи
salvage-expedition-type-Repair = Ремонт шаттла
salvage-expedition-type-Sampling = Сбор образцов

expedition-depot-dropped = Приёмник сброшен рядом с вами. Сдавайте в него добычу.
expedition-depot-rejected = Приёмник это не принимает.
expedition-depot-accepted = Принято: {$count}
expedition-quota-announcement = Задача: добудьте и сдайте в приёмник {$count} руды. Приёмник сбросят в капсуле.
expedition-quota-done = Квота добычи выполнена!
expedition-samples-announcement = Задача: найдите в комплексе светящиеся образцы и сдайте в приёмник {$count} шт. Приёмник сбросят в капсуле.
expedition-samples-done = Приёмник с образцами поднят фултоном. Задача выполнена!
expedition-repair-announcement = Задача: шаттл рухнул посреди комплекса, его навигация сбита. Скачайте данные с консолей, разбросанных по комплексу, затем удержите шаттл, пока запускаются системы.
expedition-repair-incoming = Шаттл теряет управление и падает в районе ({$x}, {$y})!
expedition-repair-crashed = Шаттл рухнул посреди комплекса. Нужны данные с консолей комплекса: {$count} шт. Найдите консоли и скачайте данные.
expedition-repair-start = Вы начинаете скачивать данные с консоли...
expedition-repair-point-done = Данные с консоли скачаны.
expedition-repair-defend = Данные скачаны, системы шаттла запускаются. Удержите шаттл {$seconds} секунд: враги уже идут!
expedition-repair-done = Системы шаттла запущены, он уходит в БСС без экипажа. Задача выполнена!
expedition-repair-departing = Шаттл запускает двигатели: всех, кто на борту, высаживаем.

expedition-hud-ore = руда
expedition-hud-objective-quota = Сдать руду
expedition-hud-objective-samples = Сдать: {$name}
expedition-hud-objective-repair = Скачать данные с консолей
expedition-hud-objective-defend = Удержать шаттл

ent-ExpeditionDepot = приёмник экспедиции
    .desc = Автоматический приёмник. Руда и образцы в нём сразу учитываются и отправляются на орбиту.
ent-ExpeditionSample = инопланетный образец
    .desc = Светящийся кристаллический нарост. Учёные хорошо платят за такие.
ent-ExpeditionRepairPoint = консоль с данными
    .desc = Консоль комплекса с данными, без которых разбитый шаттл не взлетит. Данные можно скачать вручную.
ent-ExpeditionDropSiteMarker = место падения капсул экспедиции
    .desc = { ent-MarkerBase.desc }
    .suffix = Капсулы волн

expedition-samples-fulton = Образцы собраны! Привяжите приёмник к фултону, чтобы отправить их на орбиту.
expedition-samples-fulton-attached = Приёмник привязан к фултону: подъём через {$seconds} с.
expedition-depot-verb-fulton = Привязать к фултону
expedition-hud-objective-fulton = Отправить приёмник фултоном
