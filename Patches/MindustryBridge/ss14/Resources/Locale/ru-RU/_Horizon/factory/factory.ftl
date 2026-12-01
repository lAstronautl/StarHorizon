factory-output-direction = [color=yellow]Стрелка[/color] на корпусе показывает, куда выходит продукция.

factory-crafter-recipes = Рецепты:
factory-crafter-recipe-line = • {$recipe} ({$time} с)
factory-crafter-buffer = Загружено: {$buffer}
factory-crafter-progress = Изготавливает {$output}: {$percent}%
factory-crafter-rejected = Сейчас это не нужно.
factory-crafter-inserted = Загружено: {$amount}.
factory-crafter-verb-category = Рецепт
factory-crafter-verb-auto = Любой рецепт
factory-crafter-selected = Рецепт: {$recipe}

factory-drill-mining = Добывает {$ore} из {$veins} {$veins ->
    [one] жилы
   *[other] жил
}, по одной каждые {$time} с.
factory-drill-no-ore = Рядом нет рудных жил. Поставьте бур вплотную к породе с рудой.

factory-unloader-filter-none = Выгружает всё.
factory-unloader-filter = Выгружает только: {$item}.
factory-unloader-verb-category = Фильтр выгрузки
factory-unloader-verb-any = Всё

ent-FactoryDrill = заводской бур
    .desc = Добывает руду из жил в окружающей породе, не разрушая её, и выкладывает её туда, куда указывает стрелка. Чем больше рядом жил одной руды, тем быстрее работает.
ent-FactorySmelter = заводская плавильня
    .desc = Переплавляет доставленную на неё руду в листы и слитки и выталкивает их туда, куда указывает стрелка.
ent-FactoryAlloyFurnace = сплавная печь
    .desc = Сплавляет два материала: пласталь и укреплённые стёкла.
ent-FactoryPress = заводской пресс
    .desc = Прессует листы стали в стержни и тянет провод. Альт-клик закрепляет один рецепт.
ent-FactoryUnloader = разгрузчик
    .desc = Достаёт предметы из ящика, шкафа, бункера бура или приёмника позади себя и выкладывает их туда, куда указывает стрелка. Альт-клик задаёт фильтр.
ent-FactoryCollector = приёмник
    .desc = Конец производственной линии. Складывает всё, что на него доставлено; откройте его, чтобы забрать товар.
