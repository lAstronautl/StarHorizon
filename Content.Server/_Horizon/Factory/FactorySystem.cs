using System.Linq;
using System.Numerics;
using Content.Server._Horizon.Factory.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.Stack;
using Content.Shared._Horizon.Factory;
using Content.Shared.Audio;
using Content.Shared.Examine;
using Content.Shared.Interaction;
using Content.Shared.Item;
using Content.Shared.Mining;
using Content.Shared.Mining.Components;
using Content.Shared.Popups;
using Content.Shared.Stacks;
using Content.Shared.Storage;
using Content.Shared.Storage.Components;
using Content.Shared.Storage.EntitySystems;
using Content.Shared.Verbs;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;

namespace Content.Server._Horizon.Factory;

/// <summary>
/// Mindustry-style production lines built on top of SS14's conveyor belts.
/// <list type="bullet">
/// <item><see cref="FactoryDrillComponent"/> mines the ore veins in the rock around it.</item>
/// <item><see cref="FactoryCrafterComponent"/> turns buffered inputs into products by recipe.</item>
/// <item><see cref="FactoryUnloaderComponent"/> takes items out of the storage behind it.</item>
/// <item><see cref="FactoryCollectorComponent"/> stores whatever arrives on its tile.</item>
/// </list>
/// Every machine outputs onto the tile it faces (the direction of its arrow) and stalls when
/// that tile is piled up, the way a blocked Mindustry block does. Intake is any item lying on
/// the machine's own tile, which is where a conveyor pointed at the machine pushes it.
/// </summary>
public sealed class FactorySystem : EntitySystem
{
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly EntityLookupSystem _lookup = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;
    [Dependency] private readonly SharedMapSystem _map = default!;
    [Dependency] private readonly PowerReceiverSystem _power = default!;
    [Dependency] private readonly StackSystem _stack = default!;
    [Dependency] private readonly SharedStorageSystem _storage = default!;
    [Dependency] private readonly SharedContainerSystem _container = default!;
    [Dependency] private readonly SharedAppearanceSystem _appearance = default!;
    [Dependency] private readonly SharedAudioSystem _audio = default!;
    [Dependency] private readonly SharedPopupSystem _popup = default!;
    [Dependency] private readonly SharedAmbientSoundSystem _ambient = default!;
    [Dependency] private readonly SharedGunSystem _gun = default!;

    /// <summary>
    /// Seconds between two intake scans of a machine's tile.
    /// </summary>
    private const float IntakeInterval = 0.25f;

    /// <summary>
    /// Half size of the box scanned for incoming items. An item touches it once its edge crosses
    /// onto the machine's tile, but not while it sits in the middle of a neighbouring tile.
    /// </summary>
    private const float IntakeHalfSize = 0.4f;

    private float _intakeAccumulator;

    private readonly HashSet<Entity<ItemComponent>> _items = new();
    private readonly HashSet<EntityUid> _sources = new();

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<FactoryCrafterComponent, ExaminedEvent>(OnCrafterExamined);
        SubscribeLocalEvent<FactoryCrafterComponent, InteractUsingEvent>(OnCrafterInteractUsing);
        SubscribeLocalEvent<FactoryCrafterComponent, GetVerbsEvent<AlternativeVerb>>(OnCrafterVerbs);
        SubscribeLocalEvent<FactoryDrillComponent, ExaminedEvent>(OnDrillExamined);
        SubscribeLocalEvent<FactoryUnloaderComponent, ExaminedEvent>(OnUnloaderExamined);
        SubscribeLocalEvent<FactoryUnloaderComponent, GetVerbsEvent<AlternativeVerb>>(OnUnloaderVerbs);
        SubscribeLocalEvent<FactoryItemTurretComponent, InteractUsingEvent>(OnTurretInteractUsing);
        SubscribeLocalEvent<FactoryItemTurretComponent, ExaminedEvent>(OnTurretExamined);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        _intakeAccumulator += frameTime;
        var doIntake = _intakeAccumulator >= IntakeInterval;
        if (doIntake)
            _intakeAccumulator = 0f;

        var crafters = EntityQueryEnumerator<FactoryCrafterComponent, TransformComponent>();
        while (crafters.MoveNext(out var uid, out var crafter, out var xform))
        {
            if (!xform.Anchored)
                continue;

            if (doIntake)
                CrafterIntake(uid, crafter, xform);

            UpdateCrafter(uid, crafter, xform, frameTime);
        }

        if (doIntake)
        {
            var turrets = EntityQueryEnumerator<FactoryItemTurretComponent, TransformComponent>();
            while (turrets.MoveNext(out var uid, out var turret, out var xform))
            {
                if (!xform.Anchored)
                    continue;

                foreach (var item in GetLooseItemsOnTile(uid, xform))
                {
                    TryLoadTurret(uid, turret, item);
                }
            }

            var collectors = EntityQueryEnumerator<FactoryCollectorComponent, StorageComponent, TransformComponent>();
            while (collectors.MoveNext(out var uid, out _, out var storage, out var xform))
            {
                if (xform.Anchored)
                    CollectorIntake(uid, storage, xform);
            }
        }

        var drills = EntityQueryEnumerator<FactoryDrillComponent, TransformComponent>();
        while (drills.MoveNext(out var uid, out var drill, out var xform))
        {
            UpdateDrill(uid, drill, xform, frameTime);
        }

        var unloaders = EntityQueryEnumerator<FactoryUnloaderComponent, TransformComponent>();
        while (unloaders.MoveNext(out var uid, out var unloader, out var xform))
        {
            UpdateUnloader(uid, unloader, xform, frameTime);
        }
    }

    #region Crafter

    private void UpdateCrafter(EntityUid uid, FactoryCrafterComponent crafter, TransformComponent xform, float frameTime)
    {
        if (!_power.IsPowered(uid))
        {
            SetWorking(uid, false);
            return;
        }

        if (crafter.ActiveRecipe == null && !TryStartRecipe(crafter))
        {
            SetWorking(uid, false);
            return;
        }

        var recipe = crafter.Recipes[crafter.ActiveRecipe!.Value];
        if (crafter.Progress < recipe.Time)
        {
            crafter.Progress += frameTime;
            SetWorking(uid, true);
            return;
        }

        // Finished: wait until there is room on the output tile.
        var output = GetOutputCoordinates(xform);
        if (CountItemsAt(output) >= crafter.MaxOutputPile)
        {
            SetWorking(uid, false);
            return;
        }

        SpawnProduct(recipe.Output, recipe.Amount, output);
        _audio.PlayPvs(crafter.CraftSound, uid);
        crafter.ActiveRecipe = null;
        crafter.Progress = 0f;
    }

    private bool TryStartRecipe(FactoryCrafterComponent crafter)
    {
        var count = crafter.Recipes.Count;
        for (var i = 0; i < count; i++)
        {
            var index = (crafter.NextRecipe + i) % count;
            if (crafter.SelectedRecipe != null && crafter.SelectedRecipe != index)
                continue;

            var recipe = crafter.Recipes[index];

            if (!recipe.Inputs.All(input => crafter.Buffer.GetValueOrDefault(input.Key) >= input.Value))
                continue;

            foreach (var (key, amount) in recipe.Inputs)
            {
                crafter.Buffer[key] -= amount;
                if (crafter.Buffer[key] <= 0)
                    crafter.Buffer.Remove(key);
            }

            crafter.ActiveRecipe = index;
            crafter.Progress = 0f;
            crafter.NextRecipe = (index + 1) % count;
            return true;
        }

        return false;
    }

    private void CrafterIntake(EntityUid uid, FactoryCrafterComponent crafter, TransformComponent xform)
    {
        foreach (var item in GetLooseItemsOnTile(uid, xform))
        {
            TryBufferItem(crafter, item);
        }
    }

    /// <summary>
    /// Moves as much of <paramref name="item"/> into the buffer as the recipes need.
    /// </summary>
    /// <returns>How many units were taken.</returns>
    private int TryBufferItem(FactoryCrafterComponent crafter, EntityUid item)
    {
        var key = GetItemKey(item);
        if (key == null)
            return 0;

        var cap = GetBufferCap(crafter, key);
        if (cap <= 0)
            return 0;

        var have = crafter.Buffer.GetValueOrDefault(key);
        var room = cap - have;
        if (room <= 0)
            return 0;

        int taken;
        if (TryComp<StackComponent>(item, out var stack))
        {
            taken = Math.Min(room, stack.Count);
            _stack.Use(item, taken, stack);
        }
        else
        {
            taken = 1;
            QueueDel(item);
        }

        crafter.Buffer[key] = have + taken;
        return taken;
    }

    private static int GetBufferCap(FactoryCrafterComponent crafter, string key)
    {
        var perCraft = 0;
        for (var i = 0; i < crafter.Recipes.Count; i++)
        {
            if (crafter.SelectedRecipe != null && crafter.SelectedRecipe != i)
                continue;

            var recipe = crafter.Recipes[i];
            if (recipe.Inputs.TryGetValue(key, out var amount))
                perCraft = Math.Max(perCraft, amount);
        }

        return perCraft * crafter.BufferCrafts;
    }

    private void OnCrafterInteractUsing(EntityUid uid, FactoryCrafterComponent crafter, InteractUsingEvent args)
    {
        if (args.Handled)
            return;

        var taken = TryBufferItem(crafter, args.Used);
        if (taken <= 0)
        {
            _popup.PopupEntity(Loc.GetString("factory-crafter-rejected"), uid, args.User);
            return;
        }

        args.Handled = true;
        _popup.PopupEntity(Loc.GetString("factory-crafter-inserted", ("amount", taken)), uid, args.User);
    }

    private void OnCrafterExamined(EntityUid uid, FactoryCrafterComponent crafter, ExaminedEvent args)
    {
        if (!args.IsInDetailsRange)
            return;

        using (args.PushGroup(nameof(FactoryCrafterComponent)))
        {
            args.PushMarkup(Loc.GetString("factory-output-direction"));
            args.PushMarkup(Loc.GetString("factory-crafter-recipes"));
            for (var i = 0; i < crafter.Recipes.Count; i++)
            {
                if (crafter.SelectedRecipe != null && crafter.SelectedRecipe != i)
                    continue;

                args.PushMarkup(Loc.GetString("factory-crafter-recipe-line",
                    ("recipe", DescribeRecipe(crafter.Recipes[i])), ("time", crafter.Recipes[i].Time)));
            }

            if (crafter.Buffer.Count > 0)
            {
                var buffer = string.Join(", ", crafter.Buffer.Select(b => $"{b.Value} {GetKeyName(b.Key)}"));
                args.PushMarkup(Loc.GetString("factory-crafter-buffer", ("buffer", buffer)));
            }

            if (crafter.ActiveRecipe is { } active)
            {
                var recipe = crafter.Recipes[active];
                var percent = (int) (Math.Clamp(crafter.Progress / recipe.Time, 0f, 1f) * 100);
                args.PushMarkup(Loc.GetString("factory-crafter-progress",
                    ("output", GetKeyName(recipe.Output)), ("percent", percent)));
            }
        }
    }

    private string DescribeRecipe(FactoryRecipe recipe)
    {
        var inputs = string.Join(" + ", recipe.Inputs.Select(i => $"{i.Value} {GetKeyName(i.Key)}"));
        return $"{inputs} → {recipe.Amount} {GetKeyName(recipe.Output)}";
    }

    private void OnCrafterVerbs(EntityUid uid, FactoryCrafterComponent crafter, GetVerbsEvent<AlternativeVerb> args)
    {
        if (!args.CanAccess || !args.CanInteract || crafter.Recipes.Count <= 1)
            return;

        var user = args.User;
        args.Verbs.Add(new AlternativeVerb
        {
            Category = RecipeCategory,
            Text = Loc.GetString("factory-crafter-verb-auto"),
            Disabled = crafter.SelectedRecipe == null,
            Priority = 10,
            Act = () => SelectRecipe(uid, crafter, null, user),
        });

        for (var i = 0; i < crafter.Recipes.Count; i++)
        {
            var index = i;
            args.Verbs.Add(new AlternativeVerb
            {
                Category = RecipeCategory,
                Text = DescribeRecipe(crafter.Recipes[i]),
                Disabled = crafter.SelectedRecipe == i,
                Priority = -i,
                Act = () => SelectRecipe(uid, crafter, index, user),
            });
        }
    }

    private static readonly VerbCategory RecipeCategory =
        new("factory-crafter-verb-category", "/Textures/Interface/VerbIcons/settings.svg.192dpi.png");

    private void SelectRecipe(EntityUid uid, FactoryCrafterComponent crafter, int? index, EntityUid user)
    {
        crafter.SelectedRecipe = index;
        _popup.PopupEntity(index == null
            ? Loc.GetString("factory-crafter-verb-auto")
            : Loc.GetString("factory-crafter-selected", ("recipe", DescribeRecipe(crafter.Recipes[index.Value]))), uid, user);
    }

    #endregion

    #region Item turret

    /// <summary>
    /// Turns as much of <paramref name="item"/> into shots as fits.
    /// </summary>
    /// <returns>How many units of the item were used.</returns>
    private int TryLoadTurret(EntityUid uid, FactoryItemTurretComponent turret, EntityUid item)
    {
        if (GetItemKey(item) is not { } key
            || !turret.Ammo.TryGetValue(key, out var ammo)
            || !TryComp<BasicEntityAmmoProviderComponent>(uid, out var provider))
            return 0;

        var count = provider.Count ?? 0;

        // One kind of ammo at a time, like a single Mindustry ammo slot.
        if (count > 0 && provider.Proto != ammo.Projectile.Id)
            return 0;

        var room = (turret.MaxShots - count) / Math.Max(1, ammo.Shots);
        if (room <= 0)
            return 0;

        int used;
        if (TryComp<StackComponent>(item, out var stack))
        {
            used = Math.Min(room, stack.Count);
            _stack.Use(item, used, stack);
        }
        else
        {
            used = 1;
            QueueDel(item);
        }

        provider.Proto = ammo.Projectile;
        _gun.UpdateBasicEntityAmmoCount(uid, count + used * ammo.Shots, provider);
        return used;
    }

    private void OnTurretInteractUsing(EntityUid uid, FactoryItemTurretComponent turret, InteractUsingEvent args)
    {
        if (args.Handled)
            return;

        var used = TryLoadTurret(uid, turret, args.Used);
        if (used <= 0)
        {
            _popup.PopupEntity(Loc.GetString("factory-turret-rejected"), uid, args.User);
            return;
        }

        args.Handled = true;
        _popup.PopupEntity(Loc.GetString("factory-crafter-inserted", ("amount", used)), uid, args.User);
    }

    private void OnTurretExamined(EntityUid uid, FactoryItemTurretComponent turret, ExaminedEvent args)
    {
        if (!args.IsInDetailsRange)
            return;

        using (args.PushGroup(nameof(FactoryItemTurretComponent)))
        {
            var ammo = string.Join(", ", turret.Ammo.Select(a =>
                Loc.GetString("factory-turret-ammo-entry", ("item", GetKeyName(a.Key)), ("shots", a.Value.Shots))));
            args.PushMarkup(Loc.GetString("factory-turret-ammo-list", ("ammo", ammo)));

            var count = CompOrNull<BasicEntityAmmoProviderComponent>(uid)?.Count ?? 0;
            args.PushMarkup(Loc.GetString("factory-turret-shots", ("count", count), ("max", turret.MaxShots)));
        }
    }

    #endregion

    #region Collector

    private void CollectorIntake(EntityUid uid, StorageComponent storage, TransformComponent xform)
    {
        foreach (var item in GetLooseItemsOnTile(uid, xform))
        {
            _storage.Insert(uid, item, out _, storageComp: storage, playSound: false);
        }
    }

    #endregion

    #region Drill

    private void UpdateDrill(EntityUid uid, FactoryDrillComponent drill, TransformComponent xform, float frameTime)
    {
        if (!xform.Anchored || !_power.IsPowered(uid))
        {
            SetWorking(uid, false);
            return;
        }

        drill.RescanIn -= frameTime;
        if (drill.RescanIn <= 0f)
        {
            ScanVeins(drill, xform);
            drill.RescanIn = 5f;
        }

        if (drill.CurrentOre == null || drill.VeinCount <= 0)
        {
            drill.Progress = 0f;
            SetWorking(uid, false);
            return;
        }

        var time = Math.Max(drill.MinTime, drill.BaseTime / drill.VeinCount);
        if (drill.Progress < time)
        {
            drill.Progress += frameTime;
            SetWorking(uid, true);
            return;
        }

        var output = GetOutputCoordinates(xform);
        if (CountItemsAt(output) >= drill.MaxOutputPile)
        {
            SetWorking(uid, false);
            return;
        }

        if (!_proto.TryIndex<OrePrototype>(drill.CurrentOre, out var ore) || ore.OreEntity == null)
        {
            drill.CurrentOre = null;
            return;
        }

        SpawnProduct(ore.OreEntity.Value, 1, output);
        drill.Progress = 0f;
    }

    /// <summary>
    /// Finds the most common ore in the anchored rocks around the drill.
    /// </summary>
    private void ScanVeins(FactoryDrillComponent drill, TransformComponent xform)
    {
        drill.CurrentOre = null;
        drill.VeinCount = 0;

        if (!TryComp<MapGridComponent>(xform.GridUid, out var grid))
            return;

        var gridUid = xform.GridUid.Value;
        var center = _map.TileIndicesFor(gridUid, grid, xform.Coordinates);
        var counts = new Dictionary<string, int>();

        for (var x = -drill.Range; x <= drill.Range; x++)
        {
            for (var y = -drill.Range; y <= drill.Range; y++)
            {
                if (x == 0 && y == 0)
                    continue;

                var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, center + new Vector2i(x, y));
                while (anchored.MoveNext(out var ent))
                {
                    if (TryComp<OreVeinComponent>(ent, out var vein) && vein.CurrentOre is { } ore)
                        counts[ore] = counts.GetValueOrDefault(ore) + 1;
                }
            }
        }

        if (counts.Count == 0)
            return;

        var best = counts.MaxBy(c => c.Value);
        drill.CurrentOre = best.Key;
        drill.VeinCount = best.Value;
    }

    private void OnDrillExamined(EntityUid uid, FactoryDrillComponent drill, ExaminedEvent args)
    {
        if (!args.IsInDetailsRange)
            return;

        using (args.PushGroup(nameof(FactoryDrillComponent)))
        {
            args.PushMarkup(Loc.GetString("factory-output-direction"));

            if (drill.CurrentOre != null && _proto.TryIndex<OrePrototype>(drill.CurrentOre, out var ore) && ore.OreEntity != null)
            {
                var time = Math.Max(drill.MinTime, drill.BaseTime / drill.VeinCount);
                args.PushMarkup(Loc.GetString("factory-drill-mining",
                    ("ore", GetKeyName(ore.OreEntity.Value)), ("veins", drill.VeinCount), ("time", MathF.Round(time, 1))));
            }
            else
            {
                args.PushMarkup(Loc.GetString("factory-drill-no-ore"));
            }
        }
    }

    #endregion

    #region Unloader

    private void UpdateUnloader(EntityUid uid, FactoryUnloaderComponent unloader, TransformComponent xform, float frameTime)
    {
        if (!xform.Anchored || !_power.IsPowered(uid))
        {
            SetWorking(uid, false);
            return;
        }

        unloader.Progress += frameTime;
        if (unloader.Progress < unloader.Interval)
            return;

        unloader.Progress = 0f;

        var output = GetOutputCoordinates(xform);
        if (CountItemsAt(output) >= unloader.MaxOutputPile)
        {
            SetWorking(uid, false);
            return;
        }

        var container = GetSourceContainer(xform);
        if (container == null)
        {
            SetWorking(uid, false);
            return;
        }

        foreach (var item in container.ContainedEntities)
        {
            if (unloader.Filter != null && GetItemKey(item) != unloader.Filter)
                continue;

            if (_container.Remove(item, container, destination: output))
            {
                SetWorking(uid, true);
                return;
            }
        }

        SetWorking(uid, false);
    }

    /// <summary>
    /// The storage of an entity on the tile behind the unloader: a Storage grid (drill hoppers,
    /// collectors, a bag on the floor) or a closed crate/locker. Crates don't need to be anchored.
    /// </summary>
    private BaseContainer? GetSourceContainer(TransformComponent xform)
    {
        var behind = _transform.ToMapCoordinates(xform.Coordinates.Offset(-GetFacing(xform)));
        _sources.Clear();
        _lookup.GetEntitiesIntersecting(behind.MapId,
            Box2.CenteredAround(behind.Position, new Vector2(IntakeHalfSize * 2)),
            _sources,
            LookupFlags.Static | LookupFlags.Dynamic);

        foreach (var ent in _sources)
        {
            if (_container.IsEntityInContainer(ent))
                continue;

            if (TryComp<StorageComponent>(ent, out var storage) && storage.Container.ContainedEntities.Count > 0)
                return storage.Container;

            if (TryComp<EntityStorageComponent>(ent, out var entityStorage)
                && !entityStorage.Open
                && entityStorage.Contents.ContainedEntities.Count > 0)
                return entityStorage.Contents;
        }

        return null;
    }

    private void OnUnloaderExamined(EntityUid uid, FactoryUnloaderComponent unloader, ExaminedEvent args)
    {
        if (!args.IsInDetailsRange)
            return;

        using (args.PushGroup(nameof(FactoryUnloaderComponent)))
        {
            args.PushMarkup(Loc.GetString("factory-output-direction"));
            args.PushMarkup(unloader.Filter == null
                ? Loc.GetString("factory-unloader-filter-none")
                : Loc.GetString("factory-unloader-filter", ("item", GetKeyName(unloader.Filter))));
        }
    }

    private void OnUnloaderVerbs(EntityUid uid, FactoryUnloaderComponent unloader, GetVerbsEvent<AlternativeVerb> args)
    {
        if (!args.CanAccess || !args.CanInteract)
            return;

        var user = args.User;
        args.Verbs.Add(new AlternativeVerb
        {
            Category = FilterCategory,
            Text = Loc.GetString("factory-unloader-verb-any"),
            Disabled = unloader.Filter == null,
            Priority = 10,
            Act = () => SetFilter(uid, unloader, null, user),
        });

        if (!TryComp(uid, out TransformComponent? xform) || GetSourceContainer(xform) is not { } container)
            return;

        var keys = new HashSet<string>();
        foreach (var item in container.ContainedEntities)
        {
            if (GetItemKey(item) is { } key)
                keys.Add(key);
        }

        foreach (var key in keys)
        {
            args.Verbs.Add(new AlternativeVerb
            {
                Category = FilterCategory,
                Text = GetKeyName(key),
                Disabled = unloader.Filter == key,
                Act = () => SetFilter(uid, unloader, key, user),
            });
        }
    }

    private static readonly VerbCategory FilterCategory =
        new("factory-unloader-verb-category", "/Textures/Interface/VerbIcons/settings.svg.192dpi.png");

    private void SetFilter(EntityUid uid, FactoryUnloaderComponent unloader, string? filter, EntityUid user)
    {
        unloader.Filter = filter;
        _popup.PopupEntity(filter == null
            ? Loc.GetString("factory-unloader-filter-none")
            : Loc.GetString("factory-unloader-filter", ("item", GetKeyName(filter))), uid, user);
    }

    #endregion

    #region Helpers

    /// <summary>
    /// The direction the machine's arrow points to, in the grid's frame. Angle zero faces south,
    /// like every other rotatable SS14 sprite.
    /// </summary>
    private static Vector2 GetFacing(TransformComponent xform)
    {
        var dir = xform.LocalRotation.GetCardinalDir().ToVec();
        return new Vector2(MathF.Round(dir.X), MathF.Round(dir.Y));
    }

    private static EntityCoordinates GetOutputCoordinates(TransformComponent xform)
    {
        return xform.Coordinates.Offset(GetFacing(xform));
    }

    private int CountItemsAt(EntityCoordinates coordinates)
    {
        var mapCoords = _transform.ToMapCoordinates(coordinates);
        _items.Clear();
        _lookup.GetEntitiesIntersecting(mapCoords.MapId,
            Box2.CenteredAround(mapCoords.Position, new Vector2(IntakeHalfSize * 2)),
            _items,
            LookupFlags.Dynamic | LookupFlags.Sundries);
        return _items.Count;
    }

    /// <summary>
    /// Items lying on the machine's tile, not held, not inside anything and not anchored.
    /// </summary>
    private List<EntityUid> GetLooseItemsOnTile(EntityUid uid, TransformComponent xform)
    {
        var mapCoords = _transform.GetMapCoordinates(uid, xform);
        _items.Clear();
        _lookup.GetEntitiesIntersecting(mapCoords.MapId,
            Box2.CenteredAround(mapCoords.Position, new Vector2(IntakeHalfSize * 2)),
            _items,
            LookupFlags.Dynamic | LookupFlags.Sundries);

        var result = new List<EntityUid>(_items.Count);
        foreach (var (item, _) in _items)
        {
            if (item == uid || Transform(item).Anchored || _container.IsEntityInContainer(item))
                continue;

            result.Add(item);
        }

        return result;
    }

    /// <summary>
    /// Recipes and filters name stackable items by stack type (so any stack size matches)
    /// and anything else by prototype id.
    /// </summary>
    private string? GetItemKey(EntityUid item)
    {
        if (TryComp<StackComponent>(item, out var stack))
            return stack.StackTypeId;

        return MetaData(item).EntityPrototype?.ID;
    }

    private string GetKeyName(string key)
    {
        if (_proto.TryIndex<StackPrototype>(key, out var stack))
            return Loc.GetString(stack.Name);

        if (_proto.TryIndex<EntityPrototype>(key, out var entity))
            return entity.Name;

        return key;
    }

    private void SpawnProduct(EntProtoId proto, int amount, EntityCoordinates coordinates)
    {
        if (_proto.Index(proto).TryGetComponent<StackComponent>(out _, Factory))
        {
            _stack.SpawnMultiple(proto, amount, coordinates);
            return;
        }

        for (var i = 0; i < amount; i++)
        {
            SpawnAtPosition(proto, coordinates);
        }
    }

    private void SetWorking(EntityUid uid, bool working)
    {
        _appearance.SetData(uid, FactoryVisuals.Working, working);

        if (TryComp<AmbientSoundComponent>(uid, out var ambience) && ambience.Enabled != working)
            _ambient.SetAmbience(uid, working, ambience);
    }

    #endregion
}
