mindustry-bridge-disabled = Мост в Mindustry на этом сервере [color=gray]выключен[/color].
mindustry-bridge-connected = Мост в Mindustry [color=green]подключён[/color].
mindustry-bridge-disconnected = Мост в Mindustry [color=red]не подключён[/color]. Предметы ждут подключения.
mindustry-bridge-pending = Ждут подтверждения от Mindustry: {$count}.
mindustry-bridge-core = Ядро Mindustry: {$items}.
mindustry-bridge-queued = Ждут выгрузки: {$count}.

ent-MindustryBridgeTransmitter = передатчик моста в Mindustry
    .desc = Отправляет доставленные на него предметы в ядро связанного сервера Mindustry. Неизвестные мосту предметы остаются на полу.
ent-MindustryBridgeReceiver = приёмник моста из Mindustry
    .desc = Выкладывает по стрелке предметы, которые присылает аплинк связанного сервера Mindustry.
mindustry-bridge-mirror-name = {$name} (Mindustry)
ent-MindustryRift = разлом в Mindustry
    .desc = Связывает клетки вокруг себя с клетками вокруг разлома на связанном сервере Mindustry. Что построено здесь, появляется там и обратно, а люди и дроны видят друг друга.
ent-MindustryRiftBlock = постройка Mindustry
    .desc = Что-то, построенное по ту сторону разлома, в Mindustry. Её видно и в неё можно упереться, но живёт она там.
ent-MindustryRiftConveyor = { ent-ConveyorBelt }
    .desc = { ent-ConveyorBelt.desc }
    .suffix = Разлом Mindustry
ent-MindustryRiftWall = { ent-WallSolid }
    .desc = { ent-WallSolid.desc }
    .suffix = Разлом Mindustry
ent-MindustryDroneMirror = голограмма дрона Mindustry
    .desc = Проекция дрона игрока Mindustry. На самом деле его здесь нет.
