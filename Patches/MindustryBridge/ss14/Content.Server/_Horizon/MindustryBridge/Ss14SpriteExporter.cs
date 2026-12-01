using System.Linq;
using System.IO;
using System.Text.Json;
using Content.Shared.Maps;
using Robust.Shared.ContentPack;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Serialization.Markdown.Sequence;
using Robust.Shared.Serialization.Markdown.Value;
using Robust.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// Makes PNGs of this server's own sprites for the Mindustry side of the rift: the first frame, facing south,
/// of an entity prototype's sprite layers, of a floor tile, or of a person. It reads the RSIs from the server's
/// Resources, so the server needs its Textures folder (a source checkout has it; trimmed server packages don't).
/// Keys: <c>ss14:tile:&lt;tile id&gt;</c>, <c>ss14:proto:&lt;prototype id&gt;</c>, <c>ss14:human</c>.
/// </summary>
public sealed class Ss14SpriteExporter
{
    private static readonly ResPath Textures = new("/Textures");
    private static readonly Rgba32 SkinTone = new(224, 180, 140);

    private readonly IResourceManager _res;
    private readonly IPrototypeManager _proto;
    private readonly ITileDefinitionManager _tiles;
    private readonly Dictionary<string, byte[]?> _cache = new();

    public Ss14SpriteExporter(IResourceManager res, IPrototypeManager proto, ITileDefinitionManager tiles)
    {
        _res = res;
        _proto = proto;
        _tiles = tiles;
    }

    private readonly Dictionary<string, List<(string Rsi, string State)>?> _layers = new();
    private readonly Dictionary<string, bool> _markers = new();

    /// <summary>
    /// Whether a prototype is a map marker (spawn points and the like): the server has no MarkerComponent, but the
    /// YAML says so. Markers are invisible in normal play, so they don't cross the rift.
    /// </summary>
    public bool IsMarker(string id)
    {
        if (_markers.TryGetValue(id, out var cached))
            return cached;

        var marker = false;
        if (_proto.TryGetMapping(typeof(EntityPrototype), id, out var mapping)
            && mapping.TryGet("components", out SequenceDataNode? components))
        {
            foreach (var node in components)
            {
                if (node is MappingDataNode comp && comp.TryGet("type", out ValueDataNode? type) && type.Value == "Marker")
                    marker = true;
            }
        }

        _markers[id] = marker;
        return marker;
    }

    /// <summary>
    /// The visible RSI layers (RSI path, state) of a prototype's Sprite component as written in YAML, at most four,
    /// or null if it has none to draw.
    /// </summary>
    public List<(string Rsi, string State)>? PrototypeLayers(string id)
    {
        if (_layers.TryGetValue(id, out var cached))
            return cached;

        List<(string Rsi, string State)>? result = null;
        string? spriteRsi = null, iconRsi = null, iconState = null;
        if (_proto.TryGetMapping(typeof(EntityPrototype), id, out var mapping)
            && mapping.TryGet("components", out SequenceDataNode? components))
        {
            foreach (var node in components)
            {
                if (node is MappingDataNode icon && icon.TryGet("type", out ValueDataNode? iconType) && iconType.Value == "Icon")
                {
                    iconRsi = Value(icon, "sprite");
                    iconState = Value(icon, "state");
                }

                if (node is not MappingDataNode comp || !comp.TryGet("type", out ValueDataNode? type) || type.Value != "Sprite")
                    continue;

                var rsi = Value(comp, "sprite");
                spriteRsi = rsi;
                result = new();
                if (comp.TryGet("layers", out SequenceDataNode? layerNodes))
                {
                    foreach (var l in layerNodes)
                    {
                        if (l is not MappingDataNode layer || Value(layer, "visible") == "false" || result.Count >= 4)
                            continue;
                        var layerRsi = Value(layer, "sprite") ?? rsi;
                        var state = Value(layer, "state");
                        if (layerRsi != null && state != null)
                            result.Add((layerRsi, state));
                    }
                }
                else if (rsi != null && Value(comp, "state") is { } state)
                {
                    result.Add((rsi, state));
                }
            }
        }

        // No state in YAML (smoothing walls, visualizer-driven sprites): take the Icon's, else a sensible state of the RSI.
        if (result is not { Count: > 0 } && (iconRsi ?? spriteRsi) is { } fallbackRsi)
        {
            var state = iconState ?? DefaultState(fallbackRsi);
            result = state != null ? new() { (fallbackRsi, state) } : null;
        }

        if (result is { Count: 0 })
            result = null;
        _layers[id] = result;
        return result;
    }

    /// <summary>
    /// "full", then "icon", then the first state of an RSI, or null.
    /// </summary>
    private string? DefaultState(string rsi)
    {
        var path = new ResPath(rsi);
        var dir = path.IsRooted ? path : Textures / path;
        try
        {
            if (!_res.TryContentFileRead(dir / "meta.json", out var stream))
                return null;
            using (stream)
            using (var meta = JsonDocument.Parse(stream))
            {
                var names = meta.RootElement.GetProperty("states").EnumerateArray()
                    .Select(st => st.GetProperty("name").GetString()).Where(n => n != null).ToList();
                return names.Contains("full") ? "full" : names.Contains("icon") ? "icon" : names.FirstOrDefault();
            }
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Most bytes one sprite set may have, so a huge RSI can't flood the bridge.
    /// </summary>
    public const int MaxBundleBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Every file of a sprite set, by file name, or null if there is none:
    /// <c>ss14:rsi:&lt;path&gt;</c> gives <c>meta.json</c> and every state PNG (all directions, frames and delays
    /// stay in them), <c>ss14:tex:&lt;path&gt;</c> gives <c>texture.png</c>, and any other key gives <c>image.png</c>.
    /// </summary>
    public Dictionary<string, byte[]>? ExportBundle(string key)
    {
        try
        {
            if (key.StartsWith("ss14:rsi:"))
                return Rsi(new ResPath(key["ss14:rsi:".Length..]));

            if (key.StartsWith("ss14:tex:"))
            {
                var path = new ResPath(key["ss14:tex:".Length..]);
                var full = path.IsRooted ? path : Textures / path;
                return _res.TryContentFileRead(full, out var stream)
                    ? new Dictionary<string, byte[]> { ["texture.png"] = ReadAll(stream) }
                    : null;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }

        return Export(key) is { } png ? new Dictionary<string, byte[]> { ["image.png"] = png } : null;
    }

    private Dictionary<string, byte[]>? Rsi(ResPath rsi)
    {
        var dir = rsi.IsRooted ? rsi : Textures / rsi;
        if (!_res.TryContentFileRead(dir / "meta.json", out var metaStream))
            return null;

        var files = new Dictionary<string, byte[]> { ["meta.json"] = ReadAll(metaStream) };
        var total = files["meta.json"].Length;

        using var meta = JsonDocument.Parse(files["meta.json"]);
        foreach (var state in meta.RootElement.GetProperty("states").EnumerateArray())
        {
            var name = state.GetProperty("name").GetString();
            if (string.IsNullOrEmpty(name) || name.Contains('/') || name.Contains(".."))
                continue;

            if (!_res.TryContentFileRead(dir / $"{name}.png", out var png))
                continue;

            var bytes = ReadAll(png);
            total += bytes.Length;
            if (total > MaxBundleBytes)
                return null;

            files[$"{name}.png"] = bytes;
        }

        return files;
    }

    private static byte[] ReadAll(Stream stream)
    {
        using (stream)
        using (var memory = new MemoryStream())
        {
            stream.CopyTo(memory);
            return memory.ToArray();
        }
    }

    /// <summary>
    /// PNG bytes for a key, or null if there is nothing to draw.
    /// </summary>
    public byte[]? Export(string key)
    {
        if (_cache.TryGetValue(key, out var cached))
            return cached;

        byte[]? png = null;
        try
        {
            using var image = key switch
            {
                "ss14:human" => Human(),
                _ when key.StartsWith("ss14:tile:") => Tile(key["ss14:tile:".Length..]),
                _ when key.StartsWith("ss14:proto:") => Prototype(key["ss14:proto:".Length..]),
                _ => null,
            };

            if (image != null)
            {
                using var stream = new MemoryStream();
                image.SaveAsPng(stream);
                png = stream.ToArray();
            }
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or UnknownImageFormatException
                                      or ArgumentException or KeyNotFoundException)
        {
            png = null;
        }

        _cache[key] = png;
        return png;
    }

    private Image<Rgba32>? Tile(string id)
    {
        if (!_tiles.TryGetDefinition(id, out var def) || def is not ContentTileDefinition tile || tile.Sprite is not { } path)
            return null;

        using var sheet = LoadImage(path);
        if (sheet == null)
            return null;

        // Variants sit side by side; take the first square.
        var size = Math.Min(sheet.Width, sheet.Height);
        return sheet.Clone(c => c.Crop(new Rectangle(0, 0, size, size)));
    }

    private Image<Rgba32>? Human()
    {
        var image = RsiFrame(new ResPath("Mobs/Species/Human/parts.rsi"), "full");
        if (image == null)
            return null;

        Tint(image, SkinTone);
        return image;
    }

    /// <summary>
    /// The prototype's Sprite component as written in YAML (after inheritance): its visible layers stacked.
    /// </summary>
    private Image<Rgba32>? Prototype(string id)
    {
        if (!_proto.TryGetMapping(typeof(EntityPrototype), id, out var mapping)
            || !mapping.TryGet("components", out SequenceDataNode? components))
            return null;

        MappingDataNode? sprite = null;
        foreach (var node in components)
        {
            if (node is MappingDataNode comp && comp.TryGet("type", out ValueDataNode? type) && type.Value == "Sprite")
                sprite = comp;
        }

        if (sprite == null)
            return null;

        var rsi = Value(sprite, "sprite");
        var layers = new List<(string? Rsi, string? State, string? Texture, string? Color)>();
        if (sprite.TryGet("layers", out SequenceDataNode? layerNodes))
        {
            foreach (var node in layerNodes)
            {
                if (node is not MappingDataNode layer || Value(layer, "visible") == "false")
                    continue;
                layers.Add((Value(layer, "sprite") ?? rsi, Value(layer, "state"), Value(layer, "texture"), Value(layer, "color")));
            }
        }
        else
        {
            layers.Add((rsi, Value(sprite, "state"), Value(sprite, "texture"), Value(sprite, "color")));
        }

        Image<Rgba32>? canvas = null;
        foreach (var (layerRsi, state, texture, color) in layers)
        {
            using var part = texture != null
                ? LoadImage(new ResPath(texture))
                : layerRsi != null && state != null ? RsiFrame(new ResPath(layerRsi), state) : null;
            if (part == null)
                continue;

            if (color != null && SixLabors.ImageSharp.Color.TryParseHex(color, out var tint))
                Tint(part, tint.ToPixel<Rgba32>());

            canvas ??= new Image<Rgba32>(part.Width, part.Height);
            var p = part;
            canvas.Mutate(c => c.DrawImage(p, new Point((canvas.Width - p.Width) / 2, (canvas.Height - p.Height) / 2), 1f));
        }

        return canvas;
    }

    private static string? Value(MappingDataNode node, string key)
    {
        return node.TryGet(key, out ValueDataNode? value) ? value.Value : null;
    }

    /// <summary>
    /// First frame, first direction (south) of an RSI state.
    /// </summary>
    private Image<Rgba32>? RsiFrame(ResPath rsi, string state)
    {
        var dir = rsi.IsRooted ? rsi : Textures / rsi;
        int width = 32, height = 32;
        if (_res.TryContentFileRead(dir / "meta.json", out var metaStream))
        {
            using (metaStream)
            using (var meta = JsonDocument.Parse(metaStream))
            {
                if (meta.RootElement.TryGetProperty("size", out var size))
                {
                    width = size.GetProperty("x").GetInt32();
                    height = size.GetProperty("y").GetInt32();
                }
            }
        }

        using var sheet = LoadImage(dir / $"{state}.png");
        if (sheet == null)
            return null;

        return sheet.Clone(c => c.Crop(new Rectangle(0, 0, Math.Min(width, sheet.Width), Math.Min(height, sheet.Height))));
    }

    private Image<Rgba32>? LoadImage(ResPath path)
    {
        var full = path.IsRooted ? path : Textures / path;
        if (!_res.TryContentFileRead(full, out var stream))
            return null;

        using (stream)
            return Image.Load<Rgba32>(stream);
    }

    private static void Tint(Image<Rgba32> image, Rgba32 tint)
    {
        image.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < rows.Height; y++)
            {
                foreach (ref var px in rows.GetRowSpan(y))
                {
                    px.R = (byte) (px.R * tint.R / 255);
                    px.G = (byte) (px.G * tint.G / 255);
                    px.B = (byte) (px.B * tint.B / 255);
                }
            }
        });
    }
}
