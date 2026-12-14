using System.Collections.Generic;
using System.Numerics;
using Content.Shared.Procedural;
using Content.Server.Salvage;
using Content.Shared.Salvage.Expeditions;
using Content.Shared.Salvage.Expeditions.Modifiers;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._Horizon;

/// <summary>
/// Open-space expeditions: a single offer that can be taken anywhere, and shuttles coming back near the point the
/// expedition was started from.
/// </summary>
[TestFixture]
public sealed class SpaceExpeditionTests
{
    [Test]
    public async Task SingleSpaceOfferIsStable()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true, FailureLogLevel = LogLevel.Error });
        var server = pair.Server;
        var salvage = server.System<SalvageSystem>();
        var protos = server.ResolveDependency<IPrototypeManager>();

        await server.WaitAssertion(() =>
        {
            Assert.That(protos.HasIndex<SalvageBiomeModPrototype>(SalvageSystem.SpaceBiome));

            var first = salvage.GetSpaceMission();
            var second = salvage.GetSpaceMission();
            Assert.That(first, Is.Not.Null);
            Assert.Multiple(() =>
            {
                // One offer, the same for every console until the pool re-rolls.
                Assert.That(second, Is.SameAs(first));
                Assert.That(first!.Biome, Is.EqualTo(SalvageSystem.SpaceBiome.Id));
                Assert.That(first.Index, Is.Not.Zero);
                Assert.That(protos.HasIndex<SalvageDifficultyPrototype>(first.Difficulty));
            });

            // The mission built from it is an open-space one.
            var mission = salvage.GetMission(first!.MissionType, protos.Index<SalvageDifficultyPrototype>(first.Difficulty), first.Seed, first.Biome);
            Assert.That(mission.Biome, Is.EqualTo(SalvageSystem.SpaceBiome.Id));
            Assert.That(protos.Index<SalvageBiomeModPrototype>(mission.Biome).BiomePrototype, Is.Null);
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ReturnsNearStartPoint()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true, FailureLogLevel = LogLevel.Error });
        var server = pair.Server;
        var entMan = server.EntMan;
        var salvage = server.System<SalvageSystem>();
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var mapMan = server.ResolveDependency<IMapManager>();

        await server.WaitAssertion(() =>
        {
            var map = mapSys.CreateMap(out var mapId);
            var start = new Vector2(4000f, -2500f);

            // Some grids right around the start point: the return spot has to keep clear of them.
            var blockers = new List<EntityUid>();
            for (var i = 0; i < 4; i++)
            {
                var grid = mapMan.CreateGridEntity(mapId);
                mapSys.SetTile(grid, Vector2i.Zero, new Tile(1));
                xformSys.SetWorldPosition(grid.Owner, start + new Vector2(i * 30f - 45f, 10f));
                blockers.Add(grid.Owner);
            }

            var station = entMan.SpawnEntity(null, MapCoordinates.Nullspace);
            var data = entMan.AddComponent<SalvageExpeditionDataComponent>(station);
            data.ReturnMap = map;
            data.ReturnPosition = start;

            for (var attempt = 0; attempt < 20; attempt++)
            {
                Assert.That(salvage.TryGetReturnLocation(station, out var returnMap, out var location));
                Assert.That(returnMap, Is.EqualTo(map));

                var distance = Vector2.Distance(location, start);
                Assert.That(distance, Is.GreaterThanOrEqualTo(SalvageSystem.ReturnMinRange - 0.01f));
                Assert.That(distance, Is.LessThanOrEqualTo(SalvageSystem.ReturnMaxRange * 4f), "came back too far from the start point");

                foreach (var blocker in blockers)
                {
                    Assert.That(Vector2.Distance(xformSys.GetWorldPosition(blocker), location),
                        Is.GreaterThanOrEqualTo(SalvageSystem.ReturnClearance), "came back on top of another grid");
                }
            }

            // The start map is gone: never send the shuttle there, fall back to the sector map (if the round has one).
            entMan.DeleteEntity(map);
            if (salvage.TryGetReturnLocation(station, out var fallbackMap, out _))
            {
                Assert.That(fallbackMap, Is.Not.EqualTo(map));
                Assert.That(entMan.HasComponent<MapComponent>(fallbackMap));
            }

            entMan.DeleteEntity(station);
        });

        await pair.CleanReturnAsync();
    }
}
