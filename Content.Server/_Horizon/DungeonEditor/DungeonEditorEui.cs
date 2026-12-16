using System.Linq;
using System.Numerics;
using Content.Server.Administration.Managers;
using Content.Server.EUI;
using Content.Shared._Horizon.DungeonEditor;
using Content.Shared.Administration;
using Content.Shared.Eui;
using Content.Shared.Procedural;
using Robust.Server.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Horizon.DungeonEditor;

/// <summary>
/// Admin dungeon editor. Keeps a hidden, paused preview map with two grids: the generated preset and the
/// editable layer (atlas rooms + corridors). The client draws the preview map through its own eye, so rooms are
/// shown with their real sprites, and sends edits back here.
/// </summary>
public sealed class DungeonEditorEui : BaseEui
{
    [Dependency] private readonly IAdminManager _admin = default!;
    [Dependency] private readonly IEntityManager _entMan = default!;
    [Dependency] private readonly IMapManager _mapManager = default!;
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly IGameTiming _timing = default!;

    private readonly DungeonEditorSystem _editor;
    private readonly SharedMapSystem _maps;
    private readonly SharedTransformSystem _transform;
    private readonly PvsOverrideSystem _pvs;
    private readonly ISawmill _sawmill;

    private EntityUid? _map;
    private EntityUid? _presetGrid;
    private EntityUid? _editGrid;
    private EntityUid? _previewGrid;
    private string? _previewRoom;

    /// <summary>The single-room preview lives far away from the layout so the two never overlap.</summary>
    public static readonly Vector2 PreviewOffset = new(-10000f, 0f);

    private string? _preset;
    private int _seed;
    private readonly List<DungeonEditorRoom> _rooms = new();
    private readonly HashSet<Vector2i> _painted = new();
    private readonly HashSet<Vector2i> _shape = new();

    /// <summary>Upper bound of the drawn outline, so a station stays a sane size.</summary>
    public const int MaxShapeTiles = 40000;
    private HashSet<Vector2i> _corridors = new();
    private DungeonEditorCorridorMode _mode = DungeonEditorCorridorMode.Auto;
    private int _width = 3;
    private int _nextId = 1;
    private bool _busy;
    private int _presetVersion;
    private string _status = string.Empty;

    public DungeonEditorEui()
    {
        IoCManager.InjectDependencies(this);
        _editor = _entMan.System<DungeonEditorSystem>();
        _maps = _entMan.System<SharedMapSystem>();
        _transform = _entMan.System<SharedTransformSystem>();
        _pvs = _entMan.System<PvsOverrideSystem>();
        _sawmill = Logger.GetSawmill("dungeon_editor");
    }

    public override void Opened()
    {
        base.Opened();

        // Not initialised, so the preview stays paused: spawners show as markers, nothing ticks.
        _map = _maps.CreateMap(out _, runMapInit: false);
        _entMan.System<MetaDataSystem>().SetEntityName(_map.Value, "Dungeon editor preview");
        _presetGrid = _mapManager.CreateGridEntity(_entMan.GetComponent<MapComponent>(_map.Value).MapId).Owner;
        _editGrid = _mapManager.CreateGridEntity(_entMan.GetComponent<MapComponent>(_map.Value).MapId).Owner;

        // The whole preview map is sent to this admin regardless of where they are.
        _pvs.AddSessionOverride(_map.Value, Player);

        _status = Loc.GetString("dungeon-editor-status-ready");
        StateDirty();
    }

    public override void Closed()
    {
        base.Closed();

        if (_map != null)
        {
            _pvs.RemoveSessionOverride(_map.Value, Player);
            _entMan.DeleteEntity(_map.Value);
        }
    }

    public override EuiStateBase GetNewState()
    {
        return new DungeonEditorEuiState
        {
            Map = _entMan.GetNetEntity(_map),
            Tick = _timing.CurTick,
            Preset = _preset,
            Seed = _seed,
            Rooms = _rooms.Select(r => new DungeonEditorRoom(r.Id, r.Proto, r.Origin, r.Rotation)).ToList(),
            Painted = _painted.ToList(),
            Corridors = _corridors.ToList(),
            Shape = _shape.ToList(),
            Mode = _mode,
            CorridorWidth = _width,
            Busy = _busy,
            Status = _status,
            PreviewRoom = _previewRoom,
            PreviewCenter = PreviewCenter(),
        };
    }

    public override void HandleMessage(EuiMessageBase msg)
    {
        base.HandleMessage(msg);

        // Re-checked on every message: permissions can be taken away while the window is open.
        if (!_admin.HasAdminFlag(Player, AdminFlags.Mapping))
        {
            Close();
            return;
        }

        switch (msg)
        {
            case DungeonEditorPlaceRoomMessage place:
                if (!_proto.HasIndex<DungeonRoomPrototype>(place.Proto))
                    return;

                _rooms.Add(new DungeonEditorRoom(_nextId++, place.Proto, place.Origin, place.Rotation & 3));
                RebuildEditable();
                break;

            case DungeonEditorMoveRoomMessage move:
                var room = _rooms.FirstOrDefault(r => r.Id == move.Id);

                if (room == null)
                    return;

                room.Origin = move.Origin;
                room.Rotation = move.Rotation & 3;
                RebuildEditable();
                break;

            case DungeonEditorRemoveRoomMessage remove:
                _rooms.RemoveAll(r => r.Id == remove.Id);
                RebuildEditable();
                break;

            case DungeonEditorPaintMessage paint:
                // A hard cap so a broken client cannot make us carve the whole map.
                foreach (var tile in paint.Tiles.Take(4096))
                {
                    if (paint.Erase)
                        _painted.Remove(tile);
                    else
                        _painted.Add(tile);
                }

                RebuildEditable();
                break;

            case DungeonEditorCorridorSettingsMessage settings:
                _mode = settings.Mode;
                _width = Math.Clamp(settings.Width, 1, 5);
                RebuildEditable();
                break;

            case DungeonEditorClearMessage:
                _preset = null;
                _rooms.Clear();
                _painted.Clear();
                _shape.Clear();
                RecreateGrid(ref _presetGrid);
                RebuildEditable();
                break;

            case DungeonEditorGenerateMessage generate:
                GeneratePreset(generate.Preset, generate.Seed);
                break;

            case DungeonEditorShapeMessage shape:
                if (shape.Clear)
                    _shape.Clear();

                foreach (var tile in shape.Tiles.Take(4096))
                {
                    if (shape.Erase)
                        _shape.Remove(tile);
                    else if (_shape.Count < MaxShapeTiles)
                        _shape.Add(tile);
                }

                _status = _shape.Count == 0
                    ? Loc.GetString("dungeon-editor-status-shape-cleared")
                    : Loc.GetString("dungeon-editor-status-shape", ("tiles", _shape.Count));
                StateDirty();
                break;

            case DungeonEditorPreviewRoomMessage preview:
                ShowPreview(preview.Proto);
                break;

            case DungeonEditorApplyMessage apply:
                Apply(apply.Target);
                break;
        }
    }

    private void RecreateGrid(ref EntityUid? grid)
    {
        if (_map == null)
            return;

        if (grid != null)
            _entMan.DeleteEntity(grid.Value);

        grid = _mapManager.CreateGridEntity(_entMan.GetComponent<MapComponent>(_map.Value).MapId).Owner;
    }

    /// <summary>
    /// Spawns one atlas room on its own grid so the admin sees what is inside it before placing it.
    /// </summary>
    private void ShowPreview(string? proto)
    {
        if (proto != null && !_proto.HasIndex<DungeonRoomPrototype>(proto))
            return;

        if (proto == _previewRoom && _previewGrid != null)
            return;

        _previewRoom = proto;

        if (_previewGrid != null)
        {
            _entMan.DeleteEntity(_previewGrid.Value);
            _previewGrid = null;
        }

        if (proto != null && _map != null)
        {
            RecreateGrid(ref _previewGrid);
            var gridUid = _previewGrid!.Value;
            _transform.SetWorldPosition(gridUid, PreviewOffset);
            _editor.BuildRooms(gridUid, _entMan.GetComponent<MapGridComponent>(gridUid),
                new[] { new DungeonEditorRoom(0, proto, Vector2i.Zero, 0) }, Vector2i.Zero);
        }

        StateDirty();
    }

    private Vector2 PreviewCenter()
    {
        if (_previewRoom == null || !_proto.TryIndex<DungeonRoomPrototype>(_previewRoom, out var room))
            return PreviewOffset;

        return PreviewOffset + (Vector2) room.Size / 2f;
    }

    /// <summary>
    /// Rebuilds rooms and corridors from scratch on their own grid; fast enough to run on every edit.
    /// </summary>
    private void RebuildEditable()
    {
        RecreateGrid(ref _editGrid);

        if (_editGrid is not { } gridUid)
            return;

        var grid = _entMan.GetComponent<MapGridComponent>(gridUid);
        _editor.BuildRooms(gridUid, grid, _rooms, Vector2i.Zero);
        var (corridor, doors) = _editor.PlanCorridors(_rooms, _mode, _width, _painted);
        _editor.BuildCorridors(gridUid, grid, _rooms, corridor, doors, Vector2i.Zero);
        _corridors = corridor;
        _status = Loc.GetString("dungeon-editor-status-layout", ("rooms", _rooms.Count), ("corridor", corridor.Count));
        StateDirty();
    }

    private async void GeneratePreset(string? preset, int seed)
    {
        if (preset != null && !_proto.HasIndex<DungeonConfigPrototype>(preset))
            return;

        _preset = preset;
        _seed = seed;
        var version = ++_presetVersion;
        RecreateGrid(ref _presetGrid);

        if (preset == null || _presetGrid is not { } gridUid)
        {
            StateDirty();
            return;
        }

        _busy = true;
        _status = Loc.GetString("dungeon-editor-status-generating", ("preset", preset), ("seed", seed));
        StateDirty();

        try
        {
            var shaped = _shape.Count > 0 && _editor.SupportsShape(preset);
            await _editor.GeneratePreset(gridUid, _entMan.GetComponent<MapGridComponent>(gridUid), preset, seed, Vector2i.Zero,
                shaped ? _shape : null);
            _status = Loc.GetString("dungeon-editor-status-generated", ("preset", preset), ("seed", seed));

            if (shaped)
                _status += "\n" + Loc.GetString("dungeon-editor-status-shaped", ("tiles", _shape.Count));
            else if (_shape.Count > 0)
                _status += "\n" + Loc.GetString("dungeon-editor-status-shape-unsupported");
        }
        catch (Exception e)
        {
            _sawmill.Error($"Preset {preset} failed: {e}");
            _status = Loc.GetString("dungeon-editor-status-failed", ("error", e.Message));
        }

        // A newer generation or the window closing made this one stale.
        if (version != _presetVersion || IsShutDown)
            return;

        _busy = false;
        StateDirty();
    }

    private async void Apply(DungeonEditorApplyTarget target)
    {
        if (_busy)
            return;

        if (_preset == null && _rooms.Count == 0)
        {
            _status = Loc.GetString("dungeon-editor-status-empty");
            StateDirty();
            return;
        }

        EntityUid gridUid;
        Vector2 focus;
        var center = LayoutCenter();

        if (target == DungeonEditorApplyTarget.NewMap)
        {
            var mapUid = _maps.CreateMap(out var mapId);
            _entMan.System<MetaDataSystem>().SetEntityName(mapUid, "Dungeon editor");
            gridUid = _mapManager.CreateGridEntity(mapId).Owner;
            focus = center;

            if (Player.AttachedEntity is { } admin)
                _transform.SetMapCoordinates(admin, new MapCoordinates(center, mapId));
        }
        else
        {
            if (Player.AttachedEntity is not { } admin)
                return;

            var adminCoords = _transform.GetMapCoordinates(admin);
            gridUid = _mapManager.CreateGridEntity(adminCoords.MapId).Owner;
            // Put the layout centre on the admin, snapped to whole tiles.
            focus = (adminCoords.Position - center).Rounded();
            _transform.SetWorldPosition(gridUid, focus);
        }

        _entMan.System<MetaDataSystem>().SetEntityName(gridUid, _preset ?? "Dungeon");
        _busy = true;
        _status = Loc.GetString("dungeon-editor-status-applying");
        StateDirty();

        try
        {
            await _editor.Build(gridUid, _entMan.GetComponent<MapGridComponent>(gridUid), _preset, _seed, _rooms,
                _mode, _width, _painted, Vector2i.Zero,
                _preset != null && _shape.Count > 0 && _editor.SupportsShape(_preset) ? _shape : null);
            _status = Loc.GetString("dungeon-editor-status-applied");
            _sawmill.Info($"{Player.Name} built a dungeon from the editor ({_rooms.Count} rooms, preset {_preset ?? "none"})");
        }
        catch (Exception e)
        {
            _sawmill.Error($"Applying the dungeon failed: {e}");
            _status = Loc.GetString("dungeon-editor-status-failed", ("error", e.Message));
        }

        if (IsShutDown)
            return;

        _busy = false;
        StateDirty();
    }

    /// <summary>
    /// Middle of the rooms (or the origin, where presets are generated, when there are none).
    /// </summary>
    private Vector2 LayoutCenter()
    {
        if (_rooms.Count == 0)
            return Vector2.Zero;

        var rects = _rooms.Select(_editor.GetRect).ToList();
        var box = rects[0];

        foreach (var rect in rects)
        {
            box = box.Union(rect);
        }

        return box.Center;
    }
}
