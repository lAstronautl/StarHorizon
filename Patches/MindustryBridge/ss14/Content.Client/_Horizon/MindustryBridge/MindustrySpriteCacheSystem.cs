using System.IO;
using Content.Shared._Horizon.MindustryBridge;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Shared.ContentPack;
using Robust.Shared.Utility;

namespace Content.Client._Horizon.MindustryBridge;

/// <summary>
/// Keeps the Mindustry sprite sets the server relays from the linked Mindustry server. Each set lives at
/// <c>/MindustryBridge/&lt;hash&gt;/&lt;file&gt;.png</c> in an in-memory resource root, so textures load through the
/// normal resource cache, and is kept on disk under the user data folder so a later session doesn't download it again.
/// </summary>
public sealed class MindustrySpriteCacheSystem : EntitySystem
{
    [Dependency] private readonly IResourceManager _res = default!;
    [Dependency] private readonly IResourceCache _cache = default!;

    private static readonly ResPath Root = new("/MindustryBridge");
    private static readonly ResPath DiskCache = new("/mindustry_bridge_cache");
    private const string CompleteMarker = ".complete";

    /// <summary>
    /// One in-memory root, mounted once per resource manager (tests run several clients in one process).
    /// </summary>
    private static readonly MemoryContentRoot Memory = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IResourceManager, object> Mounted = new();
    private MemoryContentRoot _memory => Memory;

    /// <summary>
    /// Ready sets: key → (hash, file names).
    /// </summary>
    private readonly Dictionary<string, (string Hash, List<string> Files)> _ready = new();
    private readonly HashSet<string> _requested = new();

    public override void Initialize()
    {
        base.Initialize();

        if (!Mounted.TryGetValue(_res, out _))
        {
            _res.AddRoot(Root, Memory);
            Mounted.Add(_res, new object());
        }

        SubscribeNetworkEvent<MindustrySpriteAvailableEvent>(OnAvailable);
        SubscribeNetworkEvent<MindustrySpriteBundleEvent>(OnBundle);
    }

    public bool IsReady(string key) => _ready.ContainsKey(key);

    public IReadOnlyCollection<string> ReadyKeys => _ready.Keys;

    /// <summary>
    /// File names of a ready set (e.g. <c>conveyor-0-0.png</c>).
    /// </summary>
    public IReadOnlyList<string>? GetFiles(string key) => _ready.TryGetValue(key, out var set) ? set.Files : null;

    /// <summary>
    /// A texture from a ready set, by file name.
    /// </summary>
    public bool TryGetTexture(string key, string file, out Texture texture)
    {
        texture = default!;
        if (!_ready.TryGetValue(key, out var set) || !set.Files.Contains(file))
            return false;

        if (!_cache.TryGetResource<TextureResource>(Root / set.Hash / file, out var resource))
            return false;

        texture = resource.Texture;
        return true;
    }

    private void OnAvailable(MindustrySpriteAvailableEvent ev)
    {
        if (!IsSafe(ev.Hash) || _ready.TryGetValue(ev.Key, out var have) && have.Hash == ev.Hash)
            return;

        if (TryLoadFromDisk(ev.Key, ev.Hash))
            return;

        if (_requested.Add(ev.Key + "|" + ev.Hash))
            RaiseNetworkEvent(new MindustrySpriteRequestEvent { Key = ev.Key });
    }

    private void OnBundle(MindustrySpriteBundleEvent ev)
    {
        if (!IsSafe(ev.Hash))
            return;

        var names = new List<string>();
        foreach (var (name, data) in ev.Files)
        {
            if (!IsSafe(name))
                continue;
            _memory.AddOrUpdateFile(new ResPath(ev.Hash) / name, data);
            names.Add(name);
        }

        _ready[ev.Key] = (ev.Hash, names);
        SaveToDisk(ev.Hash, ev.Files);
    }

    private bool TryLoadFromDisk(string key, string hash)
    {
        var dir = DiskCache / hash;
        try
        {
            if (!_res.UserData.Exists(dir / CompleteMarker))
                return false;

            var names = new List<string>();
            foreach (var entry in _res.UserData.DirectoryEntries(dir))
            {
                if (entry == CompleteMarker || !IsSafe(entry))
                    continue;
                _memory.AddOrUpdateFile(new ResPath(hash) / entry, _res.UserData.ReadAllBytes(dir / entry));
                names.Add(entry);
            }

            _ready[key] = (hash, names);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private void SaveToDisk(string hash, Dictionary<string, byte[]> files)
    {
        var dir = DiskCache / hash;
        try
        {
            _res.UserData.CreateDir(dir);
            foreach (var (name, data) in files)
            {
                if (IsSafe(name))
                    _res.UserData.WriteAllBytes(dir / name, data);
            }

            _res.UserData.WriteAllBytes(dir / CompleteMarker, Array.Empty<byte>());
        }
        catch (IOException e)
        {
            Log.Warning($"Could not cache Mindustry sprites: {e.Message}");
        }
    }

    /// <summary>
    /// Names from the network are used as path parts; only plain file names are allowed.
    /// </summary>
    private static bool IsSafe(string name)
    {
        return name.Length is > 0 and <= 128 && !name.Contains('/') && !name.Contains('\\') && !name.Contains("..")
               && name != ".";
    }
}
