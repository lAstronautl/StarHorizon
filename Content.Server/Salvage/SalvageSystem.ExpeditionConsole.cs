using System.Numerics;
using Content.Shared.Procedural;
using Content.Shared.Salvage.Expeditions;
using Content.Shared.Salvage.Expeditions.Modifiers; // Horizon
using Content.Shared.Dataset;
using Robust.Shared.Prototypes;
using Content.Server.Salvage.Expeditions; // Frontier
using Content.Server.Shuttles.Components;
using Content.Server._Horizon.SpaceHazards; // Horizon
using Content.Shared._Horizon.SpaceHazards; // Horizon
using Content.Shared.Popups; // Frontier
using Content.Shared.Shuttles.Components;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.Salvage;

public sealed partial class SalvageSystem
{
    public static readonly EntProtoId CoordinatesDisk = "CoordinatesDisk";
    public static readonly ProtoId<LocalizedDatasetPrototype> PlanetNames = "NamesBorer";

    /// <summary>Меньше этого времени до закрытия экспедиции лететь на неё уже поздно.</summary>
    public static readonly TimeSpan PlanetMinTimeLeft = TimeSpan.FromMinutes(5);

    /// <summary>Сколько времени шаттл разгоняется перед прыжком на экспедицию.</summary>
    private const float ExpeditionFTLStartup = 5.5f;

    [Dependency] private readonly SharedPopupSystem _popupSystem = default!; // Frontier
    [Dependency] private readonly ExpeditionPlanetSystem _expeditionPlanets = default!; // Horizon

    /// <summary>Шаттлы, которые ждут, пока построится экспедиция планеты, чтобы прыгнуть на неё.</summary>
    private readonly Dictionary<EntityUid, HashSet<EntityUid>> _waitingShuttles = new();

    private TimeSpan _nextConsoleRefresh;

    // Консоль экспедиций на шаттле: у планеты можно улететь на её экспедицию (одна общая на планету).

    private void OnSalvageConsoleInit(Entity<SalvageExpeditionConsoleComponent> console, ref ComponentInit args)
    {
        UpdateConsole(console);
    }

    private void OnSalvageConsoleParent(Entity<SalvageExpeditionConsoleComponent> console, ref EntParentChangedMessage args)
    {
        UpdateConsole(console);
    }

    private void OnSalvageConsoleOpened(Entity<SalvageExpeditionConsoleComponent> console, ref BoundUIOpenedEvent args)
    {
        UpdateConsole(console);
    }

    /// <summary>«Лететь»: шаттл консоли прыгает на экспедицию планеты, рядом с которой стоит; если она не идёт, запускается.</summary>
    private void OnSalvageFlyMessage(Entity<SalvageExpeditionConsoleComponent> console, ref SalvageExpeditionFlyMessage args)
    {
        if (!TryGetEntity(args.Planet, out var planetUid)
            || !TryComp<ExpeditionPlanetComponent>(planetUid, out var planet)
            || !_expeditionPlanets.TryGetPlanetNear(console, out var near)
            || near.Owner != planetUid)
        {
            Deny(console, "salvage-expedition-fly-no-planet");
            return;
        }

        if (GetConsoleShuttle(console) is not { } shuttle)
        {
            Deny(console, "salvage-expedition-fly-no-shuttle");
            return;
        }

        if (HasComp<FTLComponent>(shuttle))
        {
            Deny(console, "shuttle-ftl-recharge");
            return;
        }

        if (planet.EndTime - _timing.CurTime < PlanetMinTimeLeft)
        {
            Deny(console, "salvage-expedition-fly-closing");
            return;
        }

        var entity = (planetUid.Value, planet);
        if (!StartPlanetExpedition(entity) || planet.ExpeditionMap is not { } map)
        {
            Deny(console, "salvage-expedition-fly-closing");
            return;
        }

        if (planet.Status == PlanetExpeditionStatus.Active)
        {
            FlyToExpedition(shuttle, map);
        }
        else
        {
            // Карта ещё строится: шаттл прыгнет, как только она будет готова.
            if (!_waitingShuttles.TryGetValue(planetUid.Value, out var waiting))
                _waitingShuttles[planetUid.Value] = waiting = new HashSet<EntityUid>();
            waiting.Add(shuttle);
            _popupSystem.PopupEntity(Loc.GetString("salvage-expedition-fly-preparing"), console, PopupType.Medium);
        }

        RefreshConsoles();
    }

    private void Deny(Entity<SalvageExpeditionConsoleComponent> console, string reason)
    {
        PlayDenySound(console);
        _popupSystem.PopupEntity(Loc.GetString(reason), console, PopupType.MediumCaution);
        UpdateConsole(console);
    }

    /// <summary>Шаттл, на котором стоит консоль (null, если консоль не на шаттле).</summary>
    private EntityUid? GetConsoleShuttle(EntityUid console)
    {
        return Transform(console).GridUid is { } grid && HasComp<ShuttleComponent>(grid) && !HasComp<MapComponent>(grid)
            ? grid
            : null;
    }

    /// <summary>Экспедиция построилась: ждущие шаттлы прыгают на неё.</summary>
    private void FlyWaitingShuttles(EntityUid planet, EntityUid? map)
    {
        if (!_waitingShuttles.Remove(planet, out var shuttles) || map == null)
            return;

        foreach (var shuttle in shuttles)
        {
            if (!TerminatingOrDeleted(shuttle) && !HasComp<FTLComponent>(shuttle))
                FlyToExpedition(shuttle, map.Value);
        }
    }

    /// <summary>Прыжок шаттла на карту экспедиции: рядом с комплексом, не на другие шаттлы.</summary>
    public void FlyToExpedition(EntityUid shuttle, EntityUid map)
    {
        if (!TryComp<ShuttleComponent>(shuttle, out var shuttleComp)
            || !TryComp<SalvageExpeditionComponent>(map, out var expedition))
        {
            return;
        }

        var coords = PickShuttleLanding(shuttle, map, expedition);
        _shuttle.FTLToCoordinates(shuttle, shuttleComp, new EntityCoordinates(map, coords), Angle.Zero,
            ExpeditionFTLStartup, TravelTime);
    }

    /// <summary>
    /// Куда поставить начало координат шаттла: рядом с местом посадки экспедиции, со стороны от комплекса. Если там
    /// уже стоит другой шаттл, сдвигаемся вбок, пока не найдём свободное место.
    /// </summary>
    private Vector2 PickShuttleLanding(EntityUid shuttle, EntityUid map, SalvageExpeditionComponent expedition)
    {
        var box = TryComp<MapGridComponent>(shuttle, out var grid) ? grid.LocalAABB : new Box2(-1, -1, 1, 1);
        var landing = expedition.LandingCoordinates;
        var dungeon = expedition.DungeonCenter ?? expedition.DungeonLocation;

        var away = landing - dungeon;
        away = away.LengthSquared() > 0.01f ? Vector2.Normalize(away) : new Vector2(0, -1);
        var side = new Vector2(-away.Y, away.X);
        var size = MathF.Max(box.Width, box.Height);
        var step = size + 4f;

        // Чужие гриды на карте (кроме самой планеты и этого шаттла).
        var others = new List<Box2>();
        var query = AllEntityQuery<MapGridComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var otherGrid, out var xform))
        {
            if (uid == map || uid == shuttle || xform.MapUid != map)
                continue;

            others.Add(_transform.GetWorldMatrix(uid).TransformBox(otherGrid.LocalAABB));
        }

        for (var i = 0; i < 16; i++)
        {
            // 0, +1, -1, +2, -2...
            var k = (i + 1) / 2 * (i % 2 == 0 ? -1 : 1);
            var center = landing + away * (size / 2f + 2f) + side * (k * step);
            var area = Box2.CenteredAround(center, box.Size + new Vector2(4f, 4f));
            if (others.Exists(o => o.Intersects(area)))
                continue;

            return (center - box.Center).Rounded();
        }

        return (landing + away * (size / 2f + 2f) - box.Center).Rounded();
    }

    private void UpdateConsole(Entity<SalvageExpeditionConsoleComponent> console)
    {
        _ui.SetUiState(console.Owner, SalvageConsoleUiKey.Expedition, BuildConsoleState(console));
    }

    /// <summary>Экспедиция каждой планеты и что может шаттл этой консоли.</summary>
    public SalvageExpeditionConsoleState BuildConsoleState(EntityUid? console = null)
    {
        var state = new SalvageExpeditionConsoleState(GetPlanetInfos());
        if (console == null)
            return state;

        if (_expeditionPlanets.TryGetPlanetNear(console.Value, out var planet))
            state.NearPlanet = GetNetEntity(planet.Owner);

        if (GetConsoleShuttle(console.Value) is { } shuttle)
        {
            state.ShuttleReady = !HasComp<FTLComponent>(shuttle);
            foreach (var waiting in _waitingShuttles.Values)
            {
                if (waiting.Contains(shuttle))
                    state.Waiting = true;
            }
        }

        return state;
    }

    /// <summary>Все планеты с их экспедициями (для консоли экспедиций), по названию.</summary>
    public List<PlanetExpeditionInfo> GetPlanetInfos()
    {
        var result = new List<PlanetExpeditionInfo>();
        var query = EntityQueryEnumerator<ExpeditionPlanetComponent, MetaDataComponent>();
        while (query.MoveNext(out var uid, out var planet, out var meta))
        {
            if (EnsurePlanetMission((uid, planet)) is not { } mission)
                continue;

            result.Add(new PlanetExpeditionInfo(GetNetEntity(uid), meta.EntityName, planet.Status, mission, planet.EndTime));
        }

        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        return result;
    }

    /// <summary>A biome with dedicated difficulties (Ardonium wastes: Inferno) only offers those, every other biome offers the rest.</summary>
    private bool BiomeFitsDifficulty(string biomeId, string difficultyId)
    {
        if (_prototypeManager.TryIndex<SalvageBiomeModPrototype>(biomeId, out var biome) && biome.Difficulties is { Count: > 0 })
            return biome.Difficulties.Contains(difficultyId);

        foreach (var other in _prototypeManager.EnumeratePrototypes<SalvageBiomeModPrototype>())
        {
            if (other.Difficulties != null && other.Difficulties.Contains(difficultyId))
                return false;
        }

        return true;
    }

    /// <summary>Отправляет всем открытым консолям экспедиций свежее состояние (статус планеты изменился).</summary>
    public void RefreshConsoles()
    {
        var query = AllEntityQuery<SalvageExpeditionConsoleComponent>();
        while (query.MoveNext(out var uid, out var console))
        {
            if (_ui.IsUiOpen(uid, SalvageConsoleUiKey.Expedition))
                UpdateConsole((uid, console));
        }
    }

    private void PlayDenySound(Entity<SalvageExpeditionConsoleComponent> ent)
    {
        _audio.PlayPvs(_audio.ResolveSound(ent.Comp.ErrorSound), ent);
    }

    /// <summary>Шаттлы летают: открытые консоли раз в пару секунд узнают, у какой планеты они сейчас.</summary>
    private void UpdateConsoleRefresh()
    {
        if (_timing.CurTime < _nextConsoleRefresh)
            return;

        _nextConsoleRefresh = _timing.CurTime + TimeSpan.FromSeconds(2);
        RefreshConsoles();
    }
}
