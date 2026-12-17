using Robust.Shared.Audio;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;

namespace Content.Shared._Horizon.WeaponWrap;

/// <summary>
/// Рулон плёнки, которым можно обернуть оружие. При нанесении тратится один рулон из стопки.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState(true)]
public sealed partial class WeaponWrapItemComponent : Component
{
    /// <summary>
    /// Ключ слоя спрайта рулона, на который накладывается шейдер обёртки.
    /// </summary>
    public const string FilmLayer = "film";

    [DataField(required: true), AutoNetworkedField]
    public ProtoId<WeaponWrapPrototype> Wrap;

    [DataField]
    public TimeSpan ApplyTime = TimeSpan.FromSeconds(3);

    [DataField]
    public SoundSpecifier ApplySound = new SoundPathSpecifier("/Audio/Effects/unwrap.ogg");

    /// <summary>
    /// Сколько рулонов в стопке. Стопки складываются только у рулонов одной обёртки,
    /// поэтому отдельный StackPrototype на каждую обёртку не нужен.
    /// </summary>
    [DataField, AutoNetworkedField]
    public int Count = 1;

    [DataField]
    public int MaxCount = 10;
}
