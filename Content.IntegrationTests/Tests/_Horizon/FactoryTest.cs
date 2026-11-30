#nullable enable
using System.Linq;
using System.Numerics;
using Content.Shared.Conveyor;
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
    private static readonly Vector2i[] Tiles =
    [
        new(0, 0), new(0, 1), new(0, -1), new(0, -2), new(0, -3), new(1, 0), new(-1, 0), new(1, 1), new(-1, 1),
    ];

    private static async Task<(EntityUid Grid, MapGridComponent GridComp)> MakeFloor(Pair.TestPair pair)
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

    private static EntityCoordinates At(EntityUid grid, int x, int y) => new(grid, x + 0.5f, y + 0.5f);

    private static EntityUid SpawnMachine(IEntityManager entMan, string proto, EntityCoordinates coords)
    {
        var uid = entMan.SpawnEntity(proto, coords);
        entMan.System<SharedPowerReceiverSystem>().SetNeedsPower(uid, false);
        return uid;
    }

    /// <summary>
    /// Total units (stack counts) of a stack type lying loose on a tile.
    /// </summary>
    private static int CountOnTile(IEntityManager entMan, EntityUid grid, int x, int y, string stackType)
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

    private static int Ticks(Pair.TestPair pair, float seconds)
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
}
