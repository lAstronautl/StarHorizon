namespace Content.Server._StarHorizon.Expedition;

/// <summary>
/// Эвакуация с планетной экспедиции. Висит на карте экспедиции: за <see cref="ArriveBefore"/> до конца объявляется
/// эвакуация (игроки возвращаются на свои шаттлы, идут маленькие волны, играет музыка эвакуации), в конце шаттлы
/// игроков сами улетают. Здесь же разбитый шаттл задания «Ремонт шаттла».
/// </summary>
[RegisterComponent]
public sealed partial class ExpeditionExtractionComponent : Component
{
    /// <summary>Разбитый шаттл задания ремонта, если он есть.</summary>
    [ViewVariables] public EntityUid? Shuttle;

    /// <summary>Разбитый шаттл уже отправлен (второй раз не отправляем).</summary>
    [ViewVariables] public bool CrashedSent;

    /// <summary>Куда садится разбитый шаттл (координаты карты экспедиции): компас показывает сюда, пока он летит.</summary>
    [ViewVariables] public System.Numerics.Vector2? LandingPosition;

    /// <summary>Эвакуация объявлена (за <see cref="ArriveBefore"/> до конца).</summary>
    [ViewVariables] public bool Called;

    /// <summary>За сколько до конца экспедиции объявляется эвакуация.</summary>
    [DataField] public TimeSpan ArriveBefore = TimeSpan.FromMinutes(3);

    /// <summary>Расстояние до планеты, на котором разбитый шаттл выходит из БСС после ремонта.</summary>
    [DataField] public float PlanetDistance = 300f;
}

/// <summary>
/// Разбитый шаттл задания «Ремонт шаттла». Никуда не прыгает с консоли; после обороны сам уходит в БСС без людей и
/// удаляется.
/// </summary>
[RegisterComponent]
public sealed partial class CrashedShuttleComponent : Component
{
    [ViewVariables] public EntityUid Expedition;
    [ViewVariables] public bool Arrived;

    /// <summary>Уже улетает (после обороны).</summary>
    [ViewVariables] public bool Departed;
}

/// <summary>
/// Шаттл игроков улетел с экспедиции в её конце: пока висит, у тех, кто на борту, играет победная музыка
/// (<see cref="Content.Shared._StarHorizon.Expedition.ExtractionShuttleMarkerComponent"/>). Снимается через
/// <see cref="ClearAfter"/> после выхода из БСС.
/// </summary>
[RegisterComponent]
public sealed partial class ReturningShuttleComponent : Component
{
    [ViewVariables] public TimeSpan? ClearAt;

    [DataField] public TimeSpan ClearAfter = TimeSpan.FromMinutes(3);
}
