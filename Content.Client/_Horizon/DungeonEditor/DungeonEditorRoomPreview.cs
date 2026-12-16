using System.Numerics;
using Content.Client.Viewport;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Map;

namespace Content.Client._Horizon.DungeonEditor;

/// <summary>
/// Small viewport in the side panel that shows one atlas room (spawned by the server on its own grid of the
/// preview map) with its real sprites, zoomed to fit.
/// </summary>
public sealed class DungeonEditorRoomPreview : PanelContainer
{
    private const int Width = 320;
    private const int Height = 200;

    private readonly ScalingViewport _viewport;
    private readonly FixedEye _eye = new() { DrawFov = false, DrawLight = false };
    private readonly Label _empty;

    private MapId _map = MapId.Nullspace;
    private Vector2 _center;

    public DungeonEditorRoomPreview()
    {
        MinSize = new Vector2(Width, Height);
        MaxHeight = Height;
        PanelOverride = new StyleBoxFlat { BackgroundColor = Color.Black, BorderColor = Color.DimGray, BorderThickness = new Thickness(1) };

        _viewport = new ScalingViewport
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            MouseFilter = MouseFilterMode.Ignore,
            ViewportSize = new Vector2i(Width, Height),
            RenderScaleMode = ScalingViewportRenderScaleMode.Fixed,
            FixedRenderScale = 1,
            Eye = _eye,
        };

        _empty = new Label
        {
            Text = Loc.GetString("dungeon-editor-preview-empty"),
            FontColorOverride = Color.Gray,
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
        };

        AddChild(_viewport);
        AddChild(_empty);
        Show(null, Vector2.Zero, Vector2i.One);
    }

    public void SetMap(MapId map)
    {
        _map = map;
        _eye.Position = new MapCoordinates(_center, map);
    }

    /// <summary>Points the preview at a room of <paramref name="size"/> tiles centred on <paramref name="center"/>.</summary>
    public void Show(string? room, Vector2 center, Vector2i size)
    {
        _center = center;
        _viewport.Visible = room != null;
        _empty.Visible = room == null;

        // Fit the room plus a one-tile margin into the viewport (32 pixels per tile at zoom 1).
        var ppm = EyeManager.PixelsPerMeter;
        var zoom = MathF.Max((size.X + 2) * ppm / (float) Width, (size.Y + 2) * ppm / (float) Height);
        zoom = MathF.Max(zoom, 0.5f);
        _eye.Zoom = new Vector2(zoom, zoom);
        _eye.Position = new MapCoordinates(center, _map);
    }
}
