using Robust.Shared.Serialization;

namespace Content.Shared._Horizon.MindustryBridge;

// Server → client events for drawing the Mindustry half of the rift. The server relays what the linked
// Mindustry server sends; positions are in tiles relative to the rift anchor (x east, y north).

/// <summary>
/// A Mindustry sprite (PNG) the client should know under <see cref="Key"/>. Sent once per key.
/// </summary>
[Serializable, NetSerializable]
public sealed class MindustrySpriteEvent : EntityEventArgs
{
    public string Key = "";
    public byte[] Png = Array.Empty<byte>();
}

[Serializable, NetSerializable]
public struct RiftTile
{
    public short X, Y;
    public string Key;
}

[Serializable, NetSerializable]
public struct RiftBuild
{
    public short X, Y;
    public string Key;

    /// <summary>
    /// Degrees counter-clockwise; the sprite's own "up" is drawn facing north at 0.
    /// </summary>
    public float Rotation;

    /// <summary>
    /// Size in tiles; X/Y is the centre of the block.
    /// </summary>
    public float Size;
}

[Serializable, NetSerializable]
public struct RiftUnit
{
    public float X, Y;
    public string Key;
    public float Rotation;
    public string Name;
}

/// <summary>
/// The Mindustry half of the rift: floors and buildings. Replaces the previous scene.
/// </summary>
[Serializable, NetSerializable]
public sealed class MindustrySceneEvent : EntityEventArgs
{
    public NetEntity Rift;
    public int HalfWidth;
    public int HalfHeight;
    public List<RiftTile> Floors = new();
    public List<RiftBuild> Builds = new();
}

/// <summary>
/// Mindustry units in the rift. Replaces the previous list.
/// </summary>
[Serializable, NetSerializable]
public sealed class MindustryUnitsEvent : EntityEventArgs
{
    public NetEntity Rift;
    public List<RiftUnit> Units = new();
}
