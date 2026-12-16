using System.Linq;
using System.Numerics;
using Content.Client.Viewport;
using Content.Shared._Horizon.DungeonEditor;
using Content.Shared.Procedural;
using Robust.Client.Graphics;
using Robust.Client.Input;
using Robust.Client.UserInterface;
using Robust.Shared.Input;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Client._Horizon.DungeonEditor;

public enum DungeonEditorTool : byte
{
    Select,
    Brush,
    Eraser,

    /// <summary>Draws the station outline with a round brush of <see cref="DungeonEditorCanvas.BrushRadius"/>.</summary>
    ShapeBrush,
    ShapeEraser,

    /// <summary>Drag to add a filled rectangle / ellipse to the outline.</summary>
    ShapeRect,
    ShapeEllipse,
}

/// <summary>
/// Transparent layer over the preview viewport: pans/zooms the editor eye, drags rooms (from the room list or
/// already placed ones), paints corridors and outlines the rooms over their real sprites.
/// </summary>
public sealed class DungeonEditorCanvas : Control
{
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly IInputManager _input = default!;
    [Dependency] private readonly IUserInterfaceManager _ui = default!;

    private readonly ScalingViewport _viewport;
    private readonly FixedEye _eye = new() { DrawFov = false, DrawLight = false };

    public MapId MapId = MapId.Nullspace;
    public DungeonEditorTool Tool = DungeonEditorTool.Select;
    public List<DungeonEditorRoom> Rooms = new();
    public HashSet<Vector2i> Painted = new();
    public HashSet<Vector2i> Corridors = new();
    public HashSet<Vector2i> Shape = new();

    /// <summary>Radius in tiles of the outline brush/eraser (0 = one tile).</summary>
    public int BrushRadius = 2;
    public int? Selected;

    /// <summary>Draw corridor/painted tiles and room frames over the sprites.</summary>
    public bool ShowOutlines = true;

    public event Action<string, Vector2i, int>? OnPlace;
    public event Action<int, Vector2i, int>? OnMove;
    public event Action<int?>? OnSelect;
    public event Action<List<Vector2i>, bool>? OnPaint;
    public event Action<List<Vector2i>, bool>? OnShape;
    public event Action? OnFrame;

    /// <summary>Room from the list that follows the cursor until dropped.</summary>
    private string? _placing;
    private int _placingRotation;

    /// <summary>True while the button that picked the room in the list is still held: releasing over the map drops it.</summary>
    private bool _placingByDrag;

    private int? _dragId;
    private Vector2i _dragGrab;
    private int _dragRotation;

    private bool _panning;
    private Vector2 _lastPixel;

    private readonly HashSet<Vector2i> _stroke = new();
    private bool _painting;

    /// <summary>Start corner of a rectangle/ellipse being dragged out.</summary>
    private Vector2i? _figureStart;

    private bool ShapeTool => Tool is DungeonEditorTool.ShapeBrush or DungeonEditorTool.ShapeEraser
        or DungeonEditorTool.ShapeRect or DungeonEditorTool.ShapeEllipse;

    private bool Erasing => Tool is DungeonEditorTool.Eraser or DungeonEditorTool.ShapeEraser;

    /// <summary>Tiles one dab of the current paint tool covers around <paramref name="center"/>.</summary>
    private IEnumerable<Vector2i> Dab(Vector2i center)
    {
        if (Tool is not (DungeonEditorTool.ShapeBrush or DungeonEditorTool.ShapeEraser) || BrushRadius <= 0)
        {
            yield return center;
            yield break;
        }

        var r = BrushRadius;

        for (var x = -r; x <= r; x++)
        {
            for (var y = -r; y <= r; y++)
            {
                if (x * x + y * y <= r * r + r)
                    yield return center + new Vector2i(x, y);
            }
        }
    }

    /// <summary>Filled rectangle or ellipse between two corners.</summary>
    public static List<Vector2i> Figure(Vector2i a, Vector2i b, bool ellipse)
    {
        var min = Vector2i.ComponentMin(a, b);
        var max = Vector2i.ComponentMax(a, b);
        var tiles = new List<Vector2i>();
        var cx = (min.X + max.X + 1) / 2f;
        var cy = (min.Y + max.Y + 1) / 2f;
        var rx = (max.X - min.X + 1) / 2f;
        var ry = (max.Y - min.Y + 1) / 2f;

        for (var x = min.X; x <= max.X; x++)
        {
            for (var y = min.Y; y <= max.Y; y++)
            {
                if (ellipse)
                {
                    var u = (x + 0.5f - cx) / rx;
                    var v = (y + 0.5f - cy) / ry;

                    if (u * u + v * v > 1f)
                        continue;
                }

                tiles.Add(new Vector2i(x, y));
            }
        }

        return tiles;
    }

    private bool _hovering;
    private Vector2i _hoverTile;
    private float _zoom = 1.5f;

    public DungeonEditorCanvas(ScalingViewport viewport)
    {
        IoCManager.InjectDependencies(this);
        _viewport = viewport;
        _viewport.Eye = _eye;
        _eye.Zoom = new Vector2(_zoom, _zoom);
        MouseFilter = MouseFilterMode.Stop;
        HorizontalExpand = true;
        VerticalExpand = true;
    }

    public void SetMap(MapId map)
    {
        if (MapId == map)
            return;

        MapId = map;
        _eye.Position = new MapCoordinates(_eye.Position.Position, map);
    }

    public void BeginPlacing(string proto)
    {
        _placing = proto;
        _placingRotation = 0;
        _placingByDrag = _input.IsKeyDown(Keyboard.Key.MouseLeft);
        _dragId = null;
    }

    public void CancelPlacing()
    {
        _placing = null;
        _placingByDrag = false;
    }

    public void CenterOn(Vector2 position)
    {
        _eye.Position = new MapCoordinates(position, MapId);
    }

    private Vector2i? PixelToTile(Vector2 pixel)
    {
        if (MapId == MapId.Nullspace)
            return null;

        var coords = _viewport.ScreenToMap(pixel);

        if (coords.MapId != MapId)
            return null;

        return new Vector2i((int) MathF.Floor(coords.Position.X), (int) MathF.Floor(coords.Position.Y));
    }

    private Vector2i RoomSize(string proto)
    {
        return _proto.TryIndex<DungeonRoomPrototype>(proto, out var room) ? room.Size : Vector2i.One;
    }

    private DungeonEditorRoom? RoomAt(Vector2i tile)
    {
        // Topmost (last placed) first, it is the one drawn over the others.
        for (var i = Rooms.Count - 1; i >= 0; i--)
        {
            var room = Rooms[i];
            var size = DungeonEditorRoom.Footprint(RoomSize(room.Proto), room.Rotation);

            if (new Box2i(room.Origin, room.Origin + size).ContainsTile(tile))
                return room;
        }

        return null;
    }

    /// <summary>Origin that keeps the cursor near the middle of a room being placed.</summary>
    private Vector2i PlacingOrigin()
    {
        var size = DungeonEditorRoom.Footprint(RoomSize(_placing!), _placingRotation);
        return _hoverTile - size / 2;
    }

    protected override void KeyBindDown(GUIBoundKeyEventArgs args)
    {
        base.KeyBindDown(args);
        var pixel = args.PointerLocation.Position;
        var tile = PixelToTile(pixel);

        if (args.Function == EngineKeyFunctions.UIRightClick)
        {
            // Right click turns whatever is being held; otherwise it starts panning.
            if (_placing != null)
                _placingRotation = DungeonEditorRoom.NextRotation(_placingRotation);
            else if (_dragId != null)
                _dragRotation = DungeonEditorRoom.NextRotation(_dragRotation);
            else
            {
                _panning = true;
                _lastPixel = pixel;
            }

            args.Handle();
            return;
        }

        if (args.Function != EngineKeyFunctions.UIClick || tile == null)
            return;

        args.Handle();
        _hoverTile = tile.Value;

        if (_placing != null)
        {
            Drop();
            return;
        }

        switch (Tool)
        {
            case DungeonEditorTool.Select:
                var room = RoomAt(tile.Value);
                Selected = room?.Id;
                OnSelect?.Invoke(Selected);

                if (room != null)
                {
                    _dragId = room.Id;
                    _dragGrab = tile.Value - room.Origin;
                    _dragRotation = room.Rotation;
                }

                break;

            case DungeonEditorTool.Brush:
            case DungeonEditorTool.Eraser:
            case DungeonEditorTool.ShapeBrush:
            case DungeonEditorTool.ShapeEraser:
                _painting = true;
                _stroke.Clear();
                _stroke.UnionWith(Dab(tile.Value));
                break;

            case DungeonEditorTool.ShapeRect:
            case DungeonEditorTool.ShapeEllipse:
                _figureStart = tile.Value;
                break;
        }
    }

    protected override void KeyBindUp(GUIBoundKeyEventArgs args)
    {
        base.KeyBindUp(args);

        if (args.Function == EngineKeyFunctions.UIRightClick)
        {
            _panning = false;
            return;
        }

        if (args.Function != EngineKeyFunctions.UIClick)
            return;

        if (_dragId is { } id)
        {
            var room = Rooms.FirstOrDefault(r => r.Id == id);
            var origin = _hoverTile - _dragGrab;

            if (room != null && (origin != room.Origin || _dragRotation != room.Rotation))
            {
                // Show it at the new spot right away, the server confirms with the next state.
                room.Origin = origin;
                room.Rotation = _dragRotation;
                OnMove?.Invoke(id, origin, _dragRotation);
            }

            _dragId = null;
        }

        if (_painting)
        {
            _painting = false;

            if (ShapeTool)
            {
                SendShape(_stroke.ToList(), Erasing);
            }
            else
            {
                if (Erasing)
                    Painted.ExceptWith(_stroke);
                else
                    Painted.UnionWith(_stroke);

                OnPaint?.Invoke(_stroke.ToList(), Erasing);
            }

            _stroke.Clear();
        }

        if (_figureStart is { } start)
        {
            _figureStart = null;
            SendShape(Figure(start, _hoverTile, Tool == DungeonEditorTool.ShapeEllipse), false);
        }
    }

    /// <summary>Applies outline tiles locally right away and sends them in chunks the server accepts.</summary>
    private void SendShape(List<Vector2i> tiles, bool erase)
    {
        if (erase)
            Shape.ExceptWith(tiles);
        else
            Shape.UnionWith(tiles);

        for (var i = 0; i < tiles.Count; i += 4000)
        {
            OnShape?.Invoke(tiles.GetRange(i, Math.Min(4000, tiles.Count - i)), erase);
        }
    }

    private void Drop()
    {
        if (_placing == null)
            return;

        OnPlace?.Invoke(_placing, PlacingOrigin(), _placingRotation);

        // Shift keeps the room in hand to place several copies.
        if (!_input.IsKeyDown(Keyboard.Key.Shift))
            _placing = null;

        _placingByDrag = false;
    }

    protected override void MouseMove(GUIMouseMoveEventArgs args)
    {
        base.MouseMove(args);
        var pixel = args.GlobalPixelPosition.Position;

        if (_panning)
        {
            var before = _viewport.ScreenToMap(_lastPixel).Position;
            var after = _viewport.ScreenToMap(pixel).Position;
            _eye.Position = new MapCoordinates(_eye.Position.Position + before - after, MapId);
            _lastPixel = pixel;
        }

        if (PixelToTile(pixel) is { } tile)
        {
            _hoverTile = tile;

            if (_painting)
                _stroke.UnionWith(Dab(tile));
        }
    }

    protected override void MouseEntered()
    {
        base.MouseEntered();
        _hovering = true;
    }

    protected override void MouseExited()
    {
        base.MouseExited();
        _hovering = false;
        _panning = false;
    }

    protected override void MouseWheel(GUIMouseWheelEventArgs args)
    {
        base.MouseWheel(args);
        _zoom = Math.Clamp(_zoom - args.Delta.Y * 0.15f * _zoom, 0.25f, 8f);
        _eye.Zoom = new Vector2(_zoom, _zoom);
        args.Handle();
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        OnFrame?.Invoke();

        // Drag and drop from the room list: the press started on the list, the release lands here.
        if (_placing != null && _placingByDrag && !_input.IsKeyDown(Keyboard.Key.MouseLeft))
        {
            if (_hovering)
                Drop();
            else
                _placingByDrag = false; // released elsewhere: keep the room in hand, a click places it
        }
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);

        if (MapId == MapId.Nullspace)
            return;

        var font = _ui.ThemeDefaults.DefaultFont;

        UIBox2 TileBox(Vector2i bottomLeft, Vector2i size)
        {
            var a = _viewport.WorldToScreen(bottomLeft) - GlobalPixelPosition;
            var b = _viewport.WorldToScreen(bottomLeft + size) - GlobalPixelPosition;
            return new UIBox2(Vector2.Min(a, b), Vector2.Max(a, b));
        }

        // Station outline: always drawn while it is being edited, otherwise with the other outlines.
        if (ShowOutlines || ShapeTool)
        {
            var visible = new UIBox2(Vector2.Zero, PixelSize);

            foreach (var tile in Shape)
            {
                var box = TileBox(tile, Vector2i.One);

                if (visible.Intersects(box))
                    handle.DrawRect(box, Color.MediumPurple.WithAlpha(0.22f));
            }
        }

        if (_figureStart is { } figureStart && _hovering)
        {
            foreach (var tile in Figure(figureStart, _hoverTile, Tool == DungeonEditorTool.ShapeEllipse))
            {
                handle.DrawRect(TileBox(tile, Vector2i.One), Color.Violet.WithAlpha(0.35f));
            }
        }

        if (ShowOutlines)
        {
            foreach (var tile in Corridors)
            {
                handle.DrawRect(TileBox(tile, Vector2i.One), Color.SkyBlue.WithAlpha(0.12f));
            }

            foreach (var tile in Painted)
            {
                handle.DrawRect(TileBox(tile, Vector2i.One), Color.Yellow.WithAlpha(0.25f));
            }
        }

        foreach (var tile in _stroke)
        {
            var color = Erasing ? Color.Red : ShapeTool ? Color.Violet : Color.Yellow;
            handle.DrawRect(TileBox(tile, Vector2i.One), color.WithAlpha(0.4f));
        }

        foreach (var room in Rooms)
        {
            var size = DungeonEditorRoom.Footprint(RoomSize(room.Proto), room.Rotation);
            var box = TileBox(room.Origin, size);
            var selected = room.Id == Selected;

            // Without outlines only the selected room keeps its frame, so it is still clear what is picked.
            if (!ShowOutlines && !selected)
                continue;

            handle.DrawRect(box, (selected ? Color.Orange : Color.LimeGreen).WithAlpha(selected ? 0.9f : 0.6f), false);
            handle.DrawString(font, box.TopLeft + new Vector2(3, 2), room.Proto, Color.White);
        }

        // The room being dragged, at its new spot.
        if (_dragId is { } id && Rooms.FirstOrDefault(r => r.Id == id) is { } dragged)
        {
            var size = DungeonEditorRoom.Footprint(RoomSize(dragged.Proto), _dragRotation);
            var box = TileBox(_hoverTile - _dragGrab, size);
            handle.DrawRect(box, Color.Orange.WithAlpha(0.25f));
            handle.DrawRect(box, Color.Orange, false);
        }

        // The room picked in the list, following the cursor.
        if (_placing != null && _hovering)
        {
            var size = DungeonEditorRoom.Footprint(RoomSize(_placing), _placingRotation);
            var origin = PlacingOrigin();
            var box = TileBox(origin, size);
            var overlaps = Rooms.Any(r =>
            {
                var other = new Box2i(r.Origin, r.Origin + DungeonEditorRoom.Footprint(RoomSize(r.Proto), r.Rotation));
                return other.Intersects(new Box2i(origin, origin + size));
            });
            var color = overlaps ? Color.Red : Color.Cyan;
            handle.DrawRect(box, color.WithAlpha(0.25f));
            handle.DrawRect(box, color, false);
            handle.DrawString(font, box.TopLeft + new Vector2(3, 2), $"{_placing} ({size.X}x{size.Y})", Color.White);
        }
        else if (_hovering && Tool != DungeonEditorTool.Select)
        {
            foreach (var tile in Dab(_hoverTile))
            {
                handle.DrawRect(TileBox(tile, Vector2i.One), Color.White.WithAlpha(0.3f), false);
            }
        }
    }
}
