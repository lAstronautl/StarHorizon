using Robust.Shared.Serialization;

namespace Content.Shared._Horizon.MindustryBridge;

// Server → client events for drawing the Mindustry half of the rift. The server relays what the linked
// Mindustry server sends; positions are in tiles relative to the rift anchor (x east, y north).

/// <summary>
/// Server → client: a set of Mindustry sprites is available under <see cref="Key"/>; <see cref="Hash"/> identifies
/// its exact content. A client that has it cached loads it from disk, others ask with
/// <see cref="MindustrySpriteRequestEvent"/>.
/// </summary>
[Serializable, NetSerializable]
public sealed class MindustrySpriteAvailableEvent : EntityEventArgs
{
    public string Key = "";
    public string Hash = "";
}

/// <summary>
/// Client → server: send me the files of this sprite set.
/// </summary>
[Serializable, NetSerializable]
public sealed class MindustrySpriteRequestEvent : EntityEventArgs
{
    public string Key = "";
}

/// <summary>
/// Server → client: every file of a sprite set (PNG regions of a Mindustry block, unit or floor), by file name.
/// </summary>
[Serializable, NetSerializable]
public sealed class MindustrySpriteBundleEvent : EntityEventArgs
{
    public string Key = "";
    public string Hash = "";
    public Dictionary<string, byte[]> Files = new();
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
