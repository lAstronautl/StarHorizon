using System.Linq;
using System.Numerics;
using Content.Client.Markers;
using Content.Client.Viewport;
using Content.Shared._Horizon.DungeonEditor;
using Content.Shared.Procedural;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Client._Horizon.DungeonEditor;

/// <summary>
/// Dungeon editor: pick a preset + seed or start empty, drag atlas rooms onto the live preview,
/// let corridors build themselves or paint them, then build the result on a new map or next to you.
/// </summary>
public sealed class DungeonEditorWindow : DefaultWindow
{
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly IRobustRandom _random = default!;
    [Dependency] private readonly IEntityManager _entMan = default!;

    public readonly DungeonEditorCanvas Canvas;
    public readonly DungeonEditorRoomPreview Preview = new();

    public event Action<string?, int>? OnGenerate;
    public event Action? OnClear;
    public event Action<int>? OnRemove;
    public event Action<int, Vector2i, int>? OnRotate;
    public event Action<DungeonEditorCorridorMode, int>? OnCorridorSettings;
    public event Action<DungeonEditorApplyTarget>? OnApply;
    public event Action<string?>? OnPreview;
    public event Action? OnClearShape;

    private readonly OptionButton _preset = new() { HorizontalExpand = true };
    private readonly LineEdit _seed = new() { PlaceHolder = "seed", MinWidth = 90 };
    private readonly Button _generate = new();
    private readonly LineEdit _search = new() { HorizontalExpand = true };
    private readonly OptionButton _atlas = new() { HorizontalExpand = true };
    private readonly ItemList _rooms = new() { VerticalExpand = true, MinHeight = 180, SelectMode = ItemList.ItemListSelectMode.Single };
    private readonly Label _selected = new();
    private readonly Button _rotate = new();
    private readonly Button _delete = new();
    private readonly Button _auto = new() { ToggleMode = true, HorizontalExpand = true };
    private readonly Button _manual = new() { ToggleMode = true, HorizontalExpand = true };
    private readonly OptionButton _width = new();
    private readonly Button _select = new() { ToggleMode = true, HorizontalExpand = true };
    private readonly Button _brush = new() { ToggleMode = true, HorizontalExpand = true };
    private readonly Button _eraser = new() { ToggleMode = true, HorizontalExpand = true };
    private readonly Button _shapeBrush = new() { ToggleMode = true, HorizontalExpand = true };
    private readonly Button _shapeEraser = new() { ToggleMode = true, HorizontalExpand = true };
    private readonly Button _shapeRect = new() { ToggleMode = true, HorizontalExpand = true };
    private readonly Button _shapeEllipse = new() { ToggleMode = true, HorizontalExpand = true };
    private readonly OptionButton _brushSize = new() { HorizontalExpand = true };
    private readonly Label _shapeInfo = new() { FontColorOverride = Color.Gray };
    private readonly Button _applyNew = new() { HorizontalExpand = true };
    private readonly Button _applyHere = new() { HorizontalExpand = true };
    private readonly Label _status = new() { FontColorOverride = Color.LightGray };
    private readonly Label _previewInfo = new() { FontColorOverride = Color.Gray, ClipText = true };
    private readonly CheckBox _markers = new();
    private readonly CheckBox _outlines = new() { Pressed = true };

    /// <summary>Marker visibility before the editor opened, put back when it closes.</summary>
    private readonly bool _markersBefore;

    private readonly List<string> _presets;
    private readonly List<string> _atlases;
    private readonly int[] _widths = { 1, 3, 5 };

    private DungeonEditorCorridorMode _mode;
    private int _corridorWidth = 3;
    private bool _centered;

    public DungeonEditorWindow()
    {
        IoCManager.InjectDependencies(this);
        Title = Loc.GetString("dungeon-editor-title");
        SetSize = new Vector2(1280, 800);
        MinSize = new Vector2(900, 550);

        var viewport = new ScalingViewport
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            MouseFilter = MouseFilterMode.Ignore,
            ViewportSize = new Vector2i(1024, 768),
            RenderScaleMode = ScalingViewportRenderScaleMode.CeilInt,
        };
        Canvas = new DungeonEditorCanvas(viewport);

        var view = new Control { HorizontalExpand = true, VerticalExpand = true };
        view.AddChild(viewport);
        view.AddChild(Canvas);

        // Presets: every dungeon config (derelict stations, planet complexes, vanilla dungeons...).
        _presets = _proto.EnumeratePrototypes<DungeonConfigPrototype>().Select(p => p.ID).OrderBy(i => i).ToList();
        _preset.AddItem(Loc.GetString("dungeon-editor-no-preset"), 0);

        for (var i = 0; i < _presets.Count; i++)
        {
            _preset.AddItem(_presets[i], i + 1);
        }

        _preset.OnItemSelected += args => _preset.SelectId(args.Id);
        _seed.Text = _random.Next(100000).ToString();

        _generate.Text = Loc.GetString("dungeon-editor-generate");
        _generate.OnPressed += _ =>
        {
            var id = _preset.SelectedId;
            int.TryParse(_seed.Text, out var seed);
            OnGenerate?.Invoke(id == 0 ? null : _presets[id - 1], seed);
        };

        var randomSeed = new Button { Text = Loc.GetString("dungeon-editor-random-seed") };
        randomSeed.OnPressed += _ => _seed.Text = _random.Next(100000).ToString();

        var clear = new Button { Text = Loc.GetString("dungeon-editor-clear") };
        clear.OnPressed += _ => OnClear?.Invoke();

        // Room database: every atlas room, filterable by atlas file and text.
        _atlases = _proto.EnumeratePrototypes<DungeonRoomPrototype>()
            .Select(r => r.AtlasPath.FilenameWithoutExtension)
            .Distinct()
            .OrderBy(a => a)
            .ToList();
        _atlas.AddItem(Loc.GetString("dungeon-editor-all-atlases"), 0);

        for (var i = 0; i < _atlases.Count; i++)
        {
            _atlas.AddItem(_atlases[i], i + 1);
        }

        _atlas.OnItemSelected += args =>
        {
            _atlas.SelectId(args.Id);
            RefreshRooms();
        };
        _search.PlaceHolder = Loc.GetString("dungeon-editor-search");
        _search.OnTextChanged += _ => RefreshRooms();
        _rooms.OnItemSelected += args =>
        {
            if (_rooms[args.ItemIndex].Metadata is string id)
            {
                Canvas.BeginPlacing(id);
                OnPreview?.Invoke(id);
            }
        };

        // Spawners and other markers: the preview map is never initialised, so they stay markers and show
        // what the room will spawn. Shown by default while the editor is open.
        var markers = _entMan.System<MarkerSystem>();
        _markersBefore = markers.MarkersVisible;
        _markers.Text = Loc.GetString("dungeon-editor-show-markers");
        _markers.Pressed = true;
        markers.MarkersVisible = true;
        _markers.OnToggled += args => _entMan.System<MarkerSystem>().MarkersVisible = args.Pressed;

        _outlines.Text = Loc.GetString("dungeon-editor-show-outlines");
        _outlines.OnToggled += args => Canvas.ShowOutlines = args.Pressed;

        _rotate.Text = Loc.GetString("dungeon-editor-rotate");
        _rotate.OnPressed += _ =>
        {
            if (Canvas.Selected is { } id && Canvas.Rooms.FirstOrDefault(r => r.Id == id) is { } room)
                OnRotate?.Invoke(id, room.Origin, DungeonEditorRoom.NextRotation(room.Rotation));
        };
        _delete.Text = Loc.GetString("dungeon-editor-delete");
        _delete.OnPressed += _ =>
        {
            if (Canvas.Selected is { } id)
                OnRemove?.Invoke(id);
        };

        _auto.Text = Loc.GetString("dungeon-editor-corridors-auto");
        _manual.Text = Loc.GetString("dungeon-editor-corridors-manual");
        _auto.OnPressed += _ => SetCorridors(DungeonEditorCorridorMode.Auto, _corridorWidth);
        _manual.OnPressed += _ => SetCorridors(DungeonEditorCorridorMode.Manual, _corridorWidth);

        foreach (var w in _widths)
        {
            _width.AddItem(w.ToString(), w);
        }

        _width.SelectId(3);
        _width.OnItemSelected += args =>
        {
            _width.SelectId(args.Id);
            SetCorridors(_mode, args.Id);
        };

        _select.Text = Loc.GetString("dungeon-editor-tool-select");
        _brush.Text = Loc.GetString("dungeon-editor-tool-brush");
        _eraser.Text = Loc.GetString("dungeon-editor-tool-eraser");
        _select.OnPressed += _ => SetTool(DungeonEditorTool.Select);
        _brush.OnPressed += _ => SetTool(DungeonEditorTool.Brush);
        _eraser.OnPressed += _ => SetTool(DungeonEditorTool.Eraser);

        // Station outline: presets that build stations with corridors are generated inside it.
        _shapeBrush.Text = Loc.GetString("dungeon-editor-tool-shape-brush");
        _shapeEraser.Text = Loc.GetString("dungeon-editor-tool-shape-eraser");
        _shapeRect.Text = Loc.GetString("dungeon-editor-tool-shape-rect");
        _shapeEllipse.Text = Loc.GetString("dungeon-editor-tool-shape-ellipse");
        _shapeBrush.OnPressed += _ => SetTool(DungeonEditorTool.ShapeBrush);
        _shapeEraser.OnPressed += _ => SetTool(DungeonEditorTool.ShapeEraser);
        _shapeRect.OnPressed += _ => SetTool(DungeonEditorTool.ShapeRect);
        _shapeEllipse.OnPressed += _ => SetTool(DungeonEditorTool.ShapeEllipse);

        foreach (var radius in new[] { 0, 1, 2, 4, 7 })
        {
            _brushSize.AddItem(Loc.GetString("dungeon-editor-brush-size", ("size", radius * 2 + 1)), radius);
        }

        _brushSize.SelectId(Canvas.BrushRadius);
        _brushSize.OnItemSelected += args =>
        {
            _brushSize.SelectId(args.Id);
            Canvas.BrushRadius = args.Id;
        };

        var clearShape = new Button { Text = Loc.GetString("dungeon-editor-shape-clear"), HorizontalExpand = true };
        clearShape.OnPressed += _ =>
        {
            Canvas.Shape.Clear();
            OnClearShape?.Invoke();
        };

        _applyNew.Text = Loc.GetString("dungeon-editor-apply-new-map");
        _applyHere.Text = Loc.GetString("dungeon-editor-apply-here");
        _applyNew.OnPressed += _ => OnApply?.Invoke(DungeonEditorApplyTarget.NewMap);
        _applyHere.OnPressed += _ => OnApply?.Invoke(DungeonEditorApplyTarget.AtAdmin);

        Canvas.OnSelect += _ =>
        {
            UpdateSelected();

            if (Canvas.Selected is { } selected && Canvas.Rooms.FirstOrDefault(r => r.Id == selected) is { } picked)
                OnPreview?.Invoke(picked.Proto);
        };

        var side = new BoxContainer
        {
            Orientation = BoxContainer.LayoutOrientation.Vertical,
            MinWidth = 330,
            MaxWidth = 330,
            SeparationOverride = 4,
        };

        side.AddChild(Header("dungeon-editor-source"));
        side.AddChild(_preset);
        side.AddChild(Row(_seed, randomSeed, _generate));
        side.AddChild(clear);

        side.AddChild(Header("dungeon-editor-rooms"));
        side.AddChild(_search);
        side.AddChild(_atlas);
        side.AddChild(_rooms);
        side.AddChild(Preview);
        side.AddChild(_previewInfo);
        side.AddChild(_selected);
        side.AddChild(Row(_rotate, _delete));

        side.AddChild(Header("dungeon-editor-corridors"));
        side.AddChild(Row(_auto, _manual));
        side.AddChild(Row(new Label { Text = Loc.GetString("dungeon-editor-corridor-width") }, _width));
        side.AddChild(Row(_select, _brush, _eraser));

        side.AddChild(Header("dungeon-editor-shape"));
        side.AddChild(Row(_shapeBrush, _shapeEraser));
        side.AddChild(Row(_shapeRect, _shapeEllipse));
        side.AddChild(Row(_brushSize, clearShape));
        side.AddChild(_shapeInfo);

        side.AddChild(Header("dungeon-editor-view"));
        side.AddChild(Row(_markers, _outlines));

        side.AddChild(Header("dungeon-editor-apply"));
        side.AddChild(Row(_applyNew, _applyHere));
        side.AddChild(_status);
        side.AddChild(new Label
        {
            Text = Loc.GetString("dungeon-editor-hint"),
            FontColorOverride = Color.Gray,
        });

        var root = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Horizontal, SeparationOverride = 6 };
        // The side panel grew taller than small windows: let it scroll instead of squashing the room list.
        var sideScroll = new ScrollContainer { HScrollEnabled = false, MinWidth = 345, MaxWidth = 345, VerticalExpand = true };
        sideScroll.AddChild(side);
        root.AddChild(sideScroll);
        root.AddChild(view);
        Contents.AddChild(root);

        SetTool(DungeonEditorTool.Select);
        SetCorridorButtons(DungeonEditorCorridorMode.Auto);
        RefreshRooms();
        UpdateSelected();
    }

    private static Label Header(string loc)
    {
        return new Label { Text = Loc.GetString(loc), StyleClasses = { "LabelHeading" } };
    }

    private static BoxContainer Row(params Control[] children)
    {
        var row = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Horizontal, SeparationOverride = 4 };

        foreach (var child in children)
        {
            row.AddChild(child);
        }

        return row;
    }

    private void SetTool(DungeonEditorTool tool)
    {
        Canvas.Tool = tool;
        _select.Pressed = tool == DungeonEditorTool.Select;
        _brush.Pressed = tool == DungeonEditorTool.Brush;
        _eraser.Pressed = tool == DungeonEditorTool.Eraser;
        _shapeBrush.Pressed = tool == DungeonEditorTool.ShapeBrush;
        _shapeEraser.Pressed = tool == DungeonEditorTool.ShapeEraser;
        _shapeRect.Pressed = tool == DungeonEditorTool.ShapeRect;
        _shapeEllipse.Pressed = tool == DungeonEditorTool.ShapeEllipse;

        // Painting corridors only makes sense with manual corridors.
        if (tool is DungeonEditorTool.Brush or DungeonEditorTool.Eraser && _mode != DungeonEditorCorridorMode.Manual)
            SetCorridors(DungeonEditorCorridorMode.Manual, _corridorWidth);
    }

    private void SetCorridors(DungeonEditorCorridorMode mode, int width)
    {
        _mode = mode;
        _corridorWidth = width;
        SetCorridorButtons(mode);
        OnCorridorSettings?.Invoke(mode, width);
    }

    private void SetCorridorButtons(DungeonEditorCorridorMode mode)
    {
        _auto.Pressed = mode == DungeonEditorCorridorMode.Auto;
        _manual.Pressed = mode == DungeonEditorCorridorMode.Manual;
    }

    private void RefreshRooms()
    {
        var filter = _search.Text.Trim();
        var atlas = _atlas.SelectedId == 0 ? null : _atlases[_atlas.SelectedId - 1];
        _rooms.Clear();

        foreach (var room in _proto.EnumeratePrototypes<DungeonRoomPrototype>()
                     .Where(r => atlas == null || r.AtlasPath.FilenameWithoutExtension == atlas)
                     .Where(r => filter.Length == 0 ||
                                 r.ID.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                                 r.Tags.Any(t => t.Id.Contains(filter, StringComparison.OrdinalIgnoreCase)))
                     .OrderBy(r => r.ID))
        {
            var tags = room.Tags.Count > 0 ? $" [{string.Join(", ", room.Tags.Select(t => t.Id))}]" : string.Empty;
            _rooms.AddItem($"{room.ID} {room.Size.X}x{room.Size.Y}{tags}").Metadata = room.ID;
        }
    }

    private void UpdateSelected()
    {
        var room = Canvas.Selected is { } id ? Canvas.Rooms.FirstOrDefault(r => r.Id == id) : null;
        _selected.Text = room == null
            ? Loc.GetString("dungeon-editor-nothing-selected")
            : Loc.GetString("dungeon-editor-selected", ("room", room.Proto), ("x", room.Origin.X), ("y", room.Origin.Y));
        _rotate.Disabled = room == null;
        _delete.Disabled = room == null;
    }

    /// <summary>Asks the server to show <paramref name="proto"/> in the side preview.</summary>
    public void RequestPreview(string? proto)
    {
        OnPreview?.Invoke(proto);
    }

    /// <summary>Room currently shown in the side preview.</summary>
    public string? PreviewRoom { get; private set; }

    public bool MarkersShown => _markers.Pressed;

    public void SetMarkersShown(bool shown)
    {
        _markers.Pressed = shown;
        _entMan.System<MarkerSystem>().MarkersVisible = shown;
    }

    public void SetMap(MapId map)
    {
        Canvas.SetMap(map);
        Preview.SetMap(map);
    }

    /// <summary>Puts marker visibility back the way it was before the editor opened.</summary>
    public void RestoreMarkers()
    {
        _entMan.System<MarkerSystem>().MarkersVisible = _markersBefore;
    }

    private void UpdatePreview(DungeonEditorEuiState state)
    {
        PreviewRoom = state.PreviewRoom;
        if (state.PreviewRoom != null && _proto.TryIndex<DungeonRoomPrototype>(state.PreviewRoom, out var room))
        {
            Preview.Show(room.ID, state.PreviewCenter, room.Size);
            var tags = room.Tags.Count > 0 ? string.Join(", ", room.Tags.Select(t => t.Id)) : "-";
            _previewInfo.Text = Loc.GetString("dungeon-editor-preview-info",
                ("room", room.ID), ("x", room.Size.X), ("y", room.Size.Y), ("atlas", room.AtlasPath.FilenameWithoutExtension), ("tags", tags));
        }
        else
        {
            Preview.Show(null, state.PreviewCenter, Vector2i.One);
            _previewInfo.Text = string.Empty;
        }
    }

    public void ApplyState(DungeonEditorEuiState state)
    {
        UpdatePreview(state);
        Canvas.Rooms = state.Rooms;
        Canvas.Painted = state.Painted.ToHashSet();
        Canvas.Corridors = state.Corridors.ToHashSet();
        Canvas.Shape = state.Shape.ToHashSet();
        _shapeInfo.Text = state.Shape.Count == 0
            ? Loc.GetString("dungeon-editor-shape-none")
            : Loc.GetString("dungeon-editor-shape-tiles", ("tiles", state.Shape.Count));

        if (Canvas.Selected is { } id && state.Rooms.All(r => r.Id != id))
            Canvas.Selected = null;

        _mode = state.Mode;
        _corridorWidth = state.CorridorWidth;
        SetCorridorButtons(state.Mode);
        _width.SelectId(state.CorridorWidth);
        _status.Text = state.Status;
        _generate.Disabled = state.Busy;
        _applyNew.Disabled = state.Busy;
        _applyHere.Disabled = state.Busy;
        UpdateSelected();

        // Look at the middle of the rooms the first time there is something to look at.
        if (!_centered && state.Rooms.Count > 0)
        {
            _centered = true;
            var first = state.Rooms[0];
            Canvas.CenterOn(first.Origin);
        }
    }
}
