using System.Numerics;
using Content.Server.Salvage.Expeditions;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Events;
using Content.Shared.Chat;
using Content.Shared.Humanoid;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared.Salvage.Expeditions;
using Content.Shared.Shuttles.Components;
using Content.Shared.Localizations;
using Content.Shared.Station.Components;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;
using Robust.Shared.Map; // Frontier
using Content.Server.GameTicking; // Frontier
using Content.Server._NF.Salvage.Expeditions.Structure; // Frontier
using Content.Server._NF.Salvage.Expeditions;
using Content.Shared.Salvage; // Frontier
using Content.Shared._StarHorizon.Expedition; // StarHorizon

namespace Content.Server.Salvage;

public sealed partial class SalvageSystem
{
    /*
     * Handles actively running a salvage expedition.
     */

    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private GameTicker _gameTicker = default!; // Frontier

    private void InitializeRunner()
    {
        SubscribeLocalEvent<FTLRequestEvent>(OnFTLRequest);
        SubscribeLocalEvent<FTLStartedEvent>(OnFTLStarted);
        SubscribeLocalEvent<FTLCompletedEvent>(OnFTLCompleted);
        SubscribeLocalEvent<ConsoleFTLAttemptEvent>(OnConsoleFTLAttempt);
    }

    private void OnConsoleFTLAttempt(ref ConsoleFTLAttemptEvent ev)
    {
        if (!TryComp(ev.Uid, out TransformComponent? xform) ||
            !TryComp<SalvageExpeditionComponent>(xform.MapUid, out var salvage))
        {
            return;
        }

        // StarHorizon: на планетную экспедицию летают несколько шаттлов. Шаттл ждёт только свой экипаж
        // (тех, кто прилетел на нём), а чужих не ждёт.
        HashSet<EntityUid>? crew = null;
        if (salvage.Planet.IsValid())
        {
            if (!TryComp<ExpeditionShuttleComponent>(ev.Uid, out var expeditionShuttle))
                return;
            crew = expeditionShuttle.Crew;
        }

        // TODO: This is terrible but need bluespace harnesses or something.
        var query = EntityQueryEnumerator<HumanoidAppearanceComponent, MobStateComponent, TransformComponent>();

        while (query.MoveNext(out var uid, out _, out var mobState, out var mobXform))
        {
            if (mobXform.MapUid != xform.MapUid)
                continue;

            if (crew != null && !crew.Contains(uid))
                continue;

            // Don't count unidentified humans (loot) or anyone you murdered so you can still maroon them once dead.
            if (_mobState.IsDead(uid, mobState))
                continue;

            // Okay they're on salvage, so are they on the shuttle.
            if (mobXform.GridUid != ev.Uid)
            {
                ev.Cancelled = true;
                ev.Reason = Loc.GetString("salvage-expedition-not-all-present");
                return;
            }
        }
    }

    /// <summary>
    /// Announces status updates to salvage crewmembers on the state of the expedition.
    /// </summary>
    public void Announce(EntityUid mapUid, string text, Filter? filter = null)
    {
        var mapId = Comp<MapComponent>(mapUid).MapId;

        // I love TComms and chat!!!
        _chat.ChatMessageToManyFiltered(
            filter ?? Filter.BroadcastMap(mapId),
            ChatChannel.Radio,
            text,
            text,
            _mapSystem.GetMapOrInvalid(mapId),
            false,
            true,
            null);
    }

    private void OnFTLRequest(ref FTLRequestEvent ev)
    {
        if (!HasComp<SalvageExpeditionComponent>(ev.MapUid) ||
            !TryComp<FTLDestinationComponent>(ev.MapUid, out var dest))
        {
            return;
        }

        // Only one shuttle can occupy an expedition.
        dest.Enabled = false;
        _shuttleConsoles.RefreshShuttleConsoles();
    }

    private void OnFTLCompleted(ref FTLCompletedEvent args)
    {
        if (!TryComp<SalvageExpeditionComponent>(args.MapUid, out var component))
            return;

        // StarHorizon: на планетную экспедицию шаттлы прилетают в разное время. Каждому прилетевшему шаттлу игроков
        // (не разбитому шаттлу задания) запоминаем экипаж и рассказываем о задании только его экипажу.
        Filter? filter = null;
        if (component.Planet.IsValid())
        {
            if (!HasComp<ShuttleComponent>(args.Entity) || HasComp<Content.Server._StarHorizon.Expedition.CrashedShuttleComponent>(args.Entity))
                return;

            var expeditionShuttle = EnsureComp<ExpeditionShuttleComponent>(args.Entity);
            expeditionShuttle.Crew.Clear();
            var crewQuery = EntityQueryEnumerator<HumanoidAppearanceComponent, MobStateComponent, TransformComponent>();
            while (crewQuery.MoveNext(out var crewUid, out _, out _, out var crewXform))
            {
                if (crewXform.GridUid == args.Entity)
                    expeditionShuttle.Crew.Add(crewUid);
            }
            Dirty(args.Entity, expeditionShuttle);

            var arrived = args.Entity;
            filter = Filter.Empty().AddWhere(session =>
                session.AttachedEntity is { } attached && Transform(attached).GridUid == arrived);
        }
        // Someone FTLd there so start announcement
        else if (component.Stage != ExpeditionStage.Added)
        {
            return;
        }

        var isInferno = component.MissionParams.Difficulty == "Inferno";
        var countdownMinutesKey = isInferno ? "salvage-expedition-inferno-countdown-minutes" : "salvage-expedition-announcement-countdown-minutes";
        Announce(args.MapUid, Loc.GetString(countdownMinutesKey, ("duration", (component.EndTime - _timing.CurTime).Minutes)), filter);

        var directionLocalization = ContentLocalizationManager.FormatDirection(component.DungeonLocation.GetDir()).ToLower();

        if (component.DungeonLocation != Vector2.Zero)
            Announce(args.MapUid, Loc.GetString("salvage-expedition-announcement-dungeon", ("direction", directionLocalization)), filter);

        // Frontier: type-specific announcement
        switch (component.MissionParams.MissionType)
        {
            case SalvageMissionType.Destruction:
                if (TryComp<SalvageDestructionExpeditionComponent>(args.MapUid, out var destruction)
                    && destruction.Structures.Count > 0
                    && TryComp(destruction.Structures[0], out MetaDataComponent? structureMeta)
                    && structureMeta.EntityPrototype != null)
                {
                    var name = structureMeta.EntityPrototype.Name;
                    if (string.IsNullOrWhiteSpace(name))
                        name = Loc.GetString("salvage-expedition-announcement-destruction-entity-fallback");
                    // Assuming all structures are of the same type.
                    Announce(args.MapUid, Loc.GetString("salvage-expedition-announcement-destruction", ("structure", name), ("count", destruction.Structures.Count)), filter);
                }
                break;
            case SalvageMissionType.Elimination:
                if (TryComp<SalvageEliminationExpeditionComponent>(args.MapUid, out var elimination)
                    && elimination.Megafauna.Count > 0
                    && TryComp(elimination.Megafauna[0], out MetaDataComponent? targetMeta)
                    && targetMeta.EntityPrototype != null)
                {
                    var name = targetMeta.EntityPrototype.Name;
                    if (string.IsNullOrWhiteSpace(name))
                        name = Loc.GetString("salvage-expedition-announcement-elimination-entity-fallback");
                    // Assuming all megafauna are of the same type.
                    Announce(args.MapUid, Loc.GetString("salvage-expedition-announcement-elimination", ("target", name), ("count", elimination.Megafauna.Count)), filter);
                }
                break;
            case SalvageMissionType.Combined:
                // Announce both objectives for combined missions
                if (TryComp<SalvageDestructionExpeditionComponent>(args.MapUid, out var combinedDestruction)
                    && combinedDestruction.Structures.Count > 0
                    && TryComp(combinedDestruction.Structures[0], out MetaDataComponent? combinedStructureMeta)
                    && combinedStructureMeta.EntityPrototype != null)
                {
                    var structName = combinedStructureMeta.EntityPrototype.Name;
                    if (string.IsNullOrWhiteSpace(structName))
                        structName = Loc.GetString("salvage-expedition-announcement-destruction-entity-fallback");
                    Announce(args.MapUid, Loc.GetString("salvage-expedition-announcement-destruction", ("structure", structName), ("count", combinedDestruction.Structures.Count)), filter);
                }
                if (TryComp<SalvageEliminationExpeditionComponent>(args.MapUid, out var combinedElimination)
                    && combinedElimination.Megafauna.Count > 0
                    && TryComp(combinedElimination.Megafauna[0], out MetaDataComponent? combinedTargetMeta)
                    && combinedTargetMeta.EntityPrototype != null)
                {
                    var targetName = combinedTargetMeta.EntityPrototype.Name;
                    if (string.IsNullOrWhiteSpace(targetName))
                        targetName = Loc.GetString("salvage-expedition-announcement-elimination-entity-fallback");
                    Announce(args.MapUid, Loc.GetString("salvage-expedition-announcement-elimination", ("target", targetName), ("count", combinedElimination.Megafauna.Count)), filter);
                }
                break;
            case SalvageMissionType.Retrieval: // StarHorizon
                Announce(args.MapUid, Loc.GetString("expedition-blackbox-announcement"), filter);
                break;
            case SalvageMissionType.Mining: // StarHorizon
                if (TryComp<Content.Server._StarHorizon.Expedition.SalvageMiningExpeditionComponent>(args.MapUid, out var miningObjective))
                    Announce(args.MapUid, Loc.GetString("expedition-quota-announcement", ("count", miningObjective.Quota)), filter);
                break;
            case SalvageMissionType.Sampling: // StarHorizon
                if (TryComp<Content.Server._StarHorizon.Expedition.SalvageSamplingExpeditionComponent>(args.MapUid, out var samplingObjective))
                    Announce(args.MapUid, Loc.GetString("expedition-samples-announcement", ("count", samplingObjective.Required)), filter);
                break;
            case SalvageMissionType.Repair: // StarHorizon
                Announce(args.MapUid, Loc.GetString("expedition-repair-announcement"), filter);
                break;
            default:
                break; // No announcement
        }
        // End Frontier

        if (component.Stage == ExpeditionStage.Added)
        {
            component.Stage = ExpeditionStage.Running;
            Dirty(args.MapUid, component);
        }
    }

    private void OnFTLStarted(ref FTLStartedEvent ev)
    {
        if (!TryComp<SalvageExpeditionComponent>(ev.FromMapUid, out var expedition) ||
            !TryComp<SalvageExpeditionDataComponent>(expedition.Station, out var station))
        {
            return;
        }

        station.CanFinish = false; // Frontier

        // Check if any shuttles remain.
        var query = EntityQueryEnumerator<ShuttleComponent, TransformComponent>();

        while (query.MoveNext(out _, out var xform))
        {
            if (xform.MapUid == ev.FromMapUid)
                return;
        }

        // Last shuttle has left so finish the mission.
        QueueDel(ev.FromMapUid.Value);
    }

    /// <summary>
    /// Куда шаттлы возвращаются с экспедиции: с планетной - в космос у планеты, иначе (Frontier) в случайное место
    /// сектора подальше от других гридов.
    /// </summary>
    private EntityCoordinates? ReturnDestination(SalvageExpeditionComponent expedition)
    {
        var mapId = _gameTicker.DefaultMap;
        Vector2 center = Vector2.Zero;
        float minRange = 750f; // Minimum distance from sector centre, in meters
        float maxRange = 3500f; // Maximum distance from sector centre, in meters

        if (expedition.Planet.IsValid() && TryComp(expedition.Planet, out TransformComponent? planetXform)
            && planetXform.MapUid != null)
        {
            mapId = planetXform.MapID;
            center = _transform.GetWorldPosition(planetXform);
            var range = TryComp<Content.Shared._Horizon.SpaceHazards.ExpeditionPlanetComponent>(expedition.Planet, out var planet)
                ? planet.Range
                : 450f;
            minRange = range * 0.5f;
            maxRange = range * 0.9f;
        }

        if (!_mapSystem.TryGetMap(mapId, out var mapUid))
            return null;

        // Frontier: try to find a potential destination for ship that doesn't collide with other grids.
        const int numRetries = 20; // Maximum number of retries
        const float minDistance = 200f; // Minimum distance from another object, in meters

        // Get a list of all grid positions on the destination map
        List<Vector2> gridCoords = new();
        var gridQuery = EntityManager.AllEntityQueryEnumerator<MapGridComponent, TransformComponent>();
        while (gridQuery.MoveNext(out var _, out _, out var xform))
        {
            if (xform.MapID == mapId)
                gridCoords.Add(_transform.GetWorldPosition(xform));
        }

        var dropLocation = center + _random.NextVector2(minRange, maxRange);
        for (var i = 0; i < numRetries; i++)
        {
            var positionIsValid = true;
            foreach (var station in gridCoords)
            {
                if (Vector2.Distance(station, dropLocation) < minDistance)
                {
                    positionIsValid = false;
                    break;
                }
            }

            if (positionIsValid)
                break;

            // No good position yet, pick another random position.
            dropLocation = center + _random.NextVector2(minRange, maxRange);
        }

        return new EntityCoordinates(mapUid.Value, dropLocation);
    }

    // Runs the expedition
    private void UpdateRunner()
    {
        // Generic missions
        var query = EntityQueryEnumerator<SalvageExpeditionComponent>();

        // Run the basic mission timers (e.g. announcements, auto-FTL, completion, etc)
        while (query.MoveNext(out var uid, out var comp))
        {
            var remaining = comp.EndTime - _timing.CurTime;
            var audioLength = _audio.GetAudioLength(comp.SelectedSong);
            var isInfernoMission = comp.MissionParams.Difficulty == "Inferno";
            var countdownMinutesKey = isInfernoMission ? "salvage-expedition-inferno-countdown-minutes" : "salvage-expedition-announcement-countdown-minutes";
            var countdownSecondsKey = isInfernoMission ? "salvage-expedition-inferno-countdown-seconds" : "salvage-expedition-announcement-countdown-seconds";

            if (comp.Stage < ExpeditionStage.FinalCountdown && remaining < TimeSpan.FromSeconds(45))
            {
                comp.Stage = ExpeditionStage.FinalCountdown;
                Dirty(uid, comp);
                Announce(uid, Loc.GetString(countdownSecondsKey, ("duration", TimeSpan.FromSeconds(45).Seconds)));
            }
            else if (comp.Stage < ExpeditionStage.MusicCountdown && remaining < audioLength)
            {
                comp.Stage = ExpeditionStage.MusicCountdown;
                Dirty(uid, comp);
                Announce(uid, Loc.GetString(countdownMinutesKey, ("duration", audioLength.Minutes)));
            }
            else if (comp.Stage < ExpeditionStage.Countdown && remaining < TimeSpan.FromMinutes(5))
            {
                comp.Stage = ExpeditionStage.Countdown;
                Dirty(uid, comp);
                Announce(uid, Loc.GetString(countdownMinutesKey, ("duration", TimeSpan.FromMinutes(5).Minutes)));
            }
            // Auto-FTL out any shuttles
            else if (remaining < TimeSpan.FromSeconds(_shuttle.DefaultStartupTime) + TimeSpan.FromSeconds(0.5))
            {
                var ftlTime = (float)remaining.TotalSeconds;

                if (remaining < TimeSpan.FromSeconds(_shuttle.DefaultStartupTime))
                {
                    ftlTime = MathF.Max(0, (float)remaining.TotalSeconds - 0.5f);
                }

                ftlTime = MathF.Min(ftlTime, _shuttle.DefaultStartupTime);

                // StarHorizon: со станцией или без (планетная экспедиция) улетают все шаттлы на карте, кроме
                // разбитого шаттла задания: он улетает сам.
                var shuttleQuery = AllEntityQuery<ShuttleComponent, TransformComponent>();
                while (shuttleQuery.MoveNext(out var shuttleUid, out var shuttle, out var shuttleXform))
                {
                    if (shuttleXform.MapUid != uid || HasComp<FTLComponent>(shuttleUid)
                        || HasComp<Content.Server._StarHorizon.Expedition.CrashedShuttleComponent>(shuttleUid))
                    {
                        continue;
                    }

                    if (ReturnDestination(comp) is not { } destination)
                    {
                        Log.Error($"Could not find a return destination, shuttle {shuttleUid} may be stuck on expedition.");
                        continue;
                    }

                    _shuttle.FTLToCoordinates(shuttleUid, shuttle, destination, 0f, ftlTime, TravelTime);
                }
            }

            if (remaining < TimeSpan.Zero)
            {
                QueueDel(uid);
            }
        }

        // Frontier: mission-specific logic
        // Destruction
        var structureQuery = EntityQueryEnumerator<SalvageDestructionExpeditionComponent, SalvageExpeditionComponent>();

        while (structureQuery.MoveNext(out var uid, out var structure, out var comp))
        {
            if (comp.Completed)
                continue;

            var structureAnnounce = false;

            for (var i = structure.Structures.Count - 1; i >= 0; i--)
            {
                var objective = structure.Structures[i];

                if (Deleted(objective))
                {
                    structure.Structures.RemoveAt(i);
                    structureAnnounce = true;
                }
            }

            if (structureAnnounce)
                Announce(uid, Loc.GetString("salvage-expedition-structure-remaining", ("count", structure.Structures.Count)));

            if (structure.Structures.Count == 0)
            {
                // For Combined missions, check if elimination is also complete
                if (comp.MissionParams.MissionType == SalvageMissionType.Combined)
                {
                    if (TryComp<SalvageEliminationExpeditionComponent>(uid, out var elimination) && elimination.Megafauna.Count == 0)
                    {
                        comp.Completed = true;
                        Announce(uid, Loc.GetString("salvage-expedition-completed"));
                    }
                }
                else
                {
                    comp.Completed = true;
                    Announce(uid, Loc.GetString("salvage-expedition-completed"));
                }
            }
        }

        // Elimination
        var eliminationQuery = EntityQueryEnumerator<SalvageEliminationExpeditionComponent, SalvageExpeditionComponent>();
        while (eliminationQuery.MoveNext(out var uid, out var elimination, out var comp))
        {
            if (comp.Completed)
                continue;

            var announce = false;

            for (var i = elimination.Megafauna.Count - 1; i >= 0; i--)
            {
                var mob = elimination.Megafauna[i];

                if (Deleted(mob) || _mobState.IsDead(mob))
                {
                    elimination.Megafauna.RemoveAt(i);
                    announce = true;
                }
            }

            if (announce)
                Announce(uid, Loc.GetString("salvage-expedition-megafauna-remaining", ("count", elimination.Megafauna.Count)));

            if (elimination.Megafauna.Count == 0)
            {
                // For Combined missions, check if destruction is also complete
                if (comp.MissionParams.MissionType == SalvageMissionType.Combined)
                {
                    if (TryComp<SalvageDestructionExpeditionComponent>(uid, out var destruction) && destruction.Structures.Count == 0)
                    {
                        comp.Completed = true;
                        Announce(uid, Loc.GetString("salvage-expedition-completed"));
                    }
                }
                else
                {
                    comp.Completed = true;
                    Announce(uid, Loc.GetString("salvage-expedition-completed"));
                }
            }
        }
        // End Frontier: mission-specific logic
    }
}
