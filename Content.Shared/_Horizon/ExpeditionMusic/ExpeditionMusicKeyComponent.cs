using Robust.Shared.Audio;
using Robust.Shared.GameStates;

namespace Content.Shared._Horizon.ExpeditionMusic;

/// <summary>
/// Ключ музыки экспедиции: пока он вставлен в гарнитуру игрока, у того на экспедиции локально играет музыка.
/// Музыка сцен задаётся в прототипе ключа (один файл или коллекция звуков), сцена без музыки молчит.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class ExpeditionMusicKeyComponent : Component
{
    /// <summary>Слот гарнитуры под ключ музыки, один на гарнитуру.</summary>
    public const string SlotId = "expedition_music_key";

    /// <summary>Полёт в БСС на экспедицию (по кругу).</summary>
    [DataField]
    public SoundSpecifier? Rig;

    /// <summary>Стингер, когда шаттл вышел из БСС на экспедиции (потом идёт фон).</summary>
    [DataField]
    public SoundSpecifier? Tittle;

    /// <summary>Фон экспедиции до финального отсчёта (перемешанно по кругу).</summary>
    [DataField]
    public SoundSpecifier? Ambiance;

    /// <summary>Финальный отсчёт экспедиции, вместо обычной музыки конца экспедиции (перемешанно по кругу).</summary>
    [DataField]
    public SoundSpecifier? Extraction;

    /// <summary>Смерть игрока на экспедиции (не чаще раза в 5 минут).</summary>
    [DataField]
    public SoundSpecifier? Loss;
}

/// <summary>Шаттл летит в БСС на экспедицию (пока идёт прыжок): у тех, кто на борту, играет музыка полёта.</summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class ExpeditionFlightComponent : Component;
