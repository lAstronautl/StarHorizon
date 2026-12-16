using Content.Shared.Eui;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;

namespace Content.Shared._Horizon.DungeonEditor;

/// <summary>
/// An atlas room (<see cref="Content.Shared.Procedural.DungeonRoomPrototype"/>) placed in the dungeon editor.
/// </summary>
[Serializable, NetSerializable]
public sealed class DungeonEditorRoom
{
    public int Id;
    public string Proto = string.Empty;

    /// <summary>
    /// Bottom-left tile of the room footprint.
    /// </summary>
    public Vector2i Origin;

    /// <summary>
    /// Quarter turns counter-clockwise (0-3).
    /// </summary>
    public int Rotation;

    public DungeonEditorRoom()
    {
    }

    public DungeonEditorRoom(int id, string proto, Vector2i origin, int rotation)
    {
        Id = id;
        Proto = proto;
        Origin = origin;
        Rotation = rotation;
    }

    /// <summary>
    /// Size of the room on the grid after rotation.
    /// </summary>
    public static Vector2i Footprint(Vector2i size, int rotation)
    {
        return (rotation & 1) == 1 ? new Vector2i(size.Y, size.X) : size;
    }

    /// <summary>
    /// Square rooms turn in 90 degree steps; other rooms only flip by 180 so their footprint stays the same,
    /// matching what the dungeon generator does with atlas rooms. Here all 4 turns are allowed, the footprint swaps.
    /// </summary>
    public static int NextRotation(int rotation) => (rotation + 1) & 3;
}

public enum DungeonEditorCorridorMode : byte
{
    /// <summary>Corridors connect the rooms by themselves (minimum spanning tree, shortest free path).</summary>
    Auto,

    /// <summary>Only the tiles painted by the admin become corridors.</summary>
    Manual,
}

public enum DungeonEditorApplyTarget : byte
{
    /// <summary>Build on a fresh map and move the admin there.</summary>
    NewMap,

    /// <summary>Build on a new grid centred on the admin.</summary>
    AtAdmin,
}

[Serializable, NetSerializable]
public sealed class DungeonEditorEuiState : EuiStateBase
{
    /// <summary>Preview map; the client points its own eye at it.</summary>
    public NetEntity? Map;

    /// <summary>Needed so the client waits until the game state with the preview map arrived.</summary>
    public GameTick Tick;

    public string? Preset;
    public int Seed;
    public List<DungeonEditorRoom> Rooms = new();
    public List<Vector2i> Painted = new();
    public List<Vector2i> Corridors = new();

    /// <summary>Hand-drawn outline of the station; presets with station corridors are generated inside it.</summary>
    public List<Vector2i> Shape = new();
    public DungeonEditorCorridorMode Mode;
    public int CorridorWidth = 3;
    public bool Busy;
    public string Status = string.Empty;

    /// <summary>Room shown in the side preview, spawned on its own grid of the preview map.</summary>
    public string? PreviewRoom;

    /// <summary>Map position of the middle of <see cref="PreviewRoom"/>.</summary>
    public System.Numerics.Vector2 PreviewCenter;
}

[Serializable, NetSerializable]
public sealed class DungeonEditorPlaceRoomMessage : EuiMessageBase
{
    public string Proto = string.Empty;
    public Vector2i Origin;
    public int Rotation;
}

[Serializable, NetSerializable]
public sealed class DungeonEditorMoveRoomMessage : EuiMessageBase
{
    public int Id;
    public Vector2i Origin;
    public int Rotation;
}

[Serializable, NetSerializable]
public sealed class DungeonEditorRemoveRoomMessage : EuiMessageBase
{
    public int Id;
}

/// <summary>
/// Generates the preset under the editable rooms. A null preset removes it.
/// </summary>
[Serializable, NetSerializable]
public sealed class DungeonEditorGenerateMessage : EuiMessageBase
{
    public string? Preset;
    public int Seed;
}

/// <summary>
/// Starts from scratch: no preset, no rooms, no corridors.
/// </summary>
[Serializable, NetSerializable]
public sealed class DungeonEditorClearMessage : EuiMessageBase;

[Serializable, NetSerializable]
public sealed class DungeonEditorCorridorSettingsMessage : EuiMessageBase
{
    public DungeonEditorCorridorMode Mode;
    public int Width = 3;
}

[Serializable, NetSerializable]
public sealed class DungeonEditorPaintMessage : EuiMessageBase
{
    public List<Vector2i> Tiles = new();
    public bool Erase;
}

[Serializable, NetSerializable]
public sealed class DungeonEditorApplyMessage : EuiMessageBase
{
    public DungeonEditorApplyTarget Target;
}

/// <summary>
/// Shows a room from the database in the side preview without placing it. A null proto clears the preview.
/// </summary>
[Serializable, NetSerializable]
public sealed class DungeonEditorPreviewRoomMessage : EuiMessageBase
{
    public string? Proto;
}

/// <summary>
/// Draws (or erases) tiles of the station outline. <see cref="Clear"/> removes the whole outline.
/// </summary>
[Serializable, NetSerializable]
public sealed class DungeonEditorShapeMessage : EuiMessageBase
{
    public List<Vector2i> Tiles = new();
    public bool Erase;
    public bool Clear;
}
