using Robust.Shared.Serialization;

namespace Content.Shared._Horizon.MindustryBridge;

/// <summary>
/// The panel SS14 shows for a Mindustry building's stand-in: what the building is and holds, and how it is set up.
/// </summary>
[Serializable, NetSerializable]
public enum MindustryProxyUiKey : byte
{
    Key,
}

/// <summary>
/// One line of the panel: an item, a liquid, or a choice of the building's setting, with its Mindustry icon.
/// </summary>
[Serializable, NetSerializable]
public sealed class MindustryUiEntry
{
    public string Name = "";
    public string Label = "";
    public float Amount;
    public string IconKey = "";
    public string IconFile = "";
}

[Serializable, NetSerializable]
public sealed class MindustryProxyUiState : BoundUserInterfaceState
{
    /// <summary>
    /// No answer from Mindustry yet (or no link).
    /// </summary>
    public bool Waiting = true;

    /// <summary>
    /// The building is gone in Mindustry.
    /// </summary>
    public bool Gone;

    public string Name = "";
    public string Block = "";
    public float Health, MaxHealth;

    /// <summary>
    /// Energy stored and capacity for a battery; otherwise how well it is powered (0..1); null if it takes no power.
    /// </summary>
    public float? Stored, Capacity, Power;

    public List<MindustryUiEntry> Items = new();
    public List<MindustryUiEntry> Liquids = new();

    /// <summary>
    /// How it is set up: <c>item</c>, <c>liquid</c>, <c>plan</c> (choose one of <see cref="Options"/>, by name),
    /// <c>toggle</c> (<c>true</c>/<c>false</c>), <c>text</c>, or <c>none</c>.
    /// </summary>
    public string ConfigKind = "none";
    public string ConfigValue = "";
    public List<MindustryUiEntry> Options = new();
}

/// <summary>
/// The panel sets the building up: <see cref="Value"/> as <see cref="MindustryProxyUiState.ConfigKind"/> reads it
/// ("" clears an item or liquid).
/// </summary>
[Serializable, NetSerializable]
public sealed class MindustryProxyConfigureMessage : BoundUserInterfaceMessage
{
    public string Value;

    public MindustryProxyConfigureMessage(string value)
    {
        Value = value;
    }
}
