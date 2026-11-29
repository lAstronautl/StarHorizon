using System.Numerics;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Shared.Graphics;
using Robust.Shared.Input;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Color = Robust.Shared.Maths.Color;

namespace Content.Client._Horizon.Shipyard;

/// <summary>
/// Draws a shuttle picture (a pre-rendered image or a baked tile layout) with a simple camera:
/// mouse wheel zooms towards the cursor, dragging with the left button pans.
/// Each frame costs a single textured quad. Textures are owned by the control and freed on
/// <see cref="Clear"/> and when the control leaves the tree.
/// </summary>
public sealed class ShuttlePreviewTextureControl : Control
{
    private static readonly Color Background = Color.FromHex("#0b0b10");
    private const float PreviewMargin = 8f;
    private const float ZoomStep = 1.25f;
    /// <summary>Largest zoom, in screen pixels per source pixel.</summary>
    private const float MaxPixelScale = 4f;
    /// <summary>Longest side of the smoothed copy used while the picture is shown smaller than its real size.</summary>
    private const int ReducedSize = 1024;

    [Dependency] private readonly IClyde _clyde = default!;

    /// <summary>Full-size texture, nearest sampling: crisp sprites when zoomed in.</summary>
    private OwnedTexture? _texture;
    /// <summary>Optional downscaled copy, linear sampling: no shimmer when zoomed out.</summary>
    private OwnedTexture? _reduced;

    private Vector2 _size;
    /// <summary>Zoom relative to "fit to view" (1 = whole shuttle visible).</summary>
    private float _zoom = 1f;
    /// <summary>Picture point shown in the centre of the control, in source pixels.</summary>
    private Vector2 _center;
    private bool _dragging;

    public ShuttlePreviewTextureControl()
    {
        IoCManager.InjectDependencies(this);
        RectClipContent = true;
        MouseFilter = MouseFilterMode.Stop;
    }

    public bool HasPreview => _texture != null;

    /// <summary>
    /// Shows a tile layout, one pixel per tile.
    /// </summary>
    public void SetPreview(Vector2i[] tiles, Color[] colors)
    {
        Clear();

        if (tiles.Length == 0 || tiles.Length != colors.Length)
            return;

        var min = tiles[0];
        var max = tiles[0];
        foreach (var tile in tiles)
        {
            min = Vector2i.ComponentMin(min, tile);
            max = Vector2i.ComponentMax(max, tile);
        }

        var width = max.X - min.X + 1;
        var height = max.Y - min.Y + 1;

        using var image = new Image<Rgba32>(width, height, new Rgba32(0, 0, 0, 0));
        for (var i = 0; i < tiles.Length; i++)
        {
            var c = colors[i];
            image[tiles[i].X - min.X, max.Y - tiles[i].Y] = new Rgba32(c.R, c.G, c.B, c.A);
        }

        SetImage(image, "shuttle-preview-layout");
    }

    /// <summary>
    /// Shows an image. The image is copied to the GPU and may be disposed by the caller afterwards.
    /// </summary>
    public void SetImage(Image<Rgba32> image, string name)
    {
        Clear();

        _texture = _clyde.LoadTextureFromImage(image, name, Nearest);
        _size = new Vector2(image.Width, image.Height);

        var longest = Math.Max(image.Width, image.Height);
        if (longest > ReducedSize)
        {
            var factor = (float) ReducedSize / longest;
            using var reduced = image.Clone(o => o.Resize(
                Math.Max(1, (int) (image.Width * factor)),
                Math.Max(1, (int) (image.Height * factor)),
                KnownResamplers.Lanczos3));
            _reduced = _clyde.LoadTextureFromImage(reduced, name + "-reduced", Linear);
        }

        ResetView();
    }

    public void ResetView()
    {
        _zoom = 1f;
        _center = _size / 2f;
        _dragging = false;
    }

    public void Clear()
    {
        _texture?.Dispose();
        _texture = null;
        _reduced?.Dispose();
        _reduced = null;
        _size = Vector2.Zero;
        ResetView();
    }

    private static TextureLoadParameters Nearest => new()
    {
        SampleParameters = new TextureSampleParameters { Filter = false },
    };

    private static TextureLoadParameters Linear => new()
    {
        SampleParameters = new TextureSampleParameters { Filter = true },
    };

    /// <summary>Screen pixels per source pixel when the whole picture fits.</summary>
    private float FitScale
    {
        get
        {
            if (_size.X <= 0 || _size.Y <= 0)
                return 1f;

            var scale = MathF.Min((PixelWidth - PreviewMargin * 2) / _size.X, (PixelHeight - PreviewMargin * 2) / _size.Y);
            // Whole-pixel scale keeps small pictures crisp.
            return scale >= 1f ? MathF.Floor(scale) : MathF.Max(scale, 0.01f);
        }
    }

    private float Scale => FitScale * _zoom;

    private float MaxZoom => MathF.Max(1f, MaxPixelScale / FitScale);

    protected override void MouseWheel(GUIMouseWheelEventArgs args)
    {
        base.MouseWheel(args);

        if (_texture == null || args.Delta.Y == 0)
            return;

        // Keep the picture point under the cursor in place.
        var cursor = args.RelativePixelPosition;
        var before = ScreenToPicture(cursor);
        _zoom = Math.Clamp(_zoom * MathF.Pow(ZoomStep, args.Delta.Y), 1f, MaxZoom);
        _center += before - ScreenToPicture(cursor);
        ClampCenter();
        args.Handle();
    }

    protected override void KeyBindDown(GUIBoundKeyEventArgs args)
    {
        base.KeyBindDown(args);

        if (args.Function != EngineKeyFunctions.UIClick || _texture == null)
            return;

        _dragging = true;
        args.Handle();
    }

    protected override void KeyBindUp(GUIBoundKeyEventArgs args)
    {
        base.KeyBindUp(args);

        if (args.Function == EngineKeyFunctions.UIClick)
            _dragging = false;
    }

    protected override void MouseMove(GUIMouseMoveEventArgs args)
    {
        base.MouseMove(args);

        if (!_dragging)
            return;

        // Relative is in virtual (UI-scaled) pixels; the camera works in real pixels.
        _center -= args.Relative * UIScale / Scale;
        ClampCenter();
    }

    protected override void MouseExited()
    {
        base.MouseExited();
        _dragging = false;
    }

    private Vector2 ScreenToPicture(Vector2 pixel)
    {
        return _center + (pixel - (Vector2) PixelSize / 2f) / Scale;
    }

    /// <summary>
    /// Keeps the picture from being dragged out of view: its centre can move at most to the edge of the picture.
    /// </summary>
    private void ClampCenter()
    {
        var halfView = (Vector2) PixelSize / 2f / Scale;
        var min = Vector2.Min(halfView, _size / 2f);
        var max = Vector2.Max(_size - halfView, _size / 2f);
        _center = Vector2.Clamp(_center, min, max);
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);

        handle.DrawRect(PixelSizeBox, Background);
        if (_texture == null)
            return;

        ClampCenter();
        var scale = Scale;
        var drawSize = _size * scale;
        var origin = (Vector2) PixelSize / 2f - _center * scale;
        var texture = _reduced != null && scale < 1f ? _reduced : _texture;
        handle.DrawTextureRect(texture, UIBox2.FromDimensions(origin, drawSize));
    }

    protected override void ExitedTree()
    {
        base.ExitedTree();

        // Free the GPU textures as soon as the window is closed.
        Clear();
    }
}
