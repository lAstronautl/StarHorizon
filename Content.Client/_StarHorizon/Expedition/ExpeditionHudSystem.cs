using System.Numerics;
using Content.Shared._StarHorizon.DropPod;
using Content.Shared._StarHorizon.Expedition;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Shared.Containers;
using Robust.Shared.Timing;

namespace Content.Client._StarHorizon.Expedition;

/// <summary>Что сейчас показывает таймер интерфейса экспедиции.</summary>
public enum ExpeditionHudPhase : byte
{
    /// <summary>Эвакуация ещё не объявлена: время до неё.</summary>
    Countdown,
    /// <summary>Эвакуация: время до вылета шаттлов, компас ведёт к своему шаттлу.</summary>
    Return,
    /// <summary>Эвакуация, игрок на борту шаттла.</summary>
    Aboard,
    /// <summary>Время вышло, шаттлы улетели.</summary>
    Departed,
}

/// <summary>Строка задачи интерфейса.</summary>
public readonly record struct ExpeditionHudObjectiveLine(string Text, int Done, int Total, bool Finished, string Progress, bool Paused = false);

/// <summary>Всё, что рисует интерфейс экспедиции в этот кадр.</summary>
public sealed class ExpeditionHudView
{
    public ExpeditionHudPhase Phase;
    public TimeSpan Timer;
    public readonly List<ExpeditionHudObjectiveLine> Objectives = new();
    public bool Completed;
    public string? WaveLine;
    /// <summary>До шаттла (мировые координаты, от игрока), когда он сел.</summary>
    public Vector2? ToShuttle;

    /// <summary>На что указывает компас и где это относительно игрока (мировые координаты). Null: только стороны света.</summary>
    public ExpeditionCompassTarget CompassKind;
    public Vector2? ToCompassTarget;
}

/// <summary>
/// Интерфейс планетной экспедиции в стиле Deep Rock Galactic: слева сверху задачи с прогрессом и волна врагов,
/// по центру сверху время до эвакуации и вылета шаттла, расстояние и стрелка к севшему шаттлу. Виден, пока игрок на
/// карте экспедиции (не в капсуле во время посадки).
/// </summary>
public sealed class ExpeditionHudSystem : EntitySystem
{
    [Dependency] private readonly IOverlayManager _overlays = default!;
    [Dependency] private readonly IPlayerManager _player = default!;
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly SharedContainerSystem _container = default!;
    [Dependency] private readonly SharedTransformSystem _xform = default!;

    private ExpeditionHudOverlay? _overlay;
    private ExpeditionBlackBoxZoneOverlay? _zone;
    private readonly ExpeditionHudView _view = new();

    public override void Initialize()
    {
        _overlay = new ExpeditionHudOverlay(this);
        _overlays.AddOverlay(_overlay);
        _zone = new ExpeditionBlackBoxZoneOverlay();
        _overlays.AddOverlay(_zone);
    }

    public override void Shutdown()
    {
        if (_overlay != null)
            _overlays.RemoveOverlay(_overlay);
        if (_zone != null)
            _overlays.RemoveOverlay(_zone);
    }

    /// <summary>Собирает то, что сейчас надо показать. false: интерфейс не виден.</summary>
    public bool TryGetView(out ExpeditionHudView view)
    {
        view = _view;
        if (_player.LocalEntity is not { } player
            || !TryComp(player, out TransformComponent? xform)
            || xform.MapUid is not { } map
            || !TryComp<ExpeditionHudComponent>(map, out var hud))
        {
            return false;
        }

        // Пока игрок в капсуле (посадка, катсцена), интерфейса нет.
        if (_container.TryGetContainingContainer((player, null, null), out var container)
            && HasComp<DropPodComponent>(container.Owner))
        {
            return false;
        }

        var now = _timing.CurTime;
        view.Objectives.Clear();
        foreach (var objective in hud.Objectives)
        {
            var key = objective.Kind switch
            {
                ExpeditionObjectiveKind.Destroy => "expedition-hud-objective-destroy",
                ExpeditionObjectiveKind.Eliminate => "expedition-hud-objective-eliminate",
                ExpeditionObjectiveKind.Activate => "expedition-hud-objective-activate",
                ExpeditionObjectiveKind.Download => "expedition-hud-objective-download",
                ExpeditionObjectiveKind.Quota => "expedition-hud-objective-quota",
                ExpeditionObjectiveKind.Samples => "expedition-hud-objective-samples",
                ExpeditionObjectiveKind.Repair => "expedition-hud-objective-repair",
                ExpeditionObjectiveKind.Fulton => "expedition-hud-objective-fulton",
                _ => "expedition-hud-objective-defend",
            };

            // Оборона: сколько ещё держаться (мм:сс), остальное: сделано/всего.
            string progress;
            if (objective.Kind == ExpeditionObjectiveKind.Defend)
            {
                var left = Math.Max(0, objective.Total - objective.Done);
                progress = $"{left / 60}:{left % 60:00}";
            }
            else if (objective.Kind == ExpeditionObjectiveKind.Download)
            {
                progress = $"{objective.Done}%";
                if (objective.Paused)
                    progress += " " + Loc.GetString("expedition-hud-paused");
            }
            else
            {
                progress = $"{objective.Done}/{objective.Total}";
            }

            view.Objectives.Add(new ExpeditionHudObjectiveLine(Loc.GetString(key, ("name", objective.Name)),
                objective.Done, objective.Total, objective.Finished, progress, objective.Paused));
        }

        view.Completed = hud.Completed;
        view.WaveLine = hud.WaveTotal > 0 && hud.WaveFighting > 0
            ? Loc.GetString("expedition-hud-wave", ("count", hud.WaveFighting))
            : null;
        view.ToShuttle = null;

        // На борту шаттла игроков (своего или чужого).
        var gridNet = xform.GridUid is { } grid ? GetNetEntity(grid) : NetEntity.Invalid;
        var aboard = hud.PlayerShuttles.Exists(s => s.Grid == gridNet);
        if (now >= hud.EndTime)
        {
            view.Phase = aboard ? ExpeditionHudPhase.Aboard : ExpeditionHudPhase.Departed;
            view.Timer = TimeSpan.Zero;
        }
        else if (now < hud.ExtractionAt)
        {
            view.Phase = ExpeditionHudPhase.Countdown;
            view.Timer = hud.ExtractionAt - now;
        }
        else
        {
            view.Phase = aboard ? ExpeditionHudPhase.Aboard : ExpeditionHudPhase.Return;
            view.Timer = hud.EndTime - now;
        }

        var position = _xform.GetWorldPosition(xform);
        view.CompassKind = hud.CompassKind;
        if (hud.CompassKind == ExpeditionCompassTarget.None || view.Phase == ExpeditionHudPhase.Aboard)
        {
            view.ToCompassTarget = null;
        }
        else if (hud.CompassKind == ExpeditionCompassTarget.Shuttle)
        {
            view.ToCompassTarget = OwnShuttle(hud, player, position) is { } shuttle ? shuttle - position : null;
        }
        else
        {
            view.ToCompassTarget = hud.CompassTarget - position;
        }

        // Разбитый шаттл задания ремонта: расстояние и стрелка к нему.
        if (hud.ShuttleLanded && view.Phase != ExpeditionHudPhase.Aboard && now < hud.EndTime)
            view.ToShuttle = hud.ShuttlePosition - position;

        return true;
    }

    /// <summary>Шаттл, на котором игрок прилетел; если такого нет, ближайший шаттл игроков.</summary>
    private Vector2? OwnShuttle(ExpeditionHudComponent hud, EntityUid player, Vector2 position)
    {
        var playerNet = GetNetEntity(player);
        Vector2? nearest = null;
        foreach (var shuttle in hud.PlayerShuttles)
        {
            if (shuttle.Crew.Contains(playerNet))
                return shuttle.Center;

            if (nearest == null || (shuttle.Center - position).LengthSquared() < (nearest.Value - position).LengthSquared())
                nearest = shuttle.Center;
        }

        return nearest;
    }
}
