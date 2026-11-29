using Content.Client.Salvage;
using Content.Shared._StarHorizon.DropPod;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Shared.Containers;

namespace Content.Client._StarHorizon.DropPod;

/// <summary>
/// Название планеты при прилёте на экспедицию: шаттл вышел из БСС на её карту (или экран пассажира капсулы
/// переключился на место посадки). Только имя, без фона, со звуком печати.
/// </summary>
public sealed class PlanetTitleSystem : EntitySystem
{
    [Dependency] private readonly IOverlayManager _overlays = default!;
    [Dependency] private readonly IPlayerManager _player = default!;
    [Dependency] private readonly SharedContainerSystem _container = default!;
    [Dependency] private readonly SharedAppearanceSystem _appearance = default!;

    private PlanetTitleOverlay? _overlay;

    /// <summary>Название, которое сейчас на экране (для тестов).</summary>
    public string? CurrentTitle => _overlay?.Title;

    public override void Shutdown()
    {
        base.Shutdown();
        RemoveOverlay();
    }

    public override void Update(float frameTime)
    {
        if (_overlay is { Finished: true })
            RemoveOverlay();

        WatchPod();
        WatchMap();

        // Состояние капсулы и её перенос на карту посадки приходят вместе: карту проверяем уже в кадре, а не в событии.
        if (_pendingPod is { } pod)
        {
            _pendingTime += frameTime;
            if (TryShow(pod) || _pendingTime > 2f || !Exists(pod))
                _pendingPod = null;
        }
    }

    private DropPodState? _lastState;
    private EntityUid? _watchedPod;

    /// <summary>
    /// Следит за капсулой, в которой сидит игрок (на её визуальное событие уже подписан визуализатор): когда она переходит
    /// в Arriving, то есть экран переключился на место посадки, готовим показ названия.
    /// </summary>
    private void WatchPod()
    {
        if (_player.LocalEntity is not { } player
            || !_container.TryGetContainingContainer((player, null, null), out var container)
            || !HasComp<DropPodComponent>(container.Owner)
            || !_appearance.TryGetData<DropPodState>(container.Owner, DropPodVisuals.State, out var state))
        {
            _watchedPod = null;
            _lastState = null;
            return;
        }

        if (_watchedPod != container.Owner)
        {
            _watchedPod = container.Owner;
            _lastState = null;
        }

        if (state == DropPodState.Arriving && _lastState != DropPodState.Arriving)
        {
            _pendingPod = container.Owner;
            _pendingTime = 0f;
        }

        _lastState = state;
    }

    private EntityUid? _lastMap;

    /// <summary>Игрок попал на карту экспедиции не в капсуле (прилетел на шаттле): показываем название.</summary>
    private void WatchMap()
    {
        if (_player.LocalEntity is not { } player || !TryComp(player, out TransformComponent? xform))
        {
            _lastMap = null;
            return;
        }

        var map = xform.MapUid;
        if (map == _lastMap)
            return;

        _lastMap = map;

        // В капсуле название показывает WatchPod, когда экран переключится на место посадки.
        if (_container.TryGetContainingContainer((player, null, null), out var container)
            && HasComp<DropPodComponent>(container.Owner))
        {
            return;
        }

        if (map != null)
            TryShow(player);
    }

    private EntityUid? _pendingPod;
    private float _pendingTime;

    private bool TryShow(EntityUid pod)
    {
        // pod: капсула или сам игрок (прилёт на шаттле).
        if (Transform(pod).MapUid is not { } map || !HasComp<SalvageExpeditionComponent>(map))
            return false;

        var name = MetaData(map).EntityName;
        if (string.IsNullOrWhiteSpace(name))
            return false;

        RemoveOverlay();
        _overlay = new PlanetTitleOverlay(name);
        _overlays.AddOverlay(_overlay);
        return true;
    }

    private void RemoveOverlay()
    {
        if (_overlay == null)
            return;

        _overlays.RemoveOverlay(_overlay);
        _overlay.Cleanup();
        _overlay = null;
    }
}
