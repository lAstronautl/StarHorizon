using System.Numerics;
using Content.Server.Construction.Components;
using Content.Server.Disposal.Tube;
using Content.Server.GameTicking.Rules.VariationPass.Components.ReplacementMarkers;
using Content.Server.Light.EntitySystems;
using Content.Server.Power.Components;
using Content.Server.Shuttles.Components;
using Content.Shared.Damage;
using Content.Shared.Damage.Prototypes;
using Content.Shared.FixedPoint;
using Content.Shared.Light.Components;
using Content.Shared.Pinpointer;
using Content.Shared.Tag;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Server._Horizon.Procedural;

/// <summary>
/// Settings for <see cref="GridDecaySystem.Decay"/>.
/// </summary>
public sealed class GridDecayOptions
{
    /// <summary>
    /// Multiplier applied to every chance/count/radius (1 = default wear, 0.5 = light wear, 2 = wrecked).
    /// </summary>
    public float Intensity = 1f;

    /// <summary>
    /// Number of crater epicenters; null = random 2-4 (scaled by intensity), 0 = no craters.
    /// </summary>
    public int? Epicenters;

    /// <summary>
    /// Put crater epicenters on existing floor tiles instead of anywhere in the bounding box. Shaped stations
    /// (rings, crosses) are mostly empty space inside their box, so random spots there would miss the hull.
    /// </summary>
    public bool EpicentersOnFloor;

    /// <summary>
    /// The core of a crater also blows out walls and windows, so breaches read as holes in the hull and not
    /// as a missing floor between intact walls.
    /// </summary>
    public bool BreachWalls;

    /// <summary>
    /// Bite a grazing asteroid out of one side of the hull.
    /// </summary>
    public bool Asteroid = true;
}

/// <summary>
/// What a <see cref="GridDecaySystem.Decay"/> run changed.
/// </summary>
public readonly record struct GridDecayResult(
    int TilesChanged,
    int SpaceTiles,
    int EntitiesReplaced,
    int LightsBroken,
    int WindowsCracked,
    int JunkSpawned,
    int DecalSpawners,
    int OreSpawned,
    int TileItemsSpawned);

/// <summary>
/// <see cref="IRobustRandom"/> over a plain <see cref="System.Random"/>: lets a seeded source (a console seed, a dungeon
/// generation job) drive the decay without touching the server's shared random stream.
/// </summary>
public sealed class GridDecayRandom : IRobustRandom
{
    private System.Random _random;

    public GridDecayRandom(System.Random random) => _random = random;
    public GridDecayRandom(int seed) => _random = new System.Random(seed);

    public System.Random GetRandom() => _random;
    public void SetSeed(int seed) => _random = new System.Random(seed);
    public float NextFloat() => _random.NextFloat();
    public int Next() => _random.Next();
    public int Next(int maxValue) => _random.Next(maxValue);
    public int Next(int minValue, int maxValue) => _random.Next(minValue, maxValue);
    public double NextDouble() => _random.NextDouble();
    public void NextBytes(byte[] buffer) => _random.NextBytes(buffer);
    public TimeSpan Next(TimeSpan maxTime) => Next(TimeSpan.Zero, maxTime);
    public TimeSpan Next(TimeSpan minTime, TimeSpan maxTime) => minTime + (maxTime - minTime) * _random.NextDouble();
}

/// <summary>
/// Decays a grid into an abandoned-looking wreck: punches a few random craters/gouges through the hull (space in the
/// core, rusting/damaged floor rings around it), rusts walls and thrusters, breaks station maps/computers, randomly
/// blows solar panels, cuts some cables, and scatters junk. Used by the <c>decaygrid</c> command and by the
/// <c>DecayDunGen</c> dungeon layer (derelict space stations).
/// </summary>
public sealed class GridDecaySystem : EntitySystem
{
    [Dependency] private readonly ITileDefinitionManager _tileDefManager = default!;
    [Dependency] private readonly IPrototypeManager _protoManager = default!;
    [Dependency] private readonly SharedMapSystem _mapSystem = default!;
    [Dependency] private readonly PoweredLightSystem _poweredLight = default!;
    [Dependency] private readonly TagSystem _tagSystem = default!;
    [Dependency] private readonly DamageableSystem _damageableSystem = default!;

    private const int MinEpicenters = 2;
    private const int MaxEpicenters = 4; // exclusive upper bound for Next
    private const float MinEpicenterRadius = 6f;
    private const float MaxEpicenterRadius = 14f;
    private const float WedgeHalfAngleDegrees = 25f;
    private const float CableCutChance = 0.1f;
    private const float SolarPanelBreakChance = 1f / 3f;
    private const float JunkSpawnChance = 0.25f;
    private const float AmbientDirtyFloorChance = 0.15f;
    private const float DirtDecalSpawnerChance = 0.2f;
    private const float ItemBreakChance = 0.4f;
    private const float LightBulbBreakChance = 0.2f;
    private const float DimSmallLightChance = 0.2f;
    private const float AsteroidMinRadius = 5f;
    private const float AsteroidMaxRadius = 10f;
    private const float AsteroidPenetrationDepth = 2.5f; // how many tiles deep it's allowed to bite into the hull.
    private const float AsteroidRockFraction = 0.5f; // inner half of the radius becomes rock/sand, rest is plating.
    private const float OreSpawnChance = 0.12f;
    private const float FloorTileItemChance = 0.3f;
    private const float PipeBreakChance = 0.6f;
    private const float GrilleBreakChance = 0.4f;
    private const float MinGlassDamage = 10f;
    private const float MaxGlassDamage = 100f;

    private static readonly ProtoId<EntityPrototype>[] OreRocks =
    [
        "WallRock",
        "WallRockCoal",
        "WallRockTin",
        "WallRockQuartz",
        "WallRockSalt",
        "WallRockGold",
        "WallRockSilver",
        "WallRockPlasma",
        "WallRockUranium",
    ];

    private static readonly ProtoId<EntityPrototype>[] JunkSpawners =
    [
        "SalvageSpawnerScrapCommon75",
        "RandomSpawner100",
        "SalvageSpawnerScrapValuable100",
        "SalvageSpawnerEquipment100",
        "SalvageSpawnerTreasure",
        "SalvageSpawnerEquipmentValuable",
    ];

    // Intact prototype ID -> broken/scrap counterpart to randomly swap it for.
    private static readonly Dictionary<string, EntProtoId> BrokenReplacements = new()
    {
        ["Medkit"] = "ScrapMedkit",
        ["SurveillanceCameraConstructed"] = "ScrapCamera",
        ["SurveillanceCameraEngineering"] = "ScrapCamera",
        ["SurveillanceCameraSecurity"] = "ScrapCamera",
        ["SurveillanceCameraScience"] = "ScrapCamera",
        ["SurveillanceCameraSupply"] = "ScrapCamera",
        ["SurveillanceCameraCommand"] = "ScrapCamera",
        ["SurveillanceCameraService"] = "ScrapCamera",
        ["SurveillanceCameraMedical"] = "ScrapCamera",
        ["SurveillanceCameraGeneral"] = "ScrapCamera",
        ["SurveillanceCameraAssembly"] = "ScrapCamera",
        ["CryoPod"] = "CryoPodDestroyed",
        ["NFVehicleJanicart"] = "VehicleJanicartDestroyed",
        ["FenceMetalStraight"] = "FenceMetalBroken",
        ["FenceMetalCorner"] = "FenceMetalBroken",
        ["FenceMetalEnd"] = "FenceMetalBroken",
        ["FenceMetalGate"] = "FenceMetalBroken",
        ["ComputerWallmountFrame"] = "ComputerWallmountBroken",
        ["Floodlight"] = "FloodlightBroken",
        ["PosterContrabandFreeTonto"] = "PosterBroken",
        ["PosterLegitNanotrasenLogo"] = "PosterBroken",
        ["PosterLegitSafetyInternals"] = "PosterBroken",
        ["PosterContrabandSyndicateRecruitment"] = "PosterBroken",
        ["PosterLegitIan"] = "PosterBroken",
        ["DrinkBottleBeer"] = "BrokenBottle",
        ["DrinkBottleWhiskey"] = "BrokenBottle",
        ["DrinkBottleVodka"] = "BrokenBottle",
        ["DrinkBottleWine"] = "BrokenBottle",
        ["DrinkBottleRum"] = "BrokenBottle",
    };

    private static readonly EntProtoId[] MachineScrapReplacements =
    [
        "ScrapGenericBrokenMachine",
        "ScrapGenericBrokenMachineAncient",
    ];

    private enum DecayLevel
    {
        Space,
        Lattice,
        PlatingDamaged,
        Plating,
        Dirty,
    }

    private sealed class Epicenter
    {
        public Vector2 Center;
        public float Radius;
        public bool IsWedge;
        public Angle WedgeDirection;
    }

    private enum AsteroidLevel
    {
        Rock,
        Plating,
    }

    private sealed class AsteroidSpot
    {
        public Vector2 Center;
        public float Radius;
    }

    public GridDecayResult Decay(EntityUid grid, MapGridComponent gridComp, GridDecayOptions options, IRobustRandom random)
    {
        var intensity = options.Intensity;
        float Scale(float chance) => Math.Clamp(chance * intensity, 0f, 1f);

        var bluntDamage = _protoManager.Index<DamageTypePrototype>("Blunt");

        List<Vector2i>? floorTiles = null;

        if (options.EpicentersOnFloor)
        {
            floorTiles = new List<Vector2i>();

            foreach (var tileRef in _mapSystem.GetAllTiles(grid, gridComp))
            {
                floorTiles.Add(tileRef.GridIndices);
            }

            // Sorted so a seed always gives the same wreck.
            floorTiles.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        }

        var epicenters = GenerateEpicenters(gridComp, options.Epicenters, intensity, random, floorTiles);
        var asteroidSpot = options.Asteroid ? GenerateAsteroidSpot(gridComp, random) : null;

        // Tiles with a standing wall on them (rusted/reinforced/grille/asteroid rock) are left
        // completely alone by both gradients below — no tile swap, no loose tile item drop.
        var wallTiles = new HashSet<Vector2i>();
        var wallScanEnumerator = Transform(grid).ChildEnumerator;
        while (wallScanEnumerator.MoveNext(out var wallChild))
        {
            if (!Exists(wallChild))
                continue;

            var wallProtoId = MetaData(wallChild).EntityPrototype?.ID;
            var isWall = wallProtoId is "Grille" or "WallRock"
                || HasComp<WallReplacementMarkerComponent>(wallChild)
                || HasComp<ReinforcedWallReplacementMarkerComponent>(wallChild);

            if (!isWall)
                continue;

            wallTiles.Add(_mapSystem.LocalToTile(grid, gridComp, Transform(wallChild).Coordinates));
        }

        var tileChanges = new List<(Vector2i GridIndices, Tile Tile)>();
        var spaceTiles = new HashSet<Vector2i>();
        var junkTiles = new List<Vector2i>();
        var decalTiles = new List<Vector2i>();
        var asteroidRockTiles = new HashSet<Vector2i>();
        var pipeBreakTiles = new HashSet<Vector2i>(); // Lattice/PlatingDamaged: exposed, pipes underneath can break.
        var tileItemTiles = new List<Vector2i>(); // Plating/PlatingDamaged: loose floor tile items get scattered here.

        foreach (var tileRef in _mapSystem.GetAllTiles(grid, gridComp))
        {
            if (wallTiles.Contains(tileRef.GridIndices))
            {
                if (options.BreachWalls && GetDecayLevel(tileRef.GridIndices, epicenters) == DecayLevel.Space)
                {
                    tileChanges.Add((tileRef.GridIndices, Tile.Empty));
                    spaceTiles.Add(tileRef.GridIndices);
                }

                continue;
            }

            // Only plain steel turns grimy; department floors (white, dark, wood) keep their look and get
            // dirt decals instead.
            var plainSteel = _tileDefManager[tileRef.Tile.TypeId].ID == "FloorSteel";

            var asteroidLevel = asteroidSpot == null ? null : GetAsteroidLevel(tileRef.GridIndices, asteroidSpot);
            if (asteroidLevel is not null)
            {
                if (asteroidLevel == AsteroidLevel.Rock)
                {
                    tileChanges.Add((tileRef.GridIndices, new Tile(_tileDefManager["FloorAsteroidSand"].TileId)));
                    asteroidRockTiles.Add(tileRef.GridIndices);
                }
                else
                {
                    tileChanges.Add((tileRef.GridIndices, new Tile(_tileDefManager["PlatingAsteroid"].TileId)));
                }

                continue;
            }

            var level = GetDecayLevel(tileRef.GridIndices, epicenters);
            var isSpace = false;

            switch (level)
            {
                case null:
                    // Untouched by any epicenter: still has a small chance to just be grimy from age.
                    if (plainSteel && random.Prob(Scale(AmbientDirtyFloorChance)))
                        tileChanges.Add((tileRef.GridIndices, new Tile(_tileDefManager["FloorSteelDirty"].TileId)));
                    break;
                case DecayLevel.Space:
                    tileChanges.Add((tileRef.GridIndices, Tile.Empty));
                    spaceTiles.Add(tileRef.GridIndices);
                    isSpace = true;
                    break;
                case DecayLevel.Lattice:
                    tileChanges.Add((tileRef.GridIndices, new Tile(_tileDefManager["Lattice"].TileId)));
                    junkTiles.Add(tileRef.GridIndices);
                    pipeBreakTiles.Add(tileRef.GridIndices);
                    break;
                case DecayLevel.PlatingDamaged:
                    tileChanges.Add((tileRef.GridIndices, new Tile(_tileDefManager["PlatingDamaged"].TileId)));
                    junkTiles.Add(tileRef.GridIndices);
                    pipeBreakTiles.Add(tileRef.GridIndices);
                    tileItemTiles.Add(tileRef.GridIndices);
                    break;
                case DecayLevel.Plating:
                    tileChanges.Add((tileRef.GridIndices, new Tile(_tileDefManager["Plating"].TileId)));
                    junkTiles.Add(tileRef.GridIndices);
                    tileItemTiles.Add(tileRef.GridIndices);
                    break;
                case DecayLevel.Dirty when plainSteel:
                    tileChanges.Add((tileRef.GridIndices, new Tile(_tileDefManager["FloorSteelDirty"].TileId)));
                    break;
            }

            // Dirt decals get scattered across the whole grid, space tiles excluded (nothing to
            // stand a decal on there).
            if (!isSpace && random.Prob(Scale(DirtDecalSpawnerChance)))
                decalTiles.Add(tileRef.GridIndices);
        }

        // Entity pass: walls/thrusters/station maps/solar panels/computers/cables, plus anything
        // anchored on a tile that's about to become space gets cut away with it.
        var toSpawn = new List<(EntProtoId Proto, EntityCoordinates Coords, Angle Rotation)>();
        var toDelete = new List<EntityUid>();
        var toDamageWindows = new List<EntityUid>();
        var lightsBroken = 0;

        var enumerator = Transform(grid).ChildEnumerator;
        while (enumerator.MoveNext(out var child))
        {
            if (!Exists(child))
                continue;

            var childXform = Transform(child);

            if (childXform.Anchored && spaceTiles.Contains(_mapSystem.LocalToTile(grid, gridComp, childXform.Coordinates)))
            {
                toDelete.Add(child);
                continue;
            }

            var protoId = MetaData(child).EntityPrototype?.ID;
            var tile = _mapSystem.LocalToTile(grid, gridComp, childXform.Coordinates);
            var onAsteroidRock = asteroidRockTiles.Contains(tile);

            if (onAsteroidRock && (HasComp<WallReplacementMarkerComponent>(child) || HasComp<ReinforcedWallReplacementMarkerComponent>(child)))
            {
                // An asteroid punched through here: any wall standing in the rock zone gets
                // swallowed and replaced by an actual asteroid rock wall instead of just rusting.
                toSpawn.Add(("WallRock", childXform.Coordinates, childXform.LocalRotation));
                toDelete.Add(child);
            }
            else if (HasComp<WallReplacementMarkerComponent>(child))
            {
                toSpawn.Add(("WallSolidRust", childXform.Coordinates, childXform.LocalRotation));
                toDelete.Add(child);
            }
            else if (HasComp<ReinforcedWallReplacementMarkerComponent>(child))
            {
                toSpawn.Add(("WallReinforcedRust", childXform.Coordinates, childXform.LocalRotation));
                toDelete.Add(child);
            }
            else if (protoId == "Grille" && random.Prob(Scale(GrilleBreakChance)))
            {
                toSpawn.Add(("GrilleBroken", childXform.Coordinates, childXform.LocalRotation));
                toDelete.Add(child);
            }
            else if (_tagSystem.HasTag(child, "Window") && HasComp<DamageableComponent>(child))
            {
                // Cracked but not shattered: random damage between the two. Applied after the
                // enumeration finishes, since dealing damage here can cross a Destructible
                // threshold and spawn/delete grid children mid-enumeration.
                toDamageWindows.Add(child);
            }
            else if (pipeBreakTiles.Contains(tile) && HasComp<DisposalTubeComponent>(child) && random.Prob(Scale(PipeBreakChance)))
            {
                // Disposal tubes don't drop debris on breakage in the base game either (just a
                // construction-node swap into DisposalPipeBroken) — mirror that here directly.
                toSpawn.Add(("DisposalPipeBroken", childXform.Coordinates, childXform.LocalRotation));
                toDelete.Add(child);
            }
            else if (pipeBreakTiles.Contains(tile) && _tagSystem.HasTag(child, "Pipe") && random.Prob(Scale(PipeBreakChance)))
            {
                toSpawn.Add(("GasPipeBroken", childXform.Coordinates, childXform.LocalRotation));
                toDelete.Add(child);
            }
            else if (HasComp<ThrusterComponent>(child) && protoId != "RustedThruster")
            {
                toSpawn.Add(("RustedThruster", childXform.Coordinates, childXform.LocalRotation));
                toDelete.Add(child);
            }
            else if (HasComp<StationMapComponent>(child))
            {
                toSpawn.Add(("StationMapBroken", childXform.Coordinates, childXform.LocalRotation));
                toDelete.Add(child);
            }
            else if (HasComp<SolarPanelReplacementMarkerComponent>(child) && random.Prob(Scale(SolarPanelBreakChance)))
            {
                toSpawn.Add(("SolarPanelBroken", childXform.Coordinates, childXform.LocalRotation));
                toDelete.Add(child);
            }
            else if (HasComp<ComputerComponent>(child) && protoId != "ComputerBroken")
            {
                toSpawn.Add(("ComputerBroken", childXform.Coordinates, childXform.LocalRotation));
                toDelete.Add(child);
            }
            else if (TryComp(child, out CableComponent? cable) && random.Prob(Scale(CableCutChance)))
            {
                toSpawn.Add((cable.CableDroppedOnCutPrototype, childXform.Coordinates, childXform.LocalRotation));
                toDelete.Add(child);
            }
            else if (protoId != null && BrokenReplacements.TryGetValue(protoId, out var brokenProto) && random.Prob(Scale(ItemBreakChance)))
            {
                toSpawn.Add((brokenProto, childXform.Coordinates, childXform.LocalRotation));
                toDelete.Add(child);
            }
            else if (HasComp<MachineComponent>(child) && random.Prob(Scale(ItemBreakChance)))
            {
                toSpawn.Add((random.Pick(MachineScrapReplacements), childXform.Coordinates, childXform.LocalRotation));
                toDelete.Add(child);
            }
            else if (protoId == "PoweredSmallLight" && random.Prob(Scale(DimSmallLightChance)))
            {
                toSpawn.Add(("PoweredDimSmallLight", childXform.Coordinates, childXform.LocalRotation));
                toDelete.Add(child);
            }
            else if (TryComp(child, out PoweredLightComponent? light) && random.Prob(Scale(LightBulbBreakChance)))
            {
                _poweredLight.TryDestroyBulb(child, light);
                lightsBroken++;
            }
        }

        // Scatter junk on damaged (non-space, non-pristine-dirty-floor) tiles.
        var junkSpawned = 0;
        foreach (var tile in junkTiles)
        {
            if (!random.Prob(Scale(JunkSpawnChance)))
                continue;

            var coords = _mapSystem.GridTileToLocal(grid, gridComp, tile);
            Spawn(random.Pick(JunkSpawners), coords);
            junkSpawned++;
        }

        // Scatter a bit of ore in the asteroid's rock core.
        var oreSpawned = 0;
        foreach (var tile in asteroidRockTiles)
        {
            if (!random.Prob(Scale(OreSpawnChance)))
                continue;

            var coords = _mapSystem.GridTileToLocal(grid, gridComp, tile);
            Spawn(random.Pick(OreRocks), coords);
            oreSpawned++;
        }

        // Scatter loose floor tile items on plating/damaged plating, as if pried up or blown loose.
        // Randomly offset within the tile and rotated so they don't look neatly grid-aligned.
        var tileItemsSpawned = 0;
        foreach (var tile in tileItemTiles)
        {
            if (!random.Prob(Scale(FloorTileItemChance)))
                continue;

            var offset = new Vector2(random.NextFloat(-0.3f, 0.3f), random.NextFloat(-0.3f, 0.3f));
            var coords = _mapSystem.GridTileToLocal(grid, gridComp, tile).Offset(offset);
            var spawned = Spawn("FloorTileItemSteel", coords);
            Transform(spawned).LocalRotation = random.NextAngle();
            tileItemsSpawned++;
        }

        _mapSystem.SetTiles(grid, gridComp, tileChanges);

        foreach (var tile in decalTiles)
        {
            var coords = _mapSystem.GridTileToLocal(grid, gridComp, tile);
            Spawn("DecalSpawnerDirtWide", coords);
        }

        foreach (var (proto, coords, rotation) in toSpawn)
        {
            var spawned = Spawn(proto, coords);
            Transform(spawned).LocalRotation = rotation;
        }

        foreach (var uid in toDelete)
            QueueDel(uid);

        var windowsDamaged = 0;
        foreach (var uid in toDamageWindows)
        {
            if (!TryComp(uid, out DamageableComponent? windowDamage))
                continue;

            var damage = random.NextFloat(MinGlassDamage, MaxGlassDamage);
            _damageableSystem.TryChangeDamage(uid, new DamageSpecifier(bluntDamage, FixedPoint2.New(damage)), ignoreResistances: true, damageable: windowDamage);
            windowsDamaged++;
        }

        return new GridDecayResult(
            tileChanges.Count,
            spaceTiles.Count,
            toSpawn.Count,
            lightsBroken,
            windowsDamaged,
            junkSpawned,
            decalTiles.Count,
            oreSpawned,
            tileItemsSpawned);
    }

    private List<Epicenter> GenerateEpicenters(MapGridComponent gridComp, int? epicenterCount, float intensity, IRobustRandom random, List<Vector2i>? floorTiles = null)
    {
        if (epicenterCount == 0)
            return [];

        var aabb = gridComp.LocalAABB;
        var count = epicenterCount ?? Math.Max(1, (int) MathF.Round(random.Next(MinEpicenters, MaxEpicenters + 1) * intensity));
        var epicenters = new List<Epicenter>(count);

        for (var i = 0; i < count; i++)
        {
            var center = floorTiles is { Count: > 0 }
                ? floorTiles[random.Next(floorTiles.Count)] + new Vector2(random.NextFloat(), random.NextFloat())
                : new Vector2(
                    random.NextFloat(aabb.Left, aabb.Right),
                    random.NextFloat(aabb.Bottom, aabb.Top));

            epicenters.Add(new Epicenter
            {
                Center = center,
                Radius = random.NextFloat(MinEpicenterRadius, MaxEpicenterRadius) * intensity,
                IsWedge = random.Prob(0.5f),
                WedgeDirection = random.NextAngle(),
            });
        }

        return epicenters;
    }

    // Picks a spot along the edge of the grid's bounding box, simulating an asteroid that grazed
    // the hull from outside rather than a hole punched through the middle. The center is pushed
    // outward past the hull by (radius - AsteroidPenetrationDepth), so no matter how big the
    // asteroid's radius rolls, only a shallow bite is actually taken out of the station's interior.
    private AsteroidSpot GenerateAsteroidSpot(MapGridComponent gridComp, IRobustRandom random)
    {
        var aabb = gridComp.LocalAABB;
        var radius = random.NextFloat(AsteroidMinRadius, AsteroidMaxRadius);
        var outwardOffset = radius - AsteroidPenetrationDepth;

        var center = random.Next(4) switch
        {
            0 => new Vector2(aabb.Left - outwardOffset, random.NextFloat(aabb.Bottom, aabb.Top)),
            1 => new Vector2(aabb.Right + outwardOffset, random.NextFloat(aabb.Bottom, aabb.Top)),
            2 => new Vector2(random.NextFloat(aabb.Left, aabb.Right), aabb.Bottom - outwardOffset),
            _ => new Vector2(random.NextFloat(aabb.Left, aabb.Right), aabb.Top + outwardOffset),
        };

        return new AsteroidSpot { Center = center, Radius = radius };
    }

    private static AsteroidLevel? GetAsteroidLevel(Vector2i gridIndices, AsteroidSpot spot)
    {
        var tileCenter = new Vector2(gridIndices.X + 0.5f, gridIndices.Y + 0.5f);
        var distance = (tileCenter - spot.Center).Length();

        if (distance > spot.Radius)
            return null;

        return distance / spot.Radius < AsteroidRockFraction ? AsteroidLevel.Rock : AsteroidLevel.Plating;
    }

    private static DecayLevel? GetDecayLevel(Vector2i gridIndices, List<Epicenter> epicenters)
    {
        var tileCenter = new Vector2(gridIndices.X + 0.5f, gridIndices.Y + 0.5f);
        DecayLevel? best = null;

        foreach (var epicenter in epicenters)
        {
            var offset = tileCenter - epicenter.Center;
            var distance = offset.Length();

            if (epicenter.IsWedge)
            {
                var angleToTile = new Angle(offset);
                var delta = Math.Abs(Angle.ShortestDistance(epicenter.WedgeDirection, angleToTile).Degrees);
                if (delta > WedgeHalfAngleDegrees)
                    continue;
            }

            if (distance > epicenter.Radius)
                continue;

            var fraction = distance / epicenter.Radius;
            var level = fraction switch
            {
                < 0.2f => DecayLevel.Space,
                < 0.45f => DecayLevel.Lattice,
                < 0.7f => DecayLevel.PlatingDamaged,
                < 0.9f => DecayLevel.Plating,
                _ => DecayLevel.Dirty,
            };

            if (best is null || level < best)
                best = level;
        }

        return best;
    }
}
