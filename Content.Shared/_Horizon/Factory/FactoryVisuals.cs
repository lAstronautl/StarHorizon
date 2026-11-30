using Robust.Shared.Serialization;

namespace Content.Shared._Horizon.Factory;

/// <summary>
/// Appearance keys of the factory machines (drill, crafter, unloader).
/// </summary>
[Serializable, NetSerializable]
public enum FactoryVisuals : byte
{
    /// <summary>
    /// bool: the machine is producing right now.
    /// </summary>
    Working,
}

[Serializable, NetSerializable]
public enum FactoryVisualLayers : byte
{
    Working,
}
