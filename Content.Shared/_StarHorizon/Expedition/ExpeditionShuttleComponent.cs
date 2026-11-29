using Robust.Shared.GameStates;

namespace Content.Shared._StarHorizon.Expedition;

/// <summary>
/// Шаттл игроков, прилетевший на планетную экспедицию. Помнит свой экипаж: с консоли он ждёт только его, в интерфейсе
/// компас эвакуации ведёт экипаж к нему. Снимается, когда шаттл улетает с экспедиции.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ExpeditionShuttleComponent : Component
{
    /// <summary>Кто был на борту при прилёте.</summary>
    [DataField, AutoNetworkedField]
    public HashSet<EntityUid> Crew = new();
}
