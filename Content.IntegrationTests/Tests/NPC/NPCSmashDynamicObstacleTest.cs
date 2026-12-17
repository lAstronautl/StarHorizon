using System.Linq;
using System.Numerics;
using Content.Server.Atmos.Components;
using Content.Server.Body.Components;
using Content.Server.NPC;
using Content.Server.NPC.HTN;
using Content.Server.NPC.Systems;
using Content.Shared._Horizon.CCVar;
using Content.Shared.Climbing.Components;
using Content.Shared.Damage;
using Content.Shared.Damage.Prototypes;
using Content.Shared.NPC.Systems;
using Content.Shared.Verbs;
using Content.Shared.Weapons.Melee;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests.NPC;

/// <summary>
/// Horizon: hostile NPCs must get through dynamic (unanchored) obstacles such as lockers, crates or unanchored girders
/// (by climbing over or smashing them) when those are the only way to their target. Otherwise a player can
/// barricade himself and be completely safe from mobs.
/// </summary>
[TestFixture]
public sealed class NPCSmashDynamicObstacleTest
{
    private const int MaxSeconds = 90;

    /// <summary>
    /// Mob with NavClimb and its normal damage climbs over the barricade.
    /// </summary>
    [TestCase("LockerSteel", false)]
    [TestCase("ClosetEmergency", false)]
    [TestCase("CrateGenericSteel", false)]
    [TestCase("Girder", true)]
    public async Task HostileClimbsOverBarricade(string obstacleProto, bool unanchor)
    {
        await RunBarricade(obstacleProto, unanchor, canClimb: true);
    }

    /// <summary>
    /// Mob that can't climb has to smash its way through instead.
    /// </summary>
    [TestCase("LockerSteel")]
    [TestCase("ClosetEmergency")]
    public async Task HostileSmashesBarricade(string obstacleProto)
    {
        await RunBarricade(obstacleProto, unanchor: false, canClimb: false);
    }

    /// <summary>
    /// Lockers and crates are climbable for players too.
    /// </summary>
    [Test]
    public async Task PlayersCanClimbLockers()
    {
        var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var map = await pair.CreateTestMap();

        await server.WaitAssertion(() =>
        {
            var user = entMan.SpawnEntity("MobHuman", map.GridCoords);
            var climbText = server.ResolveDependency<Robust.Shared.Localization.ILocalizationManager>().GetString("comp-climbable-verb-climb");

            foreach (var proto in new[] { "LockerSteel", "CrateGenericSteel" })
            {
                var obstacle = entMan.SpawnEntity(proto, map.GridCoords.Offset(new Vector2(0.5f, 0f)));
                Assert.That(entMan.HasComponent<ClimbableComponent>(obstacle), Is.True, proto);

                var verbs = entMan.System<SharedVerbSystem>().GetLocalVerbs(obstacle, user, typeof(AlternativeVerb));
                Assert.That(verbs.Any(v => v.Text == climbText), Is.True, $"Players can't climb {proto}");
                entMan.DeleteEntity(obstacle);
            }
        });

        await pair.CleanReturnAsync();
    }

    private static async Task RunBarricade(string obstacleProto, bool unanchor, bool canClimb)
    {
        var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;

        // There are no players on the test server, so NPCs would be put to sleep by the distance pause.
        await server.WaitPost(() => server.CfgMan.SetCVar(HorizonCCVars.NpcPauseWhenNoPlayersInRange, false));

        var map = await pair.CreateTestMap();

        EntityUid obstacle = default;
        EntityUid npc = default;
        EntityUid target = default;

        await server.WaitPost(() =>
        {
            var mapSys = entMan.System<SharedMapSystem>();
            var grid = map.Grid;
            var tile = map.Tile.Tile;

            for (var x = -4; x <= 10; x++)
            {
                for (var y = -4; y <= 4; y++)
                {
                    mapSys.SetTile(grid.Owner, grid.Comp, new Vector2i(x, y), tile);
                }
            }

            EntityCoordinates Coords(int x, int y) => new(grid.Owner, new Vector2(x + 0.5f, y + 0.5f));

            // Target is boxed in by walls, the only way in is through the obstacle. There's a free tile between
            // the target and the obstacle so the NPC can't just hit the target over a low obstacle (girder).
            //   W W W W
            //   W T . O . . . . X
            //   W W W W
            foreach (var (x, y) in new[] { (-1, -1), (0, -1), (1, -1), (2, -1), (-1, 0), (-1, 1), (0, 1), (1, 1), (2, 1) })
            {
                entMan.SpawnEntity("WallSolid", Coords(x, y));
            }

            target = entMan.SpawnEntity("MobHuman", Coords(0, 0));
            var factions = entMan.System<NpcFactionSystem>();
            factions.ClearFactions(target);
            factions.AddFaction(target, "NanoTrasen");
            // The test map is a vacuum: keep the target alive.
            entMan.RemoveComponent<BarotraumaComponent>(target);
            entMan.RemoveComponent<RespiratorComponent>(target);

            obstacle = entMan.SpawnEntity(obstacleProto, Coords(2, 0));

            if (unanchor)
                entMan.System<SharedTransformSystem>().Unanchor(obstacle);

            Assert.That(entMan.GetComponent<TransformComponent>(obstacle).Anchored, Is.False,
                "Test expects the obstacle to be a dynamic (unanchored) entity");

            npc = entMan.SpawnEntity("MobXeno", Coords(7, 0));

            if (!canClimb)
            {
                entMan.GetComponent<HTNComponent>(npc).Blackboard.SetValue(NPCBlackboard.NavClimb, false);

                // This case is about the AI, not balance: make sure each hit actually gets through the
                // locker's flat damage reduction (StructuralMetallic eats 10 of each brute type per hit).
                entMan.GetComponent<MeleeWeaponComponent>(npc).Damage =
                    new DamageSpecifier(server.ProtoMan.Index<DamageTypePrototype>("Blunt"), 40);
            }

            entMan.System<NPCSystem>().WakeNPC(npc);
        });

        var damageable = entMan.GetComponent<DamageableComponent>(target);
        var smashed = false;
        var hit = false;

        for (var i = 0; i < MaxSeconds && !smashed && !hit; i++)
        {
            await server.WaitRunTicks(30);
            smashed = entMan.Deleted(obstacle);
            hit = damageable.Damage.DamageDict.TryGetValue("Blunt", out var blunt) && blunt > 0;
        }

        await server.WaitAssertion(() =>
        {
            var npcPos = entMan.GetComponent<TransformComponent>(npc).Coordinates.Position;

            if (canClimb)
            {
                Assert.That(hit, Is.True,
                    $"Hostile NPC did not get over the {obstacleProto} barricade in {MaxSeconds}s (npc at {npcPos})");
                Assert.That(smashed, Is.False, $"NPC was expected to climb over the {obstacleProto}, not smash it");
            }
            else
            {
                Assert.That(smashed, Is.True,
                    $"Hostile NPC did not smash the {obstacleProto} barricade in {MaxSeconds}s (npc at {npcPos})");
            }
        });

        await server.WaitPost(() => server.CfgMan.SetCVar(HorizonCCVars.NpcPauseWhenNoPlayersInRange, true));
        await pair.CleanReturnAsync();
    }
}
