using System.Linq;
using System.Numerics;
using Content.Shared._StarHorizon.Expedition;
using Content.Server.Salvage;
using Content.Server.Salvage.Expeditions;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Events;
using Content.Server.Shuttles.Systems;
using Content.Shared.Mobs.Components;
using Content.Shared.Shuttles.Components;
using Robust.Server.GameObjects;
using Robust.Shared.Containers;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Random;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Server._StarHorizon.Expedition;

/// <summary>
/// Эвакуация с планетной экспедиции: за несколько минут до конца объявляется возвращение на шаттлы, в конце шаттлы
/// игроков улетают сами (<see cref="SalvageSystem"/>), у тех, кто на борту, играет победная музыка. Здесь же разбитый
/// шаттл задания «Ремонт шаттла»: падает в центр комплекса в начале, после обороны улетает без людей и удаляется.
/// </summary>
public sealed class ExpeditionExtractionSystem : EntitySystem
{
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly IRobustRandom _random = default!;
    [Dependency] private readonly SalvageSystem _salvage = default!;
    [Dependency] private readonly ShuttleSystem _shuttle = default!;
    [Dependency] private readonly MapLoaderSystem _loader = default!;
    [Dependency] private readonly MapSystem _map = default!;
    [Dependency] private readonly TransformSystem _xform = default!;
    [Dependency] private readonly SharedContainerSystem _container = default!;
    [Dependency] private readonly ExpeditionTileSystem _tiles = default!;

    /// <summary>Разбитый шаттл задания ремонта.</summary>
    public static readonly ResPath ShuttlePath = new("/Maps/_Horizon/Shuttles/Bus/expedition.yml");

    private TimeSpan _nextUpdate;

    public override void Initialize()
    {
        SubscribeLocalEvent<ExpeditionExtractionComponent, ComponentShutdown>(OnExpeditionShutdown);
        SubscribeLocalEvent<FTLCompletedEvent>(OnFTLCompleted);
        SubscribeLocalEvent<FTLStartedEvent>(OnFTLStarted);
        SubscribeLocalEvent<CrashedShuttleComponent, ComponentShutdown>(OnShuttleShutdown);
        SubscribeLocalEvent<CrashedShuttleComponent, ConsoleFTLAttemptEvent>(OnFTLAttempt);
    }

    public override void Update(float frameTime)
    {
        if (_timing.CurTime < _nextUpdate)
            return;
        _nextUpdate = _timing.CurTime + TimeSpan.FromSeconds(1);

        var query = EntityQueryEnumerator<SalvageExpeditionComponent>();
        while (query.MoveNext(out var uid, out var expedition))
        {
            if (!expedition.Planet.IsValid())
                continue;

            var extraction = EnsureComp<ExpeditionExtractionComponent>(uid);
            UpdateExpedition((uid, extraction), expedition);
        }

        // Победная музыка играет, пока шаттл не прилетел и ещё немного после.
        var returning = EntityQueryEnumerator<ReturningShuttleComponent>();
        while (returning.MoveNext(out var shuttle, out var comp))
        {
            if (comp.ClearAt is { } at && _timing.CurTime >= at)
            {
                RemComp<ReturningShuttleComponent>(shuttle);
                RemComp<ExtractionShuttleMarkerComponent>(shuttle);
            }
        }
    }

    private void UpdateExpedition(Entity<ExpeditionExtractionComponent> ent, SalvageExpeditionComponent expedition)
    {
        var remaining = expedition.EndTime - _timing.CurTime;
        var comp = ent.Comp;

        // Задание «Ремонт шаттла»: шаттл разбитым садится сразу, в начале задания.
        if (!comp.CrashedSent && HasComp<SalvageRepairExpeditionComponent>(ent))
            SendCrashedShuttle(ent, expedition);

        if (!comp.Called && remaining < comp.ArriveBefore)
        {
            comp.Called = true;
            var state = EnsureComp<ExpeditionExtractionStateComponent>(ent.Owner);
            state.Active = true;
            Dirty(ent.Owner, state);
            _salvage.Announce(ent.Owner, Loc.GetString("expedition-extraction-return",
                ("minutes", (int) Math.Round(comp.ArriveBefore.TotalMinutes))));
        }
    }

    #region Player shuttles

    /// <summary>
    /// Шаттл игроков ушёл в БСС с экспедиции: экипаж больше не нужен. Если это вылет в конце экспедиции, у тех, кто
    /// на борту, играет победная музыка.
    /// </summary>
    private void OnFTLStarted(ref FTLStartedEvent args)
    {
        if (TryComp<CrashedShuttleComponent>(args.Entity, out var crashed))
        {
            if (crashed.Departed)
                OnCrashedShuttleLeft((args.Entity, crashed));
            return;
        }

        if (!TryComp<SalvageExpeditionComponent>(args.FromMapUid, out var expedition)
            || !RemComp<ExpeditionShuttleComponent>(args.Entity))
        {
            return;
        }

        // Автовылет SalvageSystem начинается за время разгона до конца экспедиции.
        var remaining = expedition.EndTime - _timing.CurTime;
        if (remaining > TimeSpan.FromSeconds(_shuttle.DefaultStartupTime + 2))
            return;

        EnsureComp<ReturningShuttleComponent>(args.Entity);
        var marker = EnsureComp<ExtractionShuttleMarkerComponent>(args.Entity);
        marker.Departed = true;
        Dirty(args.Entity, marker);
    }

    private void OnFTLCompleted(ref FTLCompletedEvent args)
    {
        if (TryComp<ReturningShuttleComponent>(args.Entity, out var returning) && returning.ClearAt == null
            && !HasComp<SalvageExpeditionComponent>(args.MapUid))
        {
            returning.ClearAt = _timing.CurTime + returning.ClearAfter;
            return;
        }

        if (TryComp<CrashedShuttleComponent>(args.Entity, out var crashed) && !crashed.Departed)
            crashed.Arrived = true;
    }

    #endregion

    #region Crashed shuttle

    /// <summary>Задание «Ремонт шаттла»: разбитый шаттл падает серединой на центр комплекса.</summary>
    private void SendCrashedShuttle(Entity<ExpeditionExtractionComponent> ent, SalvageExpeditionComponent expedition)
    {
        // Даже если не получилось, второй раз не пытаемся.
        ent.Comp.CrashedSent = true;

        var options = new DeserializationOptions { InitializeMaps = true };
        if (!_loader.TryLoadGrid(ShuttlePath, out _, out var grid, options))
        {
            Log.Error($"Could not load crashed shuttle {ShuttlePath}");
            return;
        }

        var shuttle = grid.Value.Owner;
        ent.Comp.Shuttle = shuttle;
        EnsureComp<ExpeditionBrokenShuttleComponent>(shuttle);
        EnsureComp<CrashedShuttleComponent>(shuttle).Expedition = ent.Owner;

        var landing = expedition.LandingCoordinates;
        ent.Comp.LandingPosition = landing;

        // Всё твёрдое на месте падения расчищается заранее (дыра от крушения).
        if (expedition.DungeonCenter is { } center && TryComp<MapGridComponent>(shuttle, out var shuttleGrid))
        {
            var bounds = shuttleGrid.LocalAABB;
            landing = center - bounds.Center;
            ent.Comp.LandingPosition = center;
            ClearCrashSite(ent.Owner, new Box2(landing + bounds.BottomLeft - Vector2.One, landing + bounds.TopRight + Vector2.One));
        }

        TryComp<ShuttleComponent>(shuttle, out var shuttleData);
        _shuttle.FTLToCoordinates(shuttle, shuttleData, new EntityCoordinates(ent.Owner, landing), Angle.Zero,
            _shuttle.DefaultStartupTime, _shuttle.DefaultTravelTime);

        var site = ent.Comp.LandingPosition ?? landing;
        _salvage.Announce(ent.Owner, Loc.GetString("expedition-repair-incoming", ("x", (int) site.X), ("y", (int) site.Y)));
    }

    /// <summary>
    /// Место падения разбитого шаттла: стены, двери, машины, порода и прочее твёрдое на клетках планеты в этой области
    /// удаляются (консоли с данными не трогаем).
    /// </summary>
    private void ClearCrashSite(EntityUid map, Box2 area)
    {
        if (!TryComp<MapGridComponent>(map, out var grid))
            return;

        foreach (var tile in _map.GetTilesIntersecting(map, grid, area, false))
        {
            foreach (var anchored in _map.GetAnchoredEntities(map, grid, tile.GridIndices).ToArray())
            {
                if (HasComp<ExpeditionRepairPointComponent>(anchored))
                    continue;

                if (HasComp<Content.Server.Gatherable.Components.GatherableComponent>(anchored)
                    || TryComp<PhysicsComponent>(anchored, out var body) && body.CanCollide && body.Hard)
                {
                    QueueDel(anchored);
                }
            }
        }
    }

    /// <summary>
    /// Оборона закончилась: разбитый шаттл уходит в БСС без людей (все, кто на нём, высаживаются рядом) и пропадает.
    /// </summary>
    public void ReleaseCrashedShuttle(EntityUid map)
    {
        if (!TryComp<ExpeditionExtractionComponent>(map, out var extraction)
            || extraction.Shuttle is not { } shuttle
            || !TryComp<CrashedShuttleComponent>(shuttle, out var crashed)
            || crashed.Departed)
        {
            return;
        }

        crashed.Departed = true;
        EjectMobs(shuttle, map);

        var target = DepartTarget(map, extraction);
        if (target == null)
        {
            QueueDel(shuttle);
            return;
        }

        TryComp<ShuttleComponent>(shuttle, out var shuttleData);
        _shuttle.FTLToCoordinates(shuttle, shuttleData, target.Value, Angle.Zero,
            _shuttle.DefaultStartupTime, _shuttle.DefaultTravelTime);
        _salvage.Announce(map, Loc.GetString("expedition-repair-departing"));
    }

    /// <summary>Куда уходит разбитый шаттл: в космос у планеты (его всё равно удалят, как только он уйдёт в БСС).</summary>
    private EntityCoordinates? DepartTarget(EntityUid map, ExpeditionExtractionComponent extraction)
    {
        if (!TryComp<SalvageExpeditionComponent>(map, out var expedition)
            || !TryComp<TransformComponent>(expedition.Planet, out var planetXform)
            || planetXform.MapUid is not { } spaceMap)
        {
            return null;
        }

        var planetPos = _xform.GetWorldPosition(planetXform);
        return new EntityCoordinates(spaceMap, planetPos + _random.NextAngle().ToVec() * extraction.PlanetDistance);
    }

    /// <summary>Шаттл ушёл в БСС: кто успел забежать на борт во время разгона, возвращается на планету, шаттл удаляется.</summary>
    private void OnCrashedShuttleLeft(Entity<CrashedShuttleComponent> ent)
    {
        if (Exists(ent.Comp.Expedition))
            EjectMobs(ent.Owner, ent.Comp.Expedition);

        QueueDel(ent.Owner);
    }

    /// <summary>Все существа на шаттле переносятся на свободные клетки планеты рядом с ним.</summary>
    private void EjectMobs(EntityUid shuttle, EntityUid map)
    {
        var mobs = new List<EntityUid>();
        var query = EntityQueryEnumerator<MobStateComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            if (xform.GridUid == shuttle)
                mobs.Add(uid);
        }

        if (mobs.Count == 0 || !TryComp<MapGridComponent>(map, out var mapGrid) || !TryComp<MapGridComponent>(shuttle, out var shuttleGrid))
            return;

        var matrix = _xform.GetWorldMatrix(shuttle);
        var bounds = matrix.TransformBox(shuttleGrid.LocalAABB);
        var radius = MathF.Max(bounds.Width, bounds.Height) / 2f + 8f;
        var (covered, _) = _tiles.OtherGrids(map, mapGrid, bounds.Center, radius, passDoors: true);

        // Свободные клетки планеты вокруг шаттла (не под ним).
        var free = new List<Vector2>();
        var area = bounds.Enlarged(6f);
        foreach (var tile in _map.GetTilesIntersecting(map, mapGrid, area, false))
        {
            if (covered.Contains(tile.GridIndices) || !_tiles.IsOpen(map, mapGrid, tile.GridIndices))
                continue;

            free.Add(_map.TileCenterToVector((map, mapGrid), tile.GridIndices));
        }

        foreach (var mob in mobs)
        {
            var pos = _xform.GetWorldPosition(mob);
            var target = free.Count > 0
                ? free.MinBy(p => (p - pos).LengthSquared())
                : bounds.Center + new Vector2(0, bounds.Height / 2f + 2f);

            if (_container.IsEntityInContainer(mob))
                _container.TryRemoveFromContainer(mob, true);

            _xform.SetCoordinates(mob, new EntityCoordinates(map, target));
            _xform.AttachToGridOrMap(mob);
        }
    }

    /// <summary>
    /// Разбитый шаттл никуда не прыгает с консоли или командой: он улетает сам после обороны (этот вылет идёт мимо
    /// проверки). Просто не даём прыгнуть, без своего сообщения.
    /// </summary>
    private void OnFTLAttempt(Entity<CrashedShuttleComponent> ent, ref ConsoleFTLAttemptEvent args)
    {
        if (args.Cancelled)
            return;

        args.Cancelled = true;
        args.Reason = string.Empty;
    }

    private void OnShuttleShutdown(Entity<CrashedShuttleComponent> ent, ref ComponentShutdown args)
    {
        if (Exists(ent.Comp.Expedition) && TryComp<ExpeditionExtractionComponent>(ent.Comp.Expedition, out var extraction)
            && extraction.Shuttle == ent.Owner)
            extraction.Shuttle = null;
    }

    /// <summary>Карта экспедиции закрылась, а разбитый шаттл ещё на ней: удаляем.</summary>
    private void OnExpeditionShutdown(Entity<ExpeditionExtractionComponent> ent, ref ComponentShutdown args)
    {
        if (ent.Comp.Shuttle is { } shuttle && Exists(shuttle))
            QueueDel(shuttle);
    }

    #endregion
}
