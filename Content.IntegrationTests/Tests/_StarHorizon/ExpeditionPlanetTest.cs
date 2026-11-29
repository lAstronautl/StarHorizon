using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.Server._Horizon.SpaceHazards;
using Content.Server.Salvage;
using Content.Server.Salvage.Expeditions;
using Content.Shared._Horizon.SpaceHazards;
using Content.Shared._NF.CCVar;
using Content.Shared._StarHorizon.Expedition;
using Content.Shared.CCVar;
using Content.Shared.Salvage.Expeditions;
using Content.Shared.Shuttles.Components;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.IntegrationTests.Tests._StarHorizon;

/// <summary>
/// Экспедиция планеты: одно задание, карта создаётся, когда к планете летит первый шаттл, идёт общее время для всех,
/// в конце шаттлы улетают сами, после закрытия планета получает новое задание.
/// </summary>
[TestFixture]
public sealed class ExpeditionPlanetTest
{
    [TestPrototypes]
    private const string Prototypes = @"
- type: entity
  id: ExpeditionTestPassenger
  components:
  - type: HumanoidAppearance
    species: Human
  - type: Eye
  - type: ContentEye
  - type: MobState
  - type: Physics
    bodyType: Dynamic
  - type: Fixtures
    fixtures:
      fix1:
        shape:
          !type:PhysShapeCircle
          radius: 0.35
        density: 50
        mask:
        - MobMask
        layer:
        - MobLayer
";

    private static readonly ResPath ShuttlePath = new("/Maps/_Horizon/Shuttles/Bus/expedition.yml");

    private static int CountExpeditionMaps(Robust.UnitTesting.RobustIntegrationTest.ServerIntegrationInstance server)
    {
        var count = 0;
        var query = server.EntMan.AllEntityQueryEnumerator<SalvageExpeditionComponent>();
        while (query.MoveNext(out _))
            count++;

        return count;
    }

    /// <summary>Длительность задания планеты (случайная у биомов вроде Анко, плюс редкие модификаторы времени).</summary>
    private static TimeSpan MissionDuration(Robust.UnitTesting.RobustIntegrationTest.ServerIntegrationInstance server,
        SalvageSystem salvage, Content.Shared.Salvage.Expeditions.SalvageMissionParams mission)
    {
        return salvage.GetMission(mission.MissionType,
            server.ProtoMan.Index<Content.Shared.Procedural.SalvageDifficultyPrototype>(mission.Difficulty), mission.Seed, mission.Biome).Duration;
    }

    /// <summary>Шаттл с консолью экспедиций в точке <paramref name="position"/>.</summary>
    private static (EntityUid Shuttle, EntityUid Console) SpawnShuttle(Robust.UnitTesting.RobustIntegrationTest.ServerIntegrationInstance server,
        MapId mapId, Vector2 position)
    {
        Assert.That(server.System<MapLoaderSystem>().TryLoadGrid(mapId, ShuttlePath, out var grid, offset: position), "шаттл загружен");
        var shuttle = grid!.Value.Owner;
        var console = server.EntMan.SpawnEntity("ComputerSalvageExpedition",
            new EntityCoordinates(shuttle, grid.Value.Comp.LocalAABB.Center));
        return (shuttle, console);
    }

    private static Box2 WorldBox(Robust.UnitTesting.RobustIntegrationTest.ServerIntegrationInstance server, EntityUid grid)
    {
        return server.System<SharedTransformSystem>().GetWorldMatrix(grid)
            .TransformBox(server.EntMan.GetComponent<MapGridComponent>(grid).LocalAABB);
    }

    private static void Fly(Robust.UnitTesting.RobustIntegrationTest.ServerIntegrationInstance server, EntityUid console, EntityUid planet)
    {
        server.EntMan.EventBus.RaiseLocalEvent(console, (object) new SalvageExpeditionFlyMessage(server.EntMan.GetNetEntity(planet)));
    }

    /// <summary>
    /// Шаттл у планеты нажимает «Лететь»: экспедиция создаётся, шаттл ждёт её и прыгает. Второй шаттл летит на ту же
    /// экспедицию и садится рядом, а не на первый. В конце оба улетают сами в космос у планеты, карта закрывается,
    /// у планеты новое задание.
    /// </summary>
    [Test]
    public async Task PlanetExpeditionLifecycle()
    {
        // Fatal: при удалении карты экспедиции движок может (в зависимости от случайного лута) залогировать
        // известную ошибку рекурсивного удаления частей тела трупов; к этой механике она не относится.
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { FailureLogLevel = LogLevel.Fatal });
        var server = pair.Server;
        server.CfgMan.SetCVar(CCVars.FTLArrivalTime, 1f);
        server.CfgMan.SetCVar(NFCCVars.SalvageExpeditionTravelTime, 2f);
        var map = await pair.CreateTestMap();
        var salvage = server.System<SalvageSystem>();
        var timing = server.Resolve<IGameTiming>();

        EntityUid planet = default, shuttle1 = default, console1 = default, shuttle2 = default, console2 = default, crew = default;
        await server.WaitPost(() =>
        {
            planet = server.EntMan.SpawnEntity("ExpeditionPlanet", new MapCoordinates(new Vector2(3000, 0), map.MapId));
            var planetComp = server.EntMan.GetComponent<ExpeditionPlanetComponent>(planet);
            server.System<ExpeditionPlanetSystem>().SetupPlanet(planet, planetComp, "Grasslands", 0.5f);
            salvage.EnsurePlanetMission((planet, planetComp))!.MissionType = Content.Shared.Salvage.SalvageMissionType.Destruction;

            (shuttle1, console1) = SpawnShuttle(server, map.MapId, new Vector2(3150, 0));
            (shuttle2, console2) = SpawnShuttle(server, map.MapId, new Vector2(3150, 80));
            var grid = server.EntMan.GetComponent<MapGridComponent>(shuttle1);
            crew = server.EntMan.SpawnEntity("ExpeditionTestPassenger", new EntityCoordinates(shuttle1, grid.LocalAABB.Center));
        });

        // 1. У планеты одно задание, статус Idle, карты экспедиции нет.
        var planetComp1 = server.EntMan.GetComponent<ExpeditionPlanetComponent>(planet);
        var infos = salvage.GetPlanetInfos();
        Assert.That(infos, Has.Count.EqualTo(1));
        Assert.That(infos[0].Status, Is.EqualTo(PlanetExpeditionStatus.Idle));
        Assert.That(planetComp1.ExpeditionMap, Is.Null);
        var baselineMaps = CountExpeditionMaps(server);
        var firstMission = planetComp1.Mission!;

        // Консоль у планеты видит её, шаттл готов.
        await server.WaitAssertion(() =>
        {
            var state = salvage.BuildConsoleState(console1);
            Assert.That(state.NearPlanet, Is.EqualTo(server.EntMan.GetNetEntity(planet)));
            Assert.That(state.ShuttleReady);
        });

        // 2. «Лететь»: экспедиция создаётся, шаттл ждёт её и прыгает.
        await server.WaitPost(() => Fly(server, console1, planet));
        await pair.RunSeconds(0.3f);
        Assert.That(planetComp1.ExpeditionMap, Is.Not.Null, "экспедиция запущена");

        for (var i = 0; i < 120 && planetComp1.Status != PlanetExpeditionStatus.Active; i++)
            await pair.RunSeconds(1f);
        Assert.That(planetComp1.Status, Is.EqualTo(PlanetExpeditionStatus.Active), "экспедиция создана и идёт");
        var expeditionMap = planetComp1.ExpeditionMap!.Value;
        Assert.That(CountExpeditionMaps(server), Is.EqualTo(baselineMaps + 1));

        var duration = MissionDuration(server, salvage, planetComp1.Mission!);
        Assert.That(planetComp1.EndTime - timing.CurTime, Is.GreaterThan(duration - TimeSpan.FromMinutes(5)).And.LessThanOrEqualTo(duration),
            "идёт обычное время экспедиции");

        for (var i = 0; i < 60 && !server.EntMan.HasComponent<ExpeditionShuttleComponent>(shuttle1); i++)
            await pair.RunSeconds(1f);
        Assert.That(server.EntMan.GetComponent<TransformComponent>(shuttle1).MapUid, Is.EqualTo(expeditionMap), "шаттл прилетел на экспедицию");
        Assert.That(server.EntMan.GetComponent<ExpeditionShuttleComponent>(shuttle1).Crew, Does.Contain(crew), "экипаж запомнен");
        Assert.That(server.EntMan.GetComponent<TransformComponent>(crew).MapUid, Is.EqualTo(expeditionMap));

        // 3. Второй шаттл на ту же экспедицию: новая карта не создаётся, садится рядом, а не на первый.
        await server.WaitPost(() => Fly(server, console2, planet));
        for (var i = 0; i < 60 && !server.EntMan.HasComponent<ExpeditionShuttleComponent>(shuttle2); i++)
            await pair.RunSeconds(1f);
        Assert.That(server.EntMan.GetComponent<TransformComponent>(shuttle2).MapUid, Is.EqualTo(expeditionMap), "второй прилетел туда же");
        Assert.That(CountExpeditionMaps(server), Is.EqualTo(baselineMaps + 1), "вторая карта не создана");
        await server.WaitAssertion(() =>
            Assert.That(WorldBox(server, shuttle1).Intersects(WorldBox(server, shuttle2)), Is.False, "шаттлы не друг на друге"));

        // После прилёта у шаттлов перезарядка прыжка.
        for (var i = 0; i < 30 && (server.EntMan.HasComponent<FTLComponent>(shuttle1) || server.EntMan.HasComponent<FTLComponent>(shuttle2)); i++)
            await pair.RunSeconds(1f);

        // 4. Экипаж первого вышел погулять: первый шаттл с консоли без него не улетает, второй (без экипажа) может.
        await server.WaitAssertion(() =>
        {
            var shuttles = server.System<Content.Server.Shuttles.Systems.ShuttleSystem>();
            server.System<SharedTransformSystem>().SetCoordinates(crew, new EntityCoordinates(expeditionMap,
                server.EntMan.GetComponent<SalvageExpeditionComponent>(expeditionMap).DungeonLocation));
            Assert.That(shuttles.CanFTL(shuttle1, out _), Is.False, "свой экипаж не на борту");
            Assert.That(shuttles.CanFTL(shuttle2, out _), "чужой экипаж не ждём");

            var grid = server.EntMan.GetComponent<MapGridComponent>(shuttle1);
            server.System<SharedTransformSystem>().SetCoordinates(crew, new EntityCoordinates(shuttle1, grid.LocalAABB.Center));
        });

        // 5. Эвакуация за 3 минуты до конца, в конце оба шаттла улетают сами в космос у планеты.
        await server.WaitPost(() => server.EntMan.GetComponent<SalvageExpeditionComponent>(expeditionMap).EndTime = timing.CurTime + TimeSpan.FromSeconds(10));
        await pair.RunSeconds(1.5f);
        Assert.That(server.EntMan.GetComponent<ExpeditionExtractionStateComponent>(expeditionMap).Active, "эвакуация объявлена");

        var planetMap = server.EntMan.GetComponent<TransformComponent>(planet).MapUid!.Value;
        for (var i = 0; i < 40 && (server.EntMan.GetComponent<TransformComponent>(shuttle1).MapUid != planetMap
                                   || server.EntMan.GetComponent<TransformComponent>(shuttle2).MapUid != planetMap); i++)
        {
            await pair.RunSeconds(1f);
        }

        Assert.That(server.EntMan.GetComponent<TransformComponent>(shuttle1).MapUid, Is.EqualTo(planetMap), "первый вернулся к планете");
        Assert.That(server.EntMan.GetComponent<TransformComponent>(shuttle2).MapUid, Is.EqualTo(planetMap), "второй вернулся к планете");
        Assert.That(server.EntMan.GetComponent<TransformComponent>(crew).MapUid, Is.EqualTo(planetMap), "экипаж вернулся с шаттлом");
        Assert.That(server.EntMan.HasComponent<ExpeditionShuttleComponent>(shuttle1), Is.False, "с экспедиции улетел");
        Assert.That((server.System<SharedTransformSystem>().GetWorldPosition(shuttle1) - new Vector2(3000, 0)).Length(),
            Is.LessThan(planetComp1.Range), "у планеты");

        // 6. Экспедиция закрылась: карты нет, у планеты НОВОЕ задание.
        for (var i = 0; i < 10 && planetComp1.Status != PlanetExpeditionStatus.Idle; i++)
            await pair.RunSeconds(1f);
        Assert.That(planetComp1.Status, Is.EqualTo(PlanetExpeditionStatus.Idle), "экспедиция закрыта");
        Assert.That(planetComp1.ExpeditionMap, Is.Null);
        Assert.That(CountExpeditionMaps(server), Is.EqualTo(baselineMaps));
        Assert.That(planetComp1.Mission, Is.Not.Null.And.Not.EqualTo(firstMission), "после закрытия брошено новое задание");

        await pair.CleanReturnAsync();
    }

    /// <summary>Таймер планеты идёт всегда: без карты задание само меняется по его концу; в последние 5 минут не летаем.</summary>
    [Test]
    public async Task PlanetTimerRunsAlways()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { FailureLogLevel = LogLevel.Fatal });
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var salvage = server.System<SalvageSystem>();
        var timing = server.Resolve<IGameTiming>();

        EntityUid planet = default, console = default;
        await server.WaitPost(() =>
        {
            planet = server.EntMan.SpawnEntity("ExpeditionPlanet", new MapCoordinates(new Vector2(3000, 0), map.MapId));
            var planetComp = server.EntMan.GetComponent<ExpeditionPlanetComponent>(planet);
            server.System<ExpeditionPlanetSystem>().SetupPlanet(planet, planetComp, "Grasslands", 0.5f);
            (_, console) = SpawnShuttle(server, map.MapId, new Vector2(3150, 0));
        });
        await pair.RunSeconds(1f);

        var baselineMaps = CountExpeditionMaps(server); // карты от предыдущих тестов пула не считаем
        var comp = server.EntMan.GetComponent<ExpeditionPlanetComponent>(planet);
        var duration = MissionDuration(server, salvage, comp.Mission!);
        Assert.That(salvage.GetPlanetInfos(), Has.Count.EqualTo(1));
        Assert.That(comp.EndTime - timing.CurTime, Is.GreaterThan(duration - TimeSpan.FromMinutes(1)),
            "таймер идёт у задания без карты");

        // Меньше 5 минут: лететь поздно, экспедиция не создаётся.
        await server.WaitPost(() =>
        {
            comp.EndTime = timing.CurTime + TimeSpan.FromMinutes(4);
            Fly(server, console, planet);
        });
        await pair.RunSeconds(0.3f);
        Assert.That(comp.Status, Is.EqualTo(PlanetExpeditionStatus.Idle), "в последние 5 минут не летаем");
        Assert.That(comp.ExpeditionMap, Is.Null);

        // Таймер кончился, карты нет: задание сменилось, время уже идёт.
        var first = comp.Mission!;
        await server.WaitPost(() => comp.EndTime = timing.CurTime - TimeSpan.FromSeconds(1));
        await pair.RunSeconds(1f);
        Assert.That(comp.Mission, Is.Not.EqualTo(first), "задание сменилось");
        var newDuration = MissionDuration(server, salvage, comp.Mission!);
        Assert.That(comp.EndTime - timing.CurTime, Is.GreaterThan(newDuration - TimeSpan.FromMinutes(1)), "у нового задания время уже идёт");
        Assert.That(comp.Status, Is.EqualTo(PlanetExpeditionStatus.Idle));
        Assert.That(CountExpeditionMaps(server), Is.EqualTo(baselineMaps));

        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// У биома Анко длительность случайная (20-50 минут по биому), у остальных 30 минут; редкие модификаторы времени
    /// (-5 и +10 минут) выпадают по сиду и показываются в списке модификаторов.
    /// </summary>
    [Test]
    public async Task RandomDurationAndRareTimeMods()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { FailureLogLevel = LogLevel.Fatal });
        var server = pair.Server;
        var salvage = server.System<SalvageSystem>();
        var cvar = TimeSpan.FromSeconds(server.CfgMan.GetCVar(CCVars.SalvageExpeditionDuration));
        var inferno = server.ProtoMan.Index<Content.Shared.Procedural.SalvageDifficultyPrototype>("Inferno");
        var moderate = server.ProtoMan.Index<Content.Shared.Procedural.SalvageDifficultyPrototype>("NFModerate");
        var anco = new List<TimeSpan>();
        var shortCount = 0;
        var longCount = 0;
        const int samples = 1500;

        await server.WaitPost(() =>
        {
            for (var seed = 1; seed <= samples; seed++)
            {
                var a = salvage.GetMission(Content.Shared.Salvage.SalvageMissionType.Combined, inferno, seed, "ArdoniumWastes");
                anco.Add(a.Duration);

                var m = salvage.GetMission(Content.Shared.Salvage.SalvageMissionType.Destruction, moderate, seed, "Grasslands");
                if (m.Duration == cvar - TimeSpan.FromMinutes(5))
                    shortCount++;
                else if (m.Duration == cvar + TimeSpan.FromMinutes(10))
                    longCount++;
                else
                    Assert.That(m.Duration, Is.EqualTo(cvar), "без модификатора времени: стандартные 30 минут");
            }
        });

        // Анко: случайное время 20-50 минут по биому (плюс возможный сдвиг модификатором).
        Assert.That(anco.Distinct().Count(), Is.GreaterThan(50), "время у Анко случайное");
        Assert.That(anco.Min(), Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(1200) - TimeSpan.FromMinutes(5)));
        Assert.That(anco.Max(), Is.LessThanOrEqualTo(TimeSpan.FromSeconds(3000) + TimeSpan.FromMinutes(10)));

        // Модификаторы редкие: примерно 7% каждого.
        Assert.That(shortCount, Is.InRange(samples * 0.03, samples * 0.12), $"-5 минут: {shortCount} из {samples}");
        Assert.That(longCount, Is.InRange(samples * 0.03, samples * 0.12), $"+10 минут: {longCount} из {samples}");

        await pair.CleanReturnAsync();
    }
}
