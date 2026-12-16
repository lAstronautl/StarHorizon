using Content.Client.Eui;
using Content.Shared._Horizon.DungeonEditor;
using Content.Shared.Eui;
using JetBrains.Annotations;
using Robust.Client.Timing;
using Robust.Shared.Map.Components;

namespace Content.Client._Horizon.DungeonEditor;

[UsedImplicitly]
public sealed class DungeonEditorEui : BaseEui
{
    [Dependency] private readonly IEntityManager _entMan = default!;
    [Dependency] private readonly IClientGameTiming _timing = default!;

    private readonly DungeonEditorWindow _window;
    private DungeonEditorEuiState? _pendingMap;

    public DungeonEditorEui()
    {
        IoCManager.InjectDependencies(this);
        _window = new DungeonEditorWindow();

        _window.OnClose += () => SendMessage(new CloseEuiMessage());
        _window.OnGenerate += (preset, seed) => SendMessage(new DungeonEditorGenerateMessage { Preset = preset, Seed = seed });
        _window.OnClear += () => SendMessage(new DungeonEditorClearMessage());
        _window.OnRemove += id => SendMessage(new DungeonEditorRemoveRoomMessage { Id = id });
        _window.OnRotate += (id, origin, rotation) =>
            SendMessage(new DungeonEditorMoveRoomMessage { Id = id, Origin = origin, Rotation = rotation });
        _window.OnCorridorSettings += (mode, width) =>
            SendMessage(new DungeonEditorCorridorSettingsMessage { Mode = mode, Width = width });
        _window.OnApply += target => SendMessage(new DungeonEditorApplyMessage { Target = target });
        _window.OnPreview += proto => SendMessage(new DungeonEditorPreviewRoomMessage { Proto = proto });
        _window.OnClearShape += () => SendMessage(new DungeonEditorShapeMessage { Clear = true });
        _window.Canvas.OnShape += (tiles, erase) =>
            SendMessage(new DungeonEditorShapeMessage { Tiles = tiles, Erase = erase });

        _window.Canvas.OnPlace += (proto, origin, rotation) =>
            SendMessage(new DungeonEditorPlaceRoomMessage { Proto = proto, Origin = origin, Rotation = rotation });
        _window.Canvas.OnMove += (id, origin, rotation) =>
            SendMessage(new DungeonEditorMoveRoomMessage { Id = id, Origin = origin, Rotation = rotation });
        _window.Canvas.OnFrame += TryResolveMap;
        _window.Canvas.OnPaint += (tiles, erase) =>
            SendMessage(new DungeonEditorPaintMessage { Tiles = tiles, Erase = erase });
    }

    public override void Opened()
    {
        base.Opened();
        _window.OpenCentered();
    }

    public override void Closed()
    {
        base.Closed();
        _window.RestoreMarkers();
        _window.Close();
    }

    public override void HandleState(EuiStateBase state)
    {
        if (state is not DungeonEditorEuiState editor)
            return;

        _window.ApplyState(editor);
        _pendingMap = editor;
        TryResolveMap();
    }

    /// <summary>
    /// EUI states can arrive before the game state with the preview map; try again until the map exists here.
    /// </summary>
    private void TryResolveMap()
    {
        if (_pendingMap == null || _timing.LastRealTick < _pendingMap.Tick)
            return;

        if (_entMan.TryGetEntity(_pendingMap.Map, out var map) &&
            _entMan.TryGetComponent<MapComponent>(map, out var mapComp))
        {
            _window.SetMap(mapComp.MapId);
            _pendingMap = null;
        }
    }
}
