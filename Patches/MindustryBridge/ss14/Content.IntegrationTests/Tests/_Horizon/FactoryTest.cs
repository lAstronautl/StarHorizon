#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.Shared._Horizon.CCVar;
using Content.Shared.Conveyor;
using Content.Shared.Damage;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Systems;
using Content.Server.Gravity;
using Content.Shared.Gravity;
using Content.Shared.Mining.Components;
using Content.Shared.Power.EntitySystems;
using Content.Shared.Stacks;
using Content.Shared.Storage;
using Content.Shared.Storage.EntitySystems;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._Horizon;

/// <summary>
/// Runs small Horizon factory lines on a real server: every machine faces south (rotation zero)
/// and outputs onto the tile below it.
/// </summary>
[TestFixture]
public sealed class FactoryTest
{
    [TestPrototypes]
    private const string Prototypes = @"
- type: entity
  id: FactoryTestUnloaderGlass
  parent: FactoryUnloader
  components:
  - type: FactoryUnloader
    filter: Glass

- type: entity
  id: FactoryTestPressCables
  parent: FactoryPress
  components:
  - type: FactoryCrafter
    selectedRecipe: 1
    recipes:
    - inputs: { Steel: 1 }
      output: PartRodMetal1
      amount: 2
      time: 1
    - inputs: { Steel: 1, Glass: 1 }
      output: CableApcStack1
      amount: 5
      time: 2
";

    private static readonly Vector2i[] Tiles =
    [
        new(0, 0), new(0, 1), new(0, -1), new(0, -2), new(0, -3), new(1, 0), new(-1, 0), new(1, 1), new(-1, 1), new(2, 0), new(1, -1), new(-1, -1),
    ];

    internal static async Task<(EntityUid Grid, MapGridComponent GridComp)> MakeFloor(Pair.TestPair pair)
    {
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        await server.WaitPost(() =>
        {
            var mapSys = server.System<SharedMapSystem>();
            var tile = map.Tile.Tile;
            foreach (var pos in Tiles)
                mapSys.SetTile(map.Grid.Owner, map.Grid.Comp, pos, tile);

            // Conveyors don't move anything in zero gravity.
            var gravity = server.EntMan.EnsureComponent<GravityComponent>(map.Grid.Owner);
            server.System<GravitySystem>().EnableGravity(map.Grid.Owner, gravity);
        });
        return (map.Grid.Owner, map.Grid.Comp);
    }

    internal static EntityCoordinates At(EntityUid grid, int x, int y) => new(grid, x + 0.5f, y + 0.5f);

    internal static EntityUid SpawnMachine(IEntityManager entMan, string proto, EntityCoordinates coords)
    {
        var uid = entMan.SpawnEntity(proto, coords);
        entMan.System<SharedPowerReceiverSystem>().SetNeedsPower(uid, false);
        return uid;
    }

    /// <summary>
    /// Total units (stack counts) of a stack type lying loose on a tile.
    /// </summary>
    internal static int CountOnTile(IEntityManager entMan, EntityUid grid, int x, int y, string stackType)
    {
        var lookup = entMan.System<EntityLookupSystem>();
        var xformSys = entMan.System<SharedTransformSystem>();
        var map = xformSys.ToMapCoordinates(At(grid, x, y));
        var total = 0;
        foreach (var ent in lookup.GetEntitiesIntersecting(map.MapId, Box2.CenteredAround(map.Position, new Vector2(0.8f))))
        {
            if (entMan.TryGetComponent(ent, out StackComponent? stack) && stack.StackTypeId == stackType
                && !entMan.System<SharedContainerSystem>().IsEntityInContainer(ent))
                total += stack.Count;
        }

        return total;
    }

    internal static int Ticks(Pair.TestPair pair, float seconds)
    {
        return (int) (seconds * pair.Server.ResolveDependency<IGameTiming>().TickRate);
    }

    [Test]
    public async Task SmelterTurnsOreIntoSheets()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        await server.WaitPost(() =>
        {
            SpawnMachine(entMan, "FactorySmelter", At(grid, 0, 0));
            // Ore "delivered" onto the smelter's tile, as a conveyor would.
            var ore = entMan.SpawnEntity("SteelOre1", At(grid, 0, 0));
            entMan.System<SharedStackSystem>().SetCount(ore, 3);
        });

        // 3 crafts * 1.5 s plus intake and a margin.
        await pair.RunTicksSync(Ticks(pair, 6.5f));

        await server.WaitAssertion(() =>
        {
            Assert.That(CountOnTile(entMan, grid, 0, -1, "Steel"), Is.EqualTo(3), "Smelter output tile should hold 3 steel");
            Assert.That(CountOnTile(entMan, grid, 0, 0, "SteelOre"), Is.EqualTo(0), "All ore should have been taken in");
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task AlloyFurnaceNeedsBothInputs()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        await server.WaitPost(() =>
        {
            SpawnMachine(entMan, "FactoryAlloyFurnace", At(grid, 0, 0));
            var steel = entMan.SpawnEntity("SheetSteel1", At(grid, 0, 0));
            entMan.System<SharedStackSystem>().SetCount(steel, 2);
        });

        await pair.RunTicksSync(Ticks(pair, 4f));
        await server.WaitAssertion(() =>
            Assert.That(CountOnTile(entMan, grid, 0, -1, "Plasteel"), Is.EqualTo(0), "No plasteel without plasma"));

        await server.WaitPost(() => entMan.SpawnEntity("SheetPlasma1", At(grid, 0, 0)));
        await pair.RunTicksSync(Ticks(pair, 4f));

        await server.WaitAssertion(() =>
            Assert.That(CountOnTile(entMan, grid, 0, -1, "Plasteel"), Is.EqualTo(1), "One plasma should make one plasteel"));

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task UnloaderEmptiesCrateBehindIt()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        await server.WaitPost(() =>
        {
            var crate = entMan.SpawnEntity("CrateGenericSteel", At(grid, 0, 1));
            var glass = entMan.SpawnEntity("SheetGlass1", At(grid, 5, 5));
            entMan.System<SharedStackSystem>().SetCount(glass, 4);
            var contents = entMan.System<SharedContainerSystem>().GetContainer(crate, "entity_storage");
            Assert.That(entMan.System<SharedContainerSystem>().Insert(glass, contents));
            SpawnMachine(entMan, "FactoryUnloader", At(grid, 0, 0));
        });

        await pair.RunTicksSync(Ticks(pair, 2.5f));

        await server.WaitAssertion(() =>
            Assert.That(CountOnTile(entMan, grid, 0, -1, "Glass"), Is.EqualTo(4), "Glass should be unloaded in front of the unloader"));

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task DrillMinesAdjacentVeins()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        await server.WaitPost(() =>
        {
            foreach (var (x, y) in new[] { (-1, 0), (1, 0), (0, 1) })
            {
                var rock = entMan.SpawnEntity("AsteroidRock", At(grid, x, y));
                entMan.EnsureComponent<OreVeinComponent>(rock).CurrentOre = "OreSteel";
            }

            SpawnMachine(entMan, "FactoryDrill", At(grid, 0, 0));
        });

        // 3 veins: 8 s / 3 = 2.67 s per ore.
        await pair.RunTicksSync(Ticks(pair, 7f));

        await server.WaitAssertion(() =>
        {
            Assert.That(CountOnTile(entMan, grid, 0, -1, "SteelOre"), Is.EqualTo(2), "Drill should have mined two iron ore");
            Assert.That(entMan.EntityQuery<OreVeinComponent>().Count(), Is.EqualTo(3), "Rocks are not destroyed");
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task CollectorStoresDeliveredItems()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        EntityUid collector = default;
        await server.WaitPost(() =>
        {
            collector = SpawnMachine(entMan, "FactoryCollector", At(grid, 0, 0));
            entMan.SpawnEntity("SheetSteel1", At(grid, 0, 0));
        });

        await pair.RunTicksSync(Ticks(pair, 1f));

        await server.WaitAssertion(() =>
        {
            var storage = entMan.GetComponent<StorageComponent>(collector);
            Assert.That(storage.Container.ContainedEntities, Has.Count.EqualTo(1));
        });

        await pair.CleanReturnAsync();
    }
    /// <summary>
    /// A whole line through a real conveyor belt:
    /// crate (0,1) → unloader (0,0) → conveyor (0,-1) → smelter (0,-2) → collector (0,-3).
    /// </summary>
    [Test]
    public async Task OreFromCrateEndsUpAsSheetsInCollector()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        EntityUid collector = default;
        await server.WaitPost(() =>
        {
            var containers = entMan.System<SharedContainerSystem>();
            var crate = entMan.SpawnEntity("CrateGenericSteel", At(grid, 0, 1));
            var ore = entMan.SpawnEntity("SteelOre1", At(grid, 5, 5));
            entMan.System<SharedStackSystem>().SetCount(ore, 3);
            Assert.That(containers.Insert(ore, containers.GetContainer(crate, "entity_storage")));

            SpawnMachine(entMan, "FactoryUnloader", At(grid, 0, 0));

            var belt = SpawnMachine(entMan, "ConveyorBelt", At(grid, 0, -1));
            var conveyor = entMan.GetComponent<ConveyorComponent>(belt);
            conveyor.State = ConveyorState.Forward;
            conveyor.Powered = true;
            entMan.Dirty(belt, conveyor);

            SpawnMachine(entMan, "FactorySmelter", At(grid, 0, -2));
            collector = SpawnMachine(entMan, "FactoryCollector", At(grid, 0, -3));
        });

        await pair.RunTicksSync(Ticks(pair, 12f));

        await server.WaitAssertion(() =>
        {
            var storage = entMan.GetComponent<StorageComponent>(collector);
            var steel = storage.Container.ContainedEntities
                .Where(e => entMan.TryGetComponent(e, out StackComponent? st) && st.StackTypeId == "Steel")
                .Sum(e => entMan.GetComponent<StackComponent>(e).Count);
            Assert.That(steel, Is.EqualTo(3), "Three iron ore should arrive in the collector as three steel sheets");
        });

        await pair.CleanReturnAsync();
    }
    [Test]
    public async Task UnpoweredMachineDoesNothing()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        await server.WaitPost(() =>
        {
            // No SpawnMachine: the receiver keeps needing power and there is no APC.
            entMan.SpawnEntity("FactorySmelter", At(grid, 0, 0));
            entMan.SpawnEntity("SteelOre1", At(grid, 0, 0));
        });

        await pair.RunTicksSync(Ticks(pair, 4f));

        await server.WaitAssertion(() =>
            Assert.That(CountOnTile(entMan, grid, 0, -1, "Steel"), Is.EqualTo(0), "An unpowered smelter must not produce"));

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task BlockedOutputStallsAndResumes()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        var junk = new List<EntityUid>();
        await server.WaitPost(() =>
        {
            SpawnMachine(entMan, "FactorySmelter", At(grid, 0, 0));
            // The smelter stalls with 8 items on its output tile.
            for (var i = 0; i < 8; i++)
                junk.Add(entMan.SpawnEntity("PartRodMetal1", At(grid, 0, -1)));
            entMan.SpawnEntity("SteelOre1", At(grid, 0, 0));
        });

        await pair.RunTicksSync(Ticks(pair, 4f));
        await server.WaitAssertion(() =>
        {
            Assert.That(CountOnTile(entMan, grid, 0, -1, "Steel"), Is.EqualTo(0), "Blocked output must stall the smelter");
            Assert.That(CountOnTile(entMan, grid, 0, 0, "SteelOre"), Is.EqualTo(0), "Intake still works while blocked");
        });

        await server.WaitPost(() =>
        {
            foreach (var ent in junk)
                entMan.DeleteEntity(ent);
        });
        await pair.RunTicksSync(Ticks(pair, 1f));

        await server.WaitAssertion(() =>
            Assert.That(CountOnTile(entMan, grid, 0, -1, "Steel"), Is.EqualTo(1), "Smelter resumes once the output tile is cleared"));

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task BufferTakesOnlyWhatRecipesNeed()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        await server.WaitPost(() =>
        {
            // Unpowered, so nothing is crafted and the buffer only fills.
            entMan.SpawnEntity("FactorySmelter", At(grid, 0, 0));
            var ore = entMan.SpawnEntity("SteelOre1", At(grid, 0, 0));
            entMan.System<SharedStackSystem>().SetCount(ore, 25);
            // Glass sheets aren't an input of any smelter recipe.
            entMan.SpawnEntity("SheetGlass1", At(grid, 0, 0));
        });

        await pair.RunTicksSync(Ticks(pair, 1f));

        await server.WaitAssertion(() =>
        {
            // Recipe needs 1 ore per craft, buffer holds 10 crafts.
            Assert.That(CountOnTile(entMan, grid, 0, 0, "SteelOre"), Is.EqualTo(15), "Only 10 ore fit the buffer");
            Assert.That(CountOnTile(entMan, grid, 0, 0, "Glass"), Is.EqualTo(1), "Items no recipe uses stay on the floor");
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RotatedMachineOutputsWhereItsArrowPoints()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        await server.WaitPost(() =>
        {
            var smelter = SpawnMachine(entMan, "FactorySmelter", At(grid, 0, 0));
            // Angle zero faces south, a quarter turn faces east.
            entMan.System<SharedTransformSystem>().SetLocalRotation(smelter, Angle.FromDegrees(90));
            entMan.SpawnEntity("SteelOre1", At(grid, 0, 0));
        });

        await pair.RunTicksSync(Ticks(pair, 3f));

        await server.WaitAssertion(() =>
        {
            Assert.That(CountOnTile(entMan, grid, 1, 0, "Steel"), Is.EqualTo(1), "East-facing smelter outputs to the east");
            Assert.That(CountOnTile(entMan, grid, 0, -1, "Steel"), Is.EqualTo(0));
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task UnloaderFilterPullsOnlyOneKind()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        await server.WaitPost(() =>
        {
            var containers = entMan.System<SharedContainerSystem>();
            var crate = entMan.SpawnEntity("CrateGenericSteel", At(grid, 0, 1));
            var contents = containers.GetContainer(crate, "entity_storage");
            Assert.That(containers.Insert(entMan.SpawnEntity("SheetSteel1", At(grid, 5, 5)), contents));
            Assert.That(containers.Insert(entMan.SpawnEntity("SheetGlass1", At(grid, 5, 5)), contents));
            SpawnMachine(entMan, "FactoryTestUnloaderGlass", At(grid, 0, 0));
        });

        await pair.RunTicksSync(Ticks(pair, 3f));

        await server.WaitAssertion(() =>
        {
            Assert.That(CountOnTile(entMan, grid, 0, -1, "Glass"), Is.EqualTo(1));
            Assert.That(CountOnTile(entMan, grid, 0, -1, "Steel"), Is.EqualTo(0), "Filtered unloader leaves steel in the crate");
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task LockedRecipeIsTheOnlyOneRun()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        string cableStack = default!;
        await server.WaitPost(() =>
        {
            SpawnMachine(entMan, "FactoryTestPressCables", At(grid, 0, 0));
            var steel = entMan.SpawnEntity("SheetSteel1", At(grid, 0, 0));
            entMan.System<SharedStackSystem>().SetCount(steel, 2);
            entMan.SpawnEntity("SheetGlass1", At(grid, 0, 0));

            var probe = entMan.SpawnEntity("CableApcStack1", At(grid, 5, 5));
            cableStack = entMan.GetComponent<StackComponent>(probe).StackTypeId;
            entMan.DeleteEntity(probe);
        });

        await pair.RunTicksSync(Ticks(pair, 5f));

        await server.WaitAssertion(() =>
        {
            Assert.That(CountOnTile(entMan, grid, 0, -1, cableStack), Is.EqualTo(5), "One cable craft from 1 steel + 1 glass");
            Assert.That(CountOnTile(entMan, grid, 0, -1, "MetalRod"), Is.EqualTo(0), "The rod recipe is locked out");
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task DrillMinesTheDominantOre()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        await server.WaitPost(() =>
        {
            foreach (var (x, y, ore) in new[] { (-1, 0, "OreGold"), (1, 0, "OreSteel"), (1, 1, "OreSteel") })
            {
                var rock = entMan.SpawnEntity("AsteroidRock", At(grid, x, y));
                entMan.EnsureComponent<OreVeinComponent>(rock).CurrentOre = ore;
            }

            SpawnMachine(entMan, "FactoryDrill", At(grid, 0, 0));
        });

        // 2 iron veins: 4 s per ore.
        await pair.RunTicksSync(Ticks(pair, 5f));

        await server.WaitAssertion(() =>
        {
            Assert.That(CountOnTile(entMan, grid, 0, -1, "SteelOre"), Is.EqualTo(1));
            Assert.That(CountOnTile(entMan, grid, 0, -1, "GoldOre"), Is.EqualTo(0), "The minority ore is not mined");
        });

        await pair.CleanReturnAsync();
    }
    // ---- Mindustry resources, machines and turrets ----

    private static readonly string[] MindustryPrototypes =
    [
        "MindustryCopper", "MindustryLead", "MindustryTitanium", "MindustryThorium", "MindustryScrap",
        "MindustrySand", "MindustryGraphite", "MindustrySilicon", "MindustryMetaglass", "MindustryPlastanium",
        "MindustryPhaseFabric", "MindustrySurgeAlloy", "MindustryPyratite",
        "AsteroidRockMindustryCopper", "AsteroidRockMindustryLead", "AsteroidRockMindustryScrap",
        "AsteroidRockMindustryTitanium", "AsteroidRockMindustryThorium",
        "MindustryGraphitePress", "MindustrySiliconSmelter", "MindustryKiln", "MindustryPulverizer",
        "MindustryPlastaniumCompressor", "MindustryPhaseWeaver", "MindustrySurgeSmelter", "MindustryPyratiteMixer",
        "MindustryDuo", "MindustryHail", "MindustryScorch", "MindustryArc",
    ];

    [Test]
    public async Task MindustryPrototypesSpawn()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        await server.WaitPost(() =>
        {
            foreach (var proto in MindustryPrototypes)
                entMan.DeleteEntity(entMan.SpawnEntity(proto, At(grid, 0, 0)));
        });
        await pair.RunTicksSync(5);

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task SiliconChainRuns()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        await server.WaitPost(() =>
        {
            var stacks = entMan.System<SharedStackSystem>();
            // Pulverizer (0,0) drops sand straight onto the silicon smelter (0,-1) below it.
            SpawnMachine(entMan, "MindustryPulverizer", At(grid, 0, 0));
            SpawnMachine(entMan, "MindustrySiliconSmelter", At(grid, 0, -1));
            stacks.SetCount(entMan.SpawnEntity("MindustryScrap1", At(grid, 0, 0)), 4);
            stacks.SetCount(entMan.SpawnEntity("Coal1", At(grid, 0, -1)), 2);
        });

        await pair.RunTicksSync(Ticks(pair, 7f));

        await server.WaitAssertion(() =>
            Assert.That(CountOnTile(entMan, grid, 0, -2, "MindustrySilicon"), Is.EqualTo(2),
                "4 scrap → 4 sand, then 2 coal + 4 sand → 2 silicon"));

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task DrillMinesMindustryCopper()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        await server.WaitPost(() =>
        {
            foreach (var (x, y) in new[] { (-1, 0), (1, 0) })
                entMan.SpawnEntity("AsteroidRockMindustryCopper", At(grid, x, y));
            SpawnMachine(entMan, "FactoryDrill", At(grid, 0, 0));
        });

        await pair.RunTicksSync(Ticks(pair, 5f));

        await server.WaitAssertion(() =>
            Assert.That(CountOnTile(entMan, grid, 0, -1, "MindustryCopper"), Is.EqualTo(1)));

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task DuoLoadsAmmoFromItsTileAndFires()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        EntityUid duo = default;
        await server.WaitPost(() =>
        {
            duo = entMan.SpawnEntity("MindustryDuo", At(grid, 0, 0));
            entMan.System<SharedStackSystem>().SetCount(entMan.SpawnEntity("MindustryCopper1", At(grid, 0, 0)), 5);
        });

        await pair.RunTicksSync(Ticks(pair, 1f));

        await server.WaitAssertion(() =>
        {
            var ammo = entMan.GetComponent<BasicEntityAmmoProviderComponent>(duo);
            Assert.That(ammo.Count, Is.EqualTo(10), "5 copper * 2 shots");
            Assert.That(ammo.Proto, Is.EqualTo("MindustryBulletCopper"));
            Assert.That(CountOnTile(entMan, grid, 0, 0, "MindustryCopper"), Is.EqualTo(0));
        });

        // Another kind of ammo is refused while copper is loaded.
        await server.WaitPost(() => entMan.SpawnEntity("MindustryGraphite1", At(grid, 0, 0)));
        await pair.RunTicksSync(Ticks(pair, 1f));

        await server.WaitPost(() =>
        {
            Assert.That(CountOnTile(entMan, grid, 0, 0, "MindustryGraphite"), Is.EqualTo(1));

            var gun = entMan.GetComponent<GunComponent>(duo);
            entMan.System<SharedGunSystem>().AttemptShoot(duo, duo, gun, At(grid, 0, -5));
        });
        await pair.RunTicksSync(2);

        await server.WaitAssertion(() =>
        {
            var ammo = entMan.GetComponent<BasicEntityAmmoProviderComponent>(duo);
            Assert.That(ammo.Count, Is.LessThan(10), "Firing uses loaded shots");
        });

        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// StarHorizon puts NPCs to sleep when no player is near; a test map has no players, so turret AI
    /// needs that pause off. The pair reverts the cvar on clean return.
    /// </summary>
    private static async Task KeepNpcsAwake(Pair.TestPair pair)
    {
        await pair.Server.WaitPost(() =>
            pair.Server.CfgMan.SetCVar(HorizonCCVars.NpcPauseWhenNoPlayersInRange, false));
    }

    [Test]
    public async Task DuoShootsAHostileMob()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);
        await KeepNpcsAwake(pair);

        EntityUid carp = default;
        EntityUid duo = default;
        await server.WaitPost(() =>
        {
            duo = entMan.SpawnEntity("MindustryDuo", At(grid, 0, 0));
            entMan.System<SharedStackSystem>().SetCount(entMan.SpawnEntity("MindustryGraphite1", At(grid, 0, 0)), 10);
            carp = entMan.SpawnEntity("MobCarp", At(grid, 0, -3));
        });

        await pair.RunTicksSync(Ticks(pair, 6f));

        await server.WaitAssertion(() =>
        {
            Assert.That(entMan.GetComponent<BasicEntityAmmoProviderComponent>(duo).Count, Is.LessThan(40),
                "The turret AI should have fired graphite shots");
            Assert.That(!entMan.EntityExists(carp)
                        || entMan.GetComponent<DamageableComponent>(carp).TotalDamage > 0,
                "The hostile carp should be hit");
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ArcZapsAHostileMob()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);
        await KeepNpcsAwake(pair);

        EntityUid carp = default;
        await server.WaitPost(() =>
        {
            SpawnMachine(entMan, "MindustryArc", At(grid, 0, 0));
            carp = entMan.SpawnEntity("MobCarp", At(grid, 0, -3));
        });

        await pair.RunTicksSync(Ticks(pair, 6f));

        await server.WaitAssertion(() =>
            Assert.That(!entMan.EntityExists(carp)
                        || entMan.GetComponent<DamageableComponent>(carp).Damage.DamageDict.GetValueOrDefault("Shock") > 0,
                "The arc should shock the hostile carp"));

        await pair.CleanReturnAsync();
    }
}
