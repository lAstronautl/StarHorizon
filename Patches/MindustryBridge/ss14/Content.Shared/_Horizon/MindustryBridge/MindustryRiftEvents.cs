using System.Numerics;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Horizon.MindustryBridge;

// Server → client events and state for the rift. The server relays what the linked Mindustry server sends;
// positions are in tiles relative to the rift anchor (x east, y north).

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

/// <summary>
/// One Mindustry sprite to draw: the set, the region file in it, and where.
/// </summary>
[Serializable, NetSerializable]
public struct RiftSprite
{
    public float X, Y;
    public string Key;
    public string File;

    /// <summary>
    /// Degrees counter-clockwise.
    /// </summary>
    public float Rotation;

    public string Name;
}

/// <summary>
/// The Mindustry floor of the east half of the rift. Replaces the previous one.
/// </summary>
[Serializable, NetSerializable]
public sealed class MindustrySceneEvent : EntityEventArgs
{
    public NetEntity Rift;
    public int HalfWidth;
    public int HalfHeight;
    public List<RiftSprite> Floors = new();
}

/// <summary>
/// Mindustry units in the rift. Replaces the previous list.
/// </summary>
[Serializable, NetSerializable]
public sealed class MindustryUnitsEvent : EntityEventArgs
{
    public NetEntity Rift;
    public List<RiftSprite> Units = new();
}

/// <summary>
/// Items riding Mindustry conveyors in the rift, in tiles from the rift, sent about ten times a second. An item is
/// a Mindustry sprite (<see cref="RiftSprite.Key"/>/<see cref="RiftSprite.File"/>), or for an SS14 thing travelling
/// as a parcel, the thing's prototype in <see cref="RiftSprite.Name"/> with an empty key.
/// </summary>
[Serializable, NetSerializable]
public sealed class MindustryBeltsEvent : EntityEventArgs
{
    public NetEntity Rift;
    public List<RiftSprite> Items = new();
}

/// <summary>
/// A structure built in Mindustry, standing in for it on this tile of the rift. The client draws it with the
/// Mindustry sprite <see cref="Key"/>/<see cref="File"/> turned by <see cref="Rotation"/>.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState(true)]
public sealed partial class MindustryRiftProxyComponent : Component
{
    [DataField, AutoNetworkedField]
    public string Kind = "";

    [DataField, AutoNetworkedField]
    public string Key = "";

    [DataField, AutoNetworkedField]
    public string File = "";

    /// <summary>
    /// Every layer Mindustry draws the block with, bottom first (base, rotating parts, top, team colour), as
    /// sprite set keys and file names; the first is <see cref="Key"/>/<see cref="File"/>.
    /// </summary>
    [DataField, AutoNetworkedField]
    public List<string> LayerKeys = new();

    [DataField, AutoNetworkedField]
    public List<string> LayerFiles = new();

    /// <summary>
    /// Mindustry rotation in degrees counter-clockwise (0 = as the sprite is drawn).
    /// </summary>
    [DataField, AutoNetworkedField]
    public float Rotation;

    /// <summary>
    /// Size of the Mindustry block in tiles (multi-tile blocks are one proxy, drawn over all their tiles).
    /// </summary>
    [DataField, AutoNetworkedField]
    public int Size = 1;
}

/// <summary>
/// Mindustry's bullets and effects on the planet map, as the Mindustry server reported them, for clients to draw the
/// way Mindustry does. Positions are in Mindustry tiles from <see cref="Origin"/>, the planet tile of the map's corner.
/// </summary>
[Serializable, NetSerializable]
public sealed class MindustryPlanetFxEvent : EntityEventArgs
{
    public NetEntity Map;
    public Vector2i Origin;
    public List<MindustryBulletType> Types = new();
    public List<MindustryBullet> Bullets = new();
    public List<MindustryEffect> Effects = new();
}

/// <summary>
/// How Mindustry draws a kind of bullet: <c>basic</c> (sprite and its back, tinted), <c>laserbolt</c> (two strokes)
/// or <c>laser</c> (strokes in each colour, thinning). Sizes are in Mindustry units (8 to a tile), lifetime in ticks.
/// </summary>
[Serializable, NetSerializable]
public sealed class MindustryBulletType
{
    public int Id;
    public string Kind = "";
    public string Sprite = "";
    public float Width, Height, ShrinkY, Lifetime = 60f, LengthFalloff = 0.5f;
    public Color Front = Color.White, Back = Color.White;
    public List<Color> Colors = new();
}

[Serializable, NetSerializable]
public struct MindustryBullet
{
    public int Type;
    public Vector2 Position;
    public float Rotation;
    /// <summary>Tiles per tick.</summary>
    public Vector2 Velocity;
    public float Fin;
    /// <summary>A laser's length in tiles.</summary>
    public float Data;
}

/// <summary>
/// An effect Mindustry played: an Fx name, or a class (<c>wave</c>, <c>particle</c>, <c>explosion</c>) with its
/// parameters; where, turned and coloured how.
/// </summary>
[Serializable, NetSerializable]
public sealed class MindustryEffect
{
    public string Name = "";
    public Dictionary<string, string>? Params;
    public Vector2 Position;
    public float Rotation;
    public Color Color = Color.White;
}

/// <summary>
/// An SS14 player finished prying a Mindustry building's stand-in apart: it is taken down in Mindustry.
/// </summary>
[Serializable, NetSerializable]
public sealed partial class MindustryProxyDeconstructDoAfterEvent : Content.Shared.DoAfter.SimpleDoAfterEvent
{
}

/// <summary>
/// An SS14 player finished welding a Mindustry building's stand-in: the building is mended in Mindustry.
/// </summary>
[Serializable, NetSerializable]
public sealed partial class MindustryProxyRepairDoAfterEvent : Content.Shared.DoAfter.SimpleDoAfterEvent
{
}
