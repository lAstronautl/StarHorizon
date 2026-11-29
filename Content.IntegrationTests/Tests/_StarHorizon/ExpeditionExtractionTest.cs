using System.Numerics;
using Content.Server._Horizon.SpaceHazards;
using Content.Server._StarHorizon.Expedition;
using Content.Server.Salvage;
using Content.Server.Salvage.Expeditions;
using Content.Shared._Horizon.SpaceHazards;
using Content.Shared.CCVar;
using Content.Shared.Salvage.Expeditions;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._StarHorizon;

/// <summary>
/// Эвакуация с экспедиции: команда expeditionskip мотает время, за 3 минуты до конца объявляется возвращение на
/// шаттлы (сами шаттлы улетают в конце, это проверяет <see cref="ExpeditionPlanetTest"/>).
/// </summary>
[TestFixture]
public sealed class ExpeditionExtractionTest
{
    [TestPrototypes]
    private const string Prototypes = @"
- type: entity
  id: ExtractionTestPassenger
  components:
  - type: HumanoidAppearance
    species: Human
  - type: BankAccount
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

    [Test]
    public async Task ExtractionFlow()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { FailureLogLevel = LogLevel.Fatal });
        var server = pair.Server;
        server.CfgMan.SetCVar(CCVars.FTLArrivalTime, 1f);
        var map = await pair.CreateTestMap();
        var salvage = server.System<SalvageSystem>();
        var xform = server.System<SharedTransformSystem>();
        var timing = server.Resolve<IGameTiming>();

        EntityUid planet = default;
        await server.WaitPost(() =>
        {
            planet = server.EntMan.SpawnEntity("ExpeditionPlanet", new MapCoordinates(new Vector2(3000, 0), map.MapId));
            var planetComp = server.EntMan.GetComponent<ExpeditionPlanetComponent>(planet);
            server.System<ExpeditionPlanetSystem>().SetupPlanet(planet, planetComp, "Grasslands", 0.5f);
            salvage.EnsurePlanetMission((planet, planetComp))!.MissionType = Content.Shared.Salvage.SalvageMissionType.Destruction;
            salvage.StartPlanetExpedition((planet, planetComp));
        });

        var planetComp1 = server.EntMan.GetComponent<ExpeditionPlanetComponent>(planet);
        for (var i = 0; i < 60 && planetComp1.Status != PlanetExpeditionStatus.Active; i++)
            await pair.RunSeconds(2f);
        Assert.That(planetComp1.Status, Is.EqualTo(PlanetExpeditionStatus.Active));
        var expeditionMap = planetComp1.ExpeditionMap!.Value;

        // Консольная команда мотает время экспедиции до 5 минут (и у карты, и у планеты).
        await server.WaitPost(() => server.ConsoleHost.ExecuteCommand($"expeditionskip 5 {server.EntMan.GetNetEntity(expeditionMap)}"));
        var skipped = server.EntMan.GetComponent<SalvageExpeditionComponent>(expeditionMap).EndTime - timing.CurTime;
        Assert.That(skipped, Is.GreaterThan(TimeSpan.FromMinutes(4.9)).And.LessThanOrEqualTo(TimeSpan.FromMinutes(5)), "до конца 5 минут");
        Assert.That(planetComp1.EndTime, Is.EqualTo(server.EntMan.GetComponent<SalvageExpeditionComponent>(expeditionMap).EndTime), "у планеты тоже");

        // +N прибавляет и -N убавляет минуты от текущего остатка.
        await server.WaitPost(() => server.ConsoleHost.ExecuteCommand($"expeditionskip +2 {server.EntMan.GetNetEntity(expeditionMap)}"));
        Assert.That(server.EntMan.GetComponent<SalvageExpeditionComponent>(expeditionMap).EndTime - timing.CurTime,
            Is.GreaterThan(TimeSpan.FromMinutes(6.9)).And.LessThanOrEqualTo(TimeSpan.FromMinutes(7)), "5 + 2 минуты");
        await server.WaitPost(() => server.ConsoleHost.ExecuteCommand($"expeditionskip -3 {server.EntMan.GetNetEntity(expeditionMap)}"));
        Assert.That(server.EntMan.GetComponent<SalvageExpeditionComponent>(expeditionMap).EndTime - timing.CurTime,
            Is.GreaterThan(TimeSpan.FromMinutes(3.9)).And.LessThanOrEqualTo(TimeSpan.FromMinutes(4)), "7 - 3 минуты");
        Assert.That(planetComp1.EndTime, Is.EqualTo(server.EntMan.GetComponent<SalvageExpeditionComponent>(expeditionMap).EndTime), "у планеты тоже");

        void SetRemaining(TimeSpan remaining) =>
            server.EntMan.GetComponent<SalvageExpeditionComponent>(expeditionMap).EndTime = timing.CurTime + remaining;

        // До трёх минут эвакуации нет.
        await pair.RunSeconds(1.5f);
        var extraction = server.EntMan.GetComponent<ExpeditionExtractionComponent>(expeditionMap);
        Assert.That(extraction.Called, Is.False);
        Assert.That(extraction.Shuttle, Is.Null, "эвакуационный шаттл больше не прилетает");

        // За 3 минуты: эвакуация объявлена, играет её музыка, компас ведёт к шаттлу.
        await server.WaitPost(() => SetRemaining(TimeSpan.FromMinutes(2.9)));
        await pair.RunSeconds(1.5f);
        Assert.That(extraction.Called);
        Assert.That(server.EntMan.GetComponent<Content.Shared._StarHorizon.Expedition.ExpeditionExtractionStateComponent>(expeditionMap).Active);
        Assert.That(extraction.Shuttle, Is.Null, "шаттл не присылают: улетают на своих");
        Assert.That(server.EntMan.GetComponent<Content.Shared._StarHorizon.Expedition.ExpeditionHudComponent>(expeditionMap).CompassKind,
            Is.EqualTo(Content.Shared._StarHorizon.Expedition.ExpeditionCompassTarget.Shuttle));

        // Карта закрывается.
        await server.WaitPost(() => SetRemaining(TimeSpan.FromSeconds(-1)));
        await pair.RunSeconds(1.5f);
        Assert.That(planetComp1.Status, Is.EqualTo(PlanetExpeditionStatus.Idle));

        await pair.CleanReturnAsync();
    }
}
