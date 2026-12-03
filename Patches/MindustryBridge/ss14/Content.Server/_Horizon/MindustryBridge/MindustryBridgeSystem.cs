using System.Linq;
using System.Text.Json.Nodes;
using Content.Server._Horizon.Factory;
using Content.Server._Horizon.MindustryBridge.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.Stack;
using Content.Shared._Horizon.CCVar;
using Content.Shared._Horizon.MindustryBridge;
using Content.Shared.Examine;
using Content.Shared.Maps;
using Content.Shared.Humanoid;
using Content.Shared.Mobs.Systems;
using Content.Shared.Stacks;
using Content.Shared.Conveyor;
using Content.Shared.Tag;
using Content.Server._Horizon.Factory.Components;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using System.Numerics;
using Robust.Shared.Configuration;
using Robust.Shared.ContentPack;
using Robust.Shared.Enums;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Content.Shared.SubFloor;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// The SS14 side of the Mindustry bridge (see <c>CONTRACT.md</c> next to this file): it keeps a connection to the
/// <c>horizon-bridge</c> mod on a Mindustry server, sends the items put on transmitters to the Mindustry core and
/// drops the items the Mindustry uplink sends out of receivers. Every shipment is acknowledged, so an item is
/// owned by exactly one game at a time and nothing is lost or doubled while both servers run.
/// </summary>
public sealed partial class MindustryBridgeSystem : EntitySystem
{
    [Dependency] private readonly IConfigurationManager _cfg = default!;
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly FactorySystem _factory = default!;
    [Dependency] private readonly PowerReceiverSystem _power = default!;
    [Dependency] private readonly StackSystem _stack = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;
    [Dependency] private readonly MetaDataSystem _meta = default!;
    [Dependency] private readonly MobStateSystem _mobState = default!;
    [Dependency] private readonly SharedMapSystem _map = default!;
    [Dependency] private readonly TagSystem _tag = default!;
    [Dependency] private readonly IResourceManager _res = default!;
    [Dependency] private readonly ITileDefinitionManager _tileDefs = default!;
    [Dependency] private readonly ISharedPlayerManager _players = default!;
    [Dependency] private readonly Content.Shared.Destructible.SharedDestructibleSystem _destructible = default!;

    private static readonly ProtoId<TagPrototype> WallTag = "Wall";

    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DeadAfter = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NackRetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Most shipments sent and not yet acknowledged.
    /// </summary>
    public const int MaxUnacked = 64;

    private const float TickInterval = 0.25f;

    /// <summary>
    /// Seconds between two player snapshots sent to Mindustry.
    /// </summary>
    private const float PlayersInterval = 0.1f;

    private const float SceneInterval = 0.5f;

    /// <summary>
    /// Largest sprite set accepted from Mindustry, in bytes.
    /// </summary>
    private const int MaxSpriteBytes = Ss14SpriteExporter.MaxBundleBytes;

    /// <summary>
    /// Most files one sprite set may have.
    /// </summary>
    private const int MaxSpriteFiles = 256;

    public const string HumanSpriteKey = "ss14:human";

    /// <summary>
    /// How many received ids to remember for dropping repeats.
    /// </summary>
    private const int SeenCapacity = 4096;

    private bool _enabled;
    private string _address = "";
    private string _token = "";

    private readonly string _session = Guid.NewGuid().ToString();
    private BridgeConnection? _conn;
    private DateTime _connectedAt;
    private DateTime _nextConnect;
    private bool _helloSent;
    private bool _handshaken;
    private string? _peerSession;
    private DateTime _lastPing;
    private DateTime _lastStatusRequest;

    private long _nextId = 1;
    private readonly Dictionary<long, Shipment> _unacked = new();
    private readonly List<(Shipment Shipment, DateTime NotBefore)> _toSend = new();

    private readonly HashSet<long> _seen = new();
    private readonly Queue<long> _seenOrder = new();

    private float _accumulator;
    private float _playersAccumulator;
    private float _sceneAccumulator;

    private Ss14SpriteExporter _exporter = default!;
    [Dependency] private readonly RiftVisualsSystem _visuals = default!;

    /// <summary>
    /// Our sprite keys Mindustry already has on this connection (or that have nothing to draw).
    /// </summary>
    private readonly HashSet<string> _spritesSent = new();
    private readonly HashSet<string> _spritesEmpty = new();

    /// <summary>
    /// Complete Mindustry sprite sets, with the hash clients use to check their disk cache.
    /// </summary>
    private readonly Dictionary<string, (string Hash, Dictionary<string, byte[]> Files)> _mindustryBundles = new();

    /// <summary>
    /// Sprite sets still arriving file by file: how many files to expect and those received.
    /// </summary>
    private readonly Dictionary<string, (int Count, Dictionary<string, byte[]> Files)> _incomingBundles = new();

    /// <summary>
    /// Mindustry sprite sets asked for on this connection.
    /// </summary>
    private readonly HashSet<string> _requestedBundles = new();

    /// <summary>
    /// Mindustry sprite set keys received so far.
    /// </summary>
    public IReadOnlyCollection<string> MindustrySpriteKeys => _mindustryBundles.Keys;

    /// <summary>
    /// Files of a received Mindustry sprite set, or null.
    /// </summary>
    public IReadOnlyDictionary<string, byte[]>? GetMindustryBundle(string key)
    {
        return _mindustryBundles.TryGetValue(key, out var bundle) ? bundle.Files : null;
    }

    /// <summary>
    /// The last Mindustry half scene relayed to clients.
    /// </summary>
    public MindustrySceneEvent? LastScene { get; private set; }

    private Dictionary<string, string> _toStack = new();
    private Dictionary<string, string> _toMindustry = new();

    /// <summary>
    /// The handshake with the Mindustry mod is done and the connection is alive.
    /// </summary>
    public bool Connected => _handshaken && _conn is { Closed: false };

    /// <summary>
    /// Items in the Mindustry core at the last status reply, by Mindustry item name.
    /// </summary>
    public Dictionary<string, int>? CoreItems { get; private set; }

    /// <summary>
    /// Units sent or waiting to be sent and not yet acknowledged by Mindustry.
    /// </summary>
    public int PendingUnits => _unacked.Values.Sum(s => s.Amount) + _toSend.Sum(s => s.Shipment.Amount);

    private sealed record Shipment(long Id, string Item, string StackType, int Amount);

    public override void Initialize()
    {
        base.Initialize();

        Subs.CVar(_cfg, MindustryBridgeCVars.Enabled, v => _enabled = v, true);
        Subs.CVar(_cfg, MindustryBridgeCVars.Address, v => _address = v, true);
        Subs.CVar(_cfg, MindustryBridgeCVars.Token, v => _token = v, true);

        SubscribeLocalEvent<MindustryBridgeTransmitterComponent, ExaminedEvent>(OnTransmitterExamined);
        SubscribeLocalEvent<MindustryBridgeReceiverComponent, ExaminedEvent>(OnReceiverExamined);
        SubscribeLocalEvent<PrototypesReloadedEventArgs>(OnPrototypesReloaded);

        LoadItemTable();
        _exporter = new Ss14SpriteExporter(_res, _proto, _tileDefs);
        _players.PlayerStatusChanged += OnPlayerStatusChanged;
        SubscribeNetworkEvent<MindustrySpriteRequestEvent>(OnClientSpriteRequest);
        InitializeHands();
        InitializePlanet();
        InitializeDamage();
        InitializeWaves();
        InitializeChat();
        InitializeRepair();
        InitializeDoors();
        InitializeInspect();
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _players.PlayerStatusChanged -= OnPlayerStatusChanged;
        Disconnect("shutdown");
    }

    private void OnPrototypesReloaded(PrototypesReloadedEventArgs args)
    {
        if (args.WasModified<MindustryBridgeItemsPrototype>())
            LoadItemTable();
    }

    private void LoadItemTable()
    {
        _toStack = new();
        _toMindustry = new();
        if (!_proto.TryIndex<MindustryBridgeItemsPrototype>(MindustryBridgeItemsPrototype.Default, out var table))
            return;

        foreach (var (item, stack) in table.Items)
        {
            _toStack[item] = stack;
            _toMindustry[stack] = item;
        }

        foreach (var (stack, item) in table.FromSs14)
            _toMindustry.TryAdd(stack, item);

        LoadOreTable(table);
        LoadLiquidTable(table);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        UpdateConnection();

        UpdatePlanet(frameTime);
        UpdateWar(frameTime);
        UpdateFx(frameTime);
        UpdateBelts(frameTime);
        UpdateInspect(frameTime);
        if (_parcelsLost)
        {
            _parcelsLost = false;
            ReturnAllParcels();
        }

        _playersAccumulator += frameTime;
        if (_playersAccumulator >= PlayersInterval)
        {
            _playersAccumulator = 0f;
            SendPlayers();
            FlushDamage();
        }

        _sceneAccumulator += frameTime;
        if (_sceneAccumulator >= SceneInterval)
        {
            _sceneAccumulator = 0f;
            SendScene();
        }

        _accumulator += frameTime;
        if (_accumulator < TickInterval)
            return;

        var dt = _accumulator;
        _accumulator = 0f;

        UpdateTransmitters();
        UpdateReceivers(dt);
        UpdateHandRequests();
    }

    #region Connection

    private void UpdateConnection()
    {
        var now = DateTime.UtcNow;

        if (!_enabled || string.IsNullOrEmpty(_token))
        {
            Disconnect("disabled");
            return;
        }

        if (_conn == null || _conn.Closed)
        {
            if (_conn != null)
            {
                Log.Info($"Mindustry bridge connection closed: {_conn.CloseReason}");
                Disconnect(_conn.CloseReason ?? "closed");
            }

            if (now < _nextConnect)
                return;

            _nextConnect = now + ReconnectDelay;
            if (!TryParseAddress(_address, out var host, out var port))
            {
                Log.Error($"Bad mindustrybridge.address '{_address}', expected host:port");
                return;
            }

            _conn = BridgeConnection.Start(host, port);
            _connectedAt = now;
            return;
        }

        if (!_conn.Open)
            return;

        if (!_helloSent)
        {
            _conn.Send(new JsonObject
            {
                ["type"] = "hello",
                ["proto"] = BridgeConnection.ProtocolName,
                ["version"] = BridgeConnection.ProtocolVersion,
                ["side"] = "ss14",
                ["session"] = _session,
                ["token"] = _token,
            });
            _helloSent = true;
        }

        while (_conn is { } conn && conn.Inbox.TryDequeue(out var message))
        {
            HandleMessage(message);
        }

        if (_conn == null || _conn.Closed)
            return;

        if (!_handshaken)
        {
            if (now - _connectedAt > HandshakeTimeout)
                _conn.Close("no hello from Mindustry");
            return;
        }

        if (now - _conn.LastReceived > DeadAfter)
        {
            _conn.Close("Mindustry stopped answering");
            return;
        }

        if (now - _lastPing > PingInterval)
        {
            _lastPing = now;
            _conn.Send(new JsonObject { ["type"] = "ping" });
        }

        if (now - _lastStatusRequest > StatusInterval)
        {
            _lastStatusRequest = now;
            _conn.Send(new JsonObject { ["type"] = "status" });
        }

        FlushSends(now);
    }

    private void Disconnect(string reason)
    {
        if (_conn == null)
            return;

        _conn.Dispose();
        _conn = null;
        _helloSent = false;
        _handshaken = false;
        CoreItems = null;
        _spritesSent.Clear();
        _planetSynced = false;
        _requestedBundles.Clear();
        ClearProxies();
        _incomingBundles.Clear();

        // Everything not acknowledged goes back in line for the next connection.
        foreach (var shipment in _unacked.Values.OrderBy(s => s.Id))
            _toSend.Add((shipment, DateTime.MinValue));
        _unacked.Clear();
    }

    private static bool TryParseAddress(string address, out string host, out int port)
    {
        host = "";
        port = 0;
        var colon = address.LastIndexOf(':');
        if (colon <= 0)
            return false;

        host = address[..colon];
        return int.TryParse(address[(colon + 1)..], out port) && port is > 0 and < 65536;
    }

    private void HandleMessage(JsonObject message)
    {
        var type = (string?) message["type"];

        if (!_handshaken)
        {
            if (type != "hello" || !CheckHello(message))
                _conn?.Close("bad handshake");
            return;
        }

        switch (type)
        {
            case "items":
                HandleIncomingItems(message);
                break;
            case "ack":
                if ((long?) message["id"] is { } ackId)
                    _unacked.Remove(ackId);
                break;
            case "nack":
                if ((long?) message["id"] is { } nackId && _unacked.Remove(nackId, out var nacked))
                {
                    Log.Debug($"Mindustry refused shipment {nackId}: {(string?) message["reason"]}");
                    _toSend.Add((nacked, DateTime.UtcNow + NackRetryDelay));
                }
                break;
            case "status":
                if (message["core"] is JsonObject core)
                {
                    CoreItems = core
                        .Where(kv => kv.Value is JsonValue)
                        .ToDictionary(kv => kv.Key, kv => (int) kv.Value!);
                }
                else
                {
                    CoreItems = null;
                }
                break;
            case "sprite-file":
                HandleSpriteFile(message);
                break;
            case "sprite-request":
                if ((string?) message["key"] is { Length: > 0 and <= 256 } requested)
                    SendBundle(requested);
                break;
            case "scene":
                HandleScene(message);
                break;
            case "planet-break":
                HandlePlanetBreak(message);
                break;
            case "planet-damage":
                HandlePlanetDamage(message);
                break;
            case "planet-power":
                HandlePlanetPower(message);
                break;
            case "planet-power-back":
                HandlePlanetPowerBack(message);
                break;
            case "planet-liquids":
                HandlePlanetLiquids(message);
                break;
            case "planet-liquid-back":
                HandlePlanetLiquidBack(message);
                break;
            case "planet-mob-status":
                HandlePlanetMobStatus(message);
                break;
            case "planet-feed":
                HandlePlanetFeed(message);
                break;
            case "ss14-panel":
                HandleSs14Panel(message);
                break;
            case "ss14-act":
                HandleSs14Act(message);
                break;
            case "inspected":
                HandleInspected(message);
                break;
            case "deconstructed":
                HandleDeconstructed(message);
                break;
            case "planet-heal":
                HandlePlanetHeal(message);
                break;
            case "chat":
                HandleChat(message);
                break;
            case "planet-wave":
                HandlePlanetWave(message);
                break;
            case "planet-ore-spent":
                HandlePlanetOreSpent(message);
                break;
            case "planet-door":
                HandlePlanetDoor(message);
                break;
            case "planet-drop":
                HandlePlanetDrop(message);
                break;
            case "planet-store":
                HandlePlanetStore(message);
                break;
            case "parcels-reset":
                _parcelsLost = true;
                break;
            case "planet-builds":
                HandlePlanetBuilds(message);
                break;
            case "planet-mdfx":
                HandlePlanetMindustryFx(message);
                break;
            case "planet-units":
                HandlePlanetUnits(message);
                break;
            case "planet-mob-damage":
                HandlePlanetMobDamage(message);
                break;
            case "taken":
                HandleTaken(message);
                break;
            case "put-result":
                HandlePutResult(message);
                break;
            case "pick":
                HandlePick(message);
                break;
            case "pick-refund":
                HandlePickRefund(message);
                break;
            case "players":
                if (message["list"] is JsonArray list)
                    HandleUnits(list);
                break;
            case "belts":
                if (message["items"] is JsonArray beltItems)
                    HandleBelts(beltItems);
                break;
            case "break":
                HandleBreak(message);
                break;
            case "damage":
                HandleDamage(message);
                break;
            case "ping":
                _conn?.Send(new JsonObject { ["type"] = "pong" });
                break;
            case "pong":
                break;
            default:
                Log.Warning($"Unknown Mindustry bridge message '{type}'");
                break;
        }
    }

    /// <summary>
    /// Mindustry's parcels are gone: their things come back out on the next update (where to depends on the planet
    /// and rift, which may arrive after the hello).
    /// </summary>
    private bool _parcelsLost;

    private bool CheckHello(JsonObject hello)
    {
        if ((string?) hello["proto"] != BridgeConnection.ProtocolName)
            return false;

        if ((int?) hello["version"] != BridgeConnection.ProtocolVersion)
        {
            Log.Error($"Mindustry bridge protocol version {(int?) hello["version"]} differs from ours ({BridgeConnection.ProtocolVersion})");
            return false;
        }

        if ((string?) hello["token"] != _token)
        {
            Log.Error("Mindustry bridge token mismatch");
            return false;
        }

        var session = (string?) hello["session"];
        if (session == null)
            return false;

        if (session != _peerSession)
        {
            // The Mindustry server is new or restarted: its ids start over, and the parcels it had are gone.
            _seen.Clear();
            _seenOrder.Clear();
            if (_peerSession != null)
                _parcelsLost = true;
            _peerSession = session;
        }

        _handshaken = true;
        _lastPing = DateTime.UtcNow;
        _lastStatusRequest = DateTime.MinValue;
        Log.Info("Mindustry bridge connected");
        return true;
    }

    private void FlushSends(DateTime now)
    {
        if (_conn == null)
            return;

        for (var i = 0; i < _toSend.Count && _unacked.Count < MaxUnacked;)
        {
            var (shipment, notBefore) = _toSend[i];
            if (notBefore > now)
            {
                i++;
                continue;
            }

            if (!SendShipment(shipment))
                return;

            _toSend.RemoveAt(i);
        }
    }

    private bool SendShipment(Shipment shipment)
    {
        if (_conn == null || !_conn.Send(new JsonObject
            {
                ["type"] = "items",
                ["id"] = shipment.Id,
                ["item"] = shipment.Item,
                ["amount"] = shipment.Amount,
            }))
            return false;

        _unacked[shipment.Id] = shipment;
        return true;
    }

    #endregion

    #region Sprites

    /// <summary>
    /// Sends one of our sprite sets to Mindustry unless it already has it. False if the key has nothing to draw.
    /// </summary>
    private bool EnsureSpriteSent(string key)
    {
        if (_spritesSent.Contains(key))
            return true;
        if (_spritesEmpty.Contains(key) || _conn == null)
            return false;

        if (!SendBundle(key))
        {
            _spritesEmpty.Add(key);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Sends every file of one of our sprite sets, one file per message. False if there is nothing to send.
    /// </summary>
    private bool SendBundle(string key)
    {
        if (_conn == null || _exporter.ExportBundle(key) is not { Count: > 0 } files)
            return false;

        var index = 0;
        foreach (var (name, bytes) in files)
        {
            _conn.Send(new JsonObject
            {
                ["type"] = "sprite-file", ["key"] = key, ["name"] = name,
                ["index"] = index++, ["count"] = files.Count, ["data"] = Convert.ToBase64String(bytes),
            });
        }

        _spritesSent.Add(key);
        return true;
    }

    /// <summary>
    /// Asks Mindustry for one of its sprite sets (once per connection), unless we already have it.
    /// </summary>
    public void RequestMindustrySprite(string key)
    {
        if (_mindustryBundles.ContainsKey(key) || !Connected || _conn == null || !_requestedBundles.Add(key))
            return;

        _conn.Send(new JsonObject { ["type"] = "sprite-request", ["key"] = key });
    }

    /// <summary>
    /// One file of a Mindustry sprite set; when the last one arrives the set is announced to clients.
    /// </summary>
    private void HandleSpriteFile(JsonObject message)
    {
        if ((string?) message["key"] is not { Length: > 0 and <= 256 } key
            || (string?) message["name"] is not { Length: > 0 and <= 128 } name
            || name.Contains('/') || name.Contains('\\') || name.Contains("..")
            || (int?) message["count"] is not { } count || count <= 0 || count > MaxSpriteFiles
            || (string?) message["data"] is not { } base64)
            return;

        byte[] data;
        try
        {
            data = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return;
        }

        if (!_incomingBundles.TryGetValue(key, out var incoming) || incoming.Count != count)
            incoming = (count, new Dictionary<string, byte[]>());

        incoming.Files[name] = data;
        if (incoming.Files.Values.Sum(f => f.Length) > MaxSpriteBytes)
        {
            _incomingBundles.Remove(key);
            return;
        }

        if (incoming.Files.Count < count)
        {
            _incomingBundles[key] = incoming;
            return;
        }

        _incomingBundles.Remove(key);
        var hash = HashBundle(incoming.Files);
        _mindustryBundles[key] = (hash, incoming.Files);
        RaiseNetworkEvent(new MindustrySpriteAvailableEvent { Key = key, Hash = hash });
    }

    private static string HashBundle(Dictionary<string, byte[]> files)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        foreach (var (name, data) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
            sha.TransformBlock(nameBytes, 0, nameBytes.Length, null, 0);
            sha.TransformBlock(data, 0, data.Length, null, 0);
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!)[..32];
    }

    private void OnClientSpriteRequest(MindustrySpriteRequestEvent ev, EntitySessionEventArgs args)
    {
        if (!_mindustryBundles.TryGetValue(ev.Key, out var bundle))
            return;

        RaiseNetworkEvent(new MindustrySpriteBundleEvent { Key = ev.Key, Hash = bundle.Hash, Files = bundle.Files }, args.SenderSession);
    }

    /// <summary>
    /// A player who just joined learns which Mindustry sprite sets exist, and gets the current Mindustry floor.
    /// </summary>
    private void OnPlayerStatusChanged(object? sender, SessionStatusEventArgs args)
    {
        if (args.NewStatus != SessionStatus.InGame)
            return;

        foreach (var (key, bundle) in _mindustryBundles)
            RaiseNetworkEvent(new MindustrySpriteAvailableEvent { Key = key, Hash = bundle.Hash }, args.Session);

        if (LastScene != null)
            RaiseNetworkEvent(LastScene, args.Session);
    }

    #endregion

    #region Rift

    private const string ProxyBlockPrototype = "MindustryRiftBlock";
    private const string ProxyConveyorPrototype = "MindustryRiftConveyor";
    public const string HumanRsiKey = "ss14:rsi:Mobs/Species/Human/parts.rsi";
    public const string HumanState = "full";

    /// <summary>
    /// Proxies standing in for Mindustry structures, by tile offset from the rift anchor.
    /// </summary>
    private readonly Dictionary<Vector2i, EntityUid> _proxies = new();

    /// <summary>
    /// Mindustry rotation (0 east, 1 north, 2 west, 3 south) of an SS14 rotation (0° faces south).
    /// </summary>
    public static int ToMindustryRotation(Angle angle)
    {
        var quarter = (int) Math.Round(angle.Reduced().Degrees / 90.0);
        return ((quarter - 1) % 4 + 4) % 4;
    }

    public static Angle FromMindustryRotation(int rotation)
    {
        return Angle.FromDegrees(((rotation % 4 + 4) % 4 + 1) * 90 % 360);
    }

    /// <summary>
    /// The rift that anchors the shared frame, or null. With several, the oldest one wins.
    /// </summary>
    private Entity<MindustryRiftComponent, TransformComponent>? FindRift()
    {
        Entity<MindustryRiftComponent, TransformComponent>? best = null;
        var query = EntityQueryEnumerator<MindustryRiftComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var rift, out var xform))
        {
            if (!xform.Anchored || xform.GridUid == null)
                continue;

            if (best == null || uid.Id < best.Value.Owner.Id)
                best = (uid, rift, xform);
        }

        return best;
    }

    private bool TryGetRift(out Entity<MindustryRiftComponent, TransformComponent> rift, out EntityUid gridUid,
        out MapGridComponent grid, out Vector2i center)
    {
        rift = default;
        gridUid = default;
        grid = default!;
        center = default;
        if (FindRift() is not { } found || found.Comp2.GridUid is not { } g || !TryComp(g, out MapGridComponent? gridComp))
            return false;

        rift = found;
        gridUid = g;
        grid = gridComp;
        center = _map.TileIndicesFor(g, gridComp, found.Comp2.Coordinates);
        return true;
    }

    /// <summary>
    /// What an SS14 entity on a rift tile is for the other side: kind, sprite layers and rotation, or null if it
    /// doesn't cross (bridge proxies, the rift itself, things under the floor, things with no sprite).
    /// </summary>
    private (string Kind, List<RiftLayer> Layers, float Rotation)? Describe(EntityUid uid)
    {
        if (HasComp<MindustryRiftProxyComponent>(uid) || HasComp<MindustryRiftComponent>(uid) || HasComp<SubFloorHideComponent>(uid)
            || MetaData(uid).EntityPrototype is not { } proto || _exporter.IsMarker(proto.ID)
            || _visuals.Layers(uid) is not { } layers)
            return null;

        var kind = HasComp<ConveyorComponent>(uid) ? "conveyor" : _tag.HasTag(uid, WallTag) ? "wall" : "block";
        return (kind, layers, (float) Transform(uid).LocalRotation.Reduced().Degrees);
    }

    /// <summary>
    /// Whether SS14 has anything of its own anchored on the tile (walls, machines, tables, lights...), so a Mindustry
    /// proxy must not be put there.
    /// </summary>
    private bool HasOwnStructure(EntityUid gridUid, MapGridComponent grid, Vector2i tile)
    {
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tile);
        while (anchored.MoveNext(out var ent))
        {
            var uid = ent.Value;
            if (!HasComp<MindustryRiftProxyComponent>(uid) && !HasComp<MindustryRiftComponent>(uid) && !HasComp<SubFloorHideComponent>(uid))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Sends SS14's side of the rift: the floor of its own (west) half, and every structure SS14 players built
    /// anywhere in the rift, with the RSI layers to draw it. Sprite sets go first, once per connection.
    /// </summary>
    private void SendScene()
    {
        if (!Connected || _conn == null)
            return;

        var floors = new JsonArray();
        var builds = new JsonArray();
        int halfWidth = 0, halfHeight = 0;

        if (TryGetRift(out var rift, out var gridUid, out var grid, out var center))
        {
            halfWidth = rift.Comp1.HalfWidth;
            halfHeight = rift.Comp1.HalfHeight;

            for (var x = -halfWidth; x < halfWidth; x++)
            {
                for (var y = -halfHeight; y <= halfHeight; y++)
                {
                    var tile = center + new Vector2i(x, y);

                    if (x < 0)
                    {
                        var tileRef = _map.GetTileRef(gridUid, grid, tile);
                        if (!tileRef.Tile.IsEmpty && _tileDefs[tileRef.Tile.TypeId] is ContentTileDefinition { Sprite: { } floorSprite })
                        {
                            var floorKey = "ss14:tex:" + floorSprite;
                            if (EnsureSpriteSent(floorKey))
                                floors.Add(new JsonArray(x, y, floorKey, "texture.png"));
                        }
                    }

                    var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tile);
                    while (anchored.MoveNext(out var ent))
                    {
                        if (Describe(ent.Value) is not { } d)
                            continue;

                        var layers = LayersJson(d.Layers);
                        if (layers.Count > 0)
                            builds.Add(new JsonArray(x, y, d.Kind, MathF.Round(d.Rotation), 1, layers));
                    }
                }
            }
        }

        _conn.Send(new JsonObject
        {
            ["type"] = "scene", ["w"] = halfWidth, ["h"] = halfHeight, ["floors"] = floors, ["builds"] = builds,
            ["loose"] = LooseItemsJson(),
        });
    }

    /// <summary>
    /// Layers for the scene: <c>[key, state, dir, color]</c>; dir is a fixed RSI direction or -1 to follow the
    /// rotation, color a <c>#rrggbbaa</c> tint or null. Layers whose sprite set can't be sent are left out.
    /// </summary>
    private JsonArray LayersJson(List<RiftLayer> list)
    {
        var layers = new JsonArray();
        foreach (var layer in list)
        {
            var key = "ss14:rsi:" + layer.Rsi;
            if (!EnsureSpriteSent(key))
                continue;
            var json = new JsonArray(key, layer.State, layer.Dir, layer.Color);
            if (layer.OffsetX != 0 || layer.OffsetY != 0)
                json.Add(new JsonArray(layer.OffsetX, layer.OffsetY)); // drawn on a neighbouring tile
            layers.Add(json);
        }

        return layers;
    }

    /// <summary>
    /// Sends the living people in the rift (both halves), in tiles relative to the anchor.
    /// </summary>
    private void SendPlayers()
    {
        if (!Connected || _conn == null)
            return;

        var list = new JsonArray();
        if (FindRift() is { } rift && EnsureSpriteSent(HumanRsiKey))
        {
            var origin = rift.Comp2.LocalPosition;
            var grid = rift.Comp2.GridUid;
            var rangeX = rift.Comp1.HalfWidth + 0.5f;
            var rangeY = rift.Comp1.HalfHeight + 0.5f;

            var query = EntityQueryEnumerator<HumanoidAppearanceComponent, TransformComponent>();
            while (query.MoveNext(out var uid, out var humanoid, out var xform))
            {
                if (xform.GridUid != grid || xform.ParentUid != grid || !_mobState.IsAlive(uid))
                    continue;

                var offset = xform.LocalPosition - origin;
                if (MathF.Abs(offset.X) > rangeX || MathF.Abs(offset.Y) > rangeY)
                    continue;

                list.Add(new JsonObject
                {
                    ["id"] = GetNetEntity(uid).Id.ToString(),
                    ["name"] = Name(uid),
                    ["x"] = MathF.Round(offset.X, 2),
                    ["y"] = MathF.Round(offset.Y, 2),
                    ["key"] = HumanRsiKey,
                    ["file"] = HumanState,
                    ["rot"] = MathF.Round((float) xform.LocalRotation.Reduced().Degrees),
                    ["layers"] = LayersJson(_visuals.PersonLayers(uid, humanoid)),
                });
            }
        }

        _conn.Send(new JsonObject { ["type"] = "players", ["list"] = list });
    }

    /// <summary>
    /// Mindustry's side of the rift: its floor (east half) goes to clients for drawing; its structures anywhere in
    /// the rift become proxies here, drawn with Mindustry's sprites, unless an SS14 structure holds the tile.
    /// </summary>
    private void HandleScene(JsonObject message)
    {
        if (!TryGetRift(out var rift, out var gridUid, out var grid, out var center))
        {
            ClearProxies();
            return;
        }

        // The rift moved (or is a new one): proxies stay where they were placed, so clear them there.
        if (_proxyAnchor != (gridUid, center))
        {
            ClearProxies();
            _proxyAnchor = (gridUid, center);
        }

        var halfWidth = rift.Comp1.HalfWidth;
        var halfHeight = rift.Comp1.HalfHeight;

        var scene = new MindustrySceneEvent { Rift = GetNetEntity(rift.Owner), HalfWidth = halfWidth, HalfHeight = halfHeight };
        if (message["floors"] is JsonArray floors)
        {
            foreach (var node in floors)
            {
                if (node is not JsonArray f || f.Count < 4 || (int?) f[0] is not { } x || (int?) f[1] is not { } y
                    || x < 0 || x >= halfWidth || Math.Abs(y) > halfHeight
                    || (string?) f[2] is not { } key || (string?) f[3] is not { } file)
                    continue;

                RequestMindustrySprite(key);
                scene.Floors.Add(new RiftSprite { X = x, Y = y, Key = key, File = file });
            }
        }

        LastScene = scene;
        RaiseNetworkEvent(scene);

        // Structures: one proxy per covered tile; the block's own tile carries the sprite.
        var wanted = new Dictionary<Vector2i, (string Kind, List<string> Keys, List<string> Files, float Rotation, int Size, Vector2i Origin)>();
        if (message["builds"] is JsonArray builds)
        {
            foreach (var node in builds)
            {
                if (node is not JsonArray b || b.Count < 6 || (int?) b[0] is not { } x || (int?) b[1] is not { } y
                    || (string?) b[2] is not { } kind || (float?) b[3] is not { } rotation || (int?) b[4] is not { } size
                    || size is < 1 or > 6 || b[5] is not JsonArray layers)
                    continue;

                var keys = new List<string>();
                var files = new List<string>();
                foreach (var l in layers)
                {
                    if (l is JsonArray layer && layer.Count >= 2 && (string?) layer[0] is { } key && (string?) layer[1] is { } file
                        && keys.Count < MaxProxyLayers)
                    {
                        keys.Add(key);
                        files.Add(file);
                        RequestMindustrySprite(key);
                    }
                }

                if (keys.Count == 0)
                    continue;

                var offset = -(size - 1) / 2;
                for (var dx = 0; dx < size; dx++)
                {
                    for (var dy = 0; dy < size; dy++)
                    {
                        var t = new Vector2i(x + offset + dx, y + offset + dy);
                        if (Math.Abs(t.X) > halfWidth || Math.Abs(t.Y) > halfHeight)
                            continue;
                        var main = t.X == x && t.Y == y;
                        wanted[t] = (main ? kind : "part", keys, files, rotation, size, new Vector2i(x, y));
                    }
                }
            }
        }

        foreach (var (offset, proxy) in _proxies.ToArray())
        {
            if (!TerminatingOrDeleted(proxy) && wanted.TryGetValue(offset, out var want)
                && TryComp<MindustryRiftProxyComponent>(proxy, out var comp)
                && comp.Kind == want.Kind && comp.LayerKeys.SequenceEqual(want.Keys) && comp.LayerFiles.SequenceEqual(want.Files)
                && MathHelper.CloseTo(comp.Rotation, want.Rotation))
                continue;

            if (!TerminatingOrDeleted(proxy))
                QueueDel(proxy);
            _proxies.Remove(offset);
        }

        foreach (var (offset, want) in wanted)
        {
            if (_proxies.ContainsKey(offset))
                continue;

            var tile = center + offset;
            if (HasOwnStructure(gridUid, grid, tile))
                continue;

            var conveyor = want.Kind == "conveyor";
            var proxy = Spawn(conveyor ? ProxyConveyorPrototype : ProxyBlockPrototype, _map.GridTileToLocal(gridUid, grid, tile));
            _transform.SetLocalRotation(proxy, conveyor
                ? FromMindustryRotation((int) MathF.Round(want.Rotation / 90f))
                : Angle.Zero);

            var comp = EnsureComp<MindustryRiftProxyComponent>(proxy);
            comp.Kind = want.Kind;
            comp.Key = want.Keys[0];
            comp.File = want.Files[0];
            comp.LayerKeys = want.Keys;
            comp.LayerFiles = want.Files;
            comp.Rotation = want.Rotation;
            comp.Size = want.Size;
            Dirty(proxy, comp);
            _proxies[offset] = proxy;
            _proxyOrigin[proxy] = want.Origin;
        }
    }

    /// <summary>
    /// Most layers one Mindustry block brings.
    /// </summary>
    public const int MaxProxyLayers = 8;

    private void ClearProxies()
    {
        foreach (var proxy in _proxies.Values)
        {
            if (!TerminatingOrDeleted(proxy))
                QueueDel(proxy);
            _proxyOrigin.Remove(proxy);
        }

        _proxies.Clear();
        _proxyAnchor = null;
    }

    /// <summary>
    /// Grid and anchor tile the proxies were placed around.
    /// </summary>
    private (EntityUid Grid, Vector2i Center)? _proxyAnchor;

    private void HandleBelts(JsonArray list)
    {
        if (FindRift() is not { } rift)
            return;

        var belts = new MindustryBeltsEvent { Rift = GetNetEntity(rift.Owner) };
        foreach (var node in list)
        {
            if (node is not JsonArray e || e.Count < 4 || (float?) e[0] is not { } x || (float?) e[1] is not { } y
                || !float.IsFinite(x) || !float.IsFinite(y) || (string?) e[2] is not { } key || belts.Items.Count >= 600)
                continue;

            if (key == "parcel")
            {
                // An SS14 thing in a parcel: clients draw the thing itself.
                if ((int?) e[3] is { } slot && _parcels.TryGetValue(slot, out var thing) && !TerminatingOrDeleted(thing)
                    && MetaData(thing).EntityPrototype is { } proto)
                    belts.Items.Add(new RiftSprite { X = x, Y = y, Key = "", File = "", Name = proto.ID });
                continue;
            }

            if ((string?) e[3] is not { } file)
                continue;
            RequestMindustrySprite(key);
            belts.Items.Add(new RiftSprite { X = x, Y = y, Key = key, File = file, Name = "" });
        }

        RaiseNetworkEvent(belts);
    }

    /// <summary>
    /// A Mindustry player took down the stand-in of an SS14 structure: the structure is destroyed here too.
    /// </summary>
    private void HandleBreak(JsonObject message)
    {
        if ((int?) message["x"] is not { } x || (int?) message["y"] is not { } y
            || !TryGetRift(out var rift, out var gridUid, out var grid, out var center)
            || x < -rift.Comp1.HalfWidth || x >= rift.Comp1.HalfWidth || Math.Abs(y) > rift.Comp1.HalfHeight)
            return;

        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, center + new Vector2i(x, y));
        while (anchored.MoveNext(out var ent))
        {
            if (Describe(ent.Value) is null)
                continue;
            _destructible.DestroyEntity(ent.Value);
            return;
        }
    }

    /// <summary>
    /// Proxies currently standing in for Mindustry structures.
    /// </summary>
    public IReadOnlyDictionary<Vector2i, EntityUid> Proxies => _proxies;

    private void HandleUnits(JsonArray list)
    {
        if (FindRift() is not { } rift)
            return;

        var units = new MindustryUnitsEvent { Rift = GetNetEntity(rift.Owner) };
        foreach (var node in list)
        {
            if (node is not JsonObject e || (float?) e["x"] is not { } x || (float?) e["y"] is not { } y
                || !float.IsFinite(x) || !float.IsFinite(y) || (string?) e["key"] is not { } key || (string?) e["file"] is not { } file)
                continue;

            RequestMindustrySprite(key);
            units.Units.Add(new RiftSprite
            {
                X = x, Y = y, Key = key, File = file, Rotation = (float?) e["rot"] ?? 0f, Name = (string?) e["name"] ?? "",
            });
        }

        RaiseNetworkEvent(units);
    }

    #endregion

    #region Incoming

    private void HandleIncomingItems(JsonObject message)
    {
        if ((long?) message["id"] is not { } id)
            return;

        if (_seen.Contains(id))
        {
            // We already took this one; the ack must have been lost.
            Reply("ack", id);
            return;
        }

        var item = (string?) message["item"];
        var amount = (int?) message["amount"] ?? 0;
        if (item != null && ParcelSlot(item) is { } slot)
        {
            HandleIncomingParcel(id, slot);
            return;
        }

        if (item == null || amount <= 0 || !_toStack.TryGetValue(item, out var stackType))
        {
            Reply("nack", id, "unknown_item");
            return;
        }

        if (FindReceiver(amount) is not { } receiver)
        {
            Reply("nack", id, "no_receiver");
            return;
        }

        receiver.Comp.Queue.Add((stackType, amount));
        Remember(id);
        Reply("ack", id);
    }

    private Entity<MindustryBridgeReceiverComponent>? FindReceiver(int amount)
    {
        Entity<MindustryBridgeReceiverComponent>? best = null;
        var bestQueued = int.MaxValue;

        var query = EntityQueryEnumerator<MindustryBridgeReceiverComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var receiver, out var xform))
        {
            if (!xform.Anchored || !_power.IsPowered(uid))
                continue;

            var queued = receiver.QueuedUnits;
            if (queued + amount > receiver.MaxQueued || queued >= bestQueued)
                continue;

            best = (uid, receiver);
            bestQueued = queued;
        }

        return best;
    }

    private void Remember(long id)
    {
        _seen.Add(id);
        _seenOrder.Enqueue(id);
        while (_seenOrder.Count > SeenCapacity)
            _seen.Remove(_seenOrder.Dequeue());
    }

    private void Reply(string type, long id, string? reason = null)
    {
        var message = new JsonObject { ["type"] = type, ["id"] = id };
        if (reason != null)
            message["reason"] = reason;
        _conn?.Send(message);
    }

    #endregion

    #region Machines

    private void UpdateTransmitters()
    {
        var query = EntityQueryEnumerator<MindustryBridgeTransmitterComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            var working = false;
            if (xform.Anchored && _power.IsPowered(uid) && Connected)
            {
                foreach (var item in _factory.GetLooseItemsOnTile(uid, xform))
                {
                    if (_unacked.Count + _toSend.Count >= MaxUnacked)
                        break;

                    if (!TryComp<StackComponent>(item, out var stack)
                        || !_toMindustry.TryGetValue(stack.StackTypeId, out var mindustryItem))
                        continue;

                    var shipment = new Shipment(_nextId++, mindustryItem, stack.StackTypeId, stack.Count);
                    QueueDel(item);
                    if (!SendShipment(shipment))
                        _toSend.Add((shipment, DateTime.MinValue));
                    working = true;
                }
            }

            _factory.SetWorking(uid, working);
        }
    }

    private void UpdateReceivers(float dt)
    {
        var query = EntityQueryEnumerator<MindustryBridgeReceiverComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var receiver, out var xform))
        {
            if (receiver.Queue.Count == 0 || !xform.Anchored || !_power.IsPowered(uid))
            {
                _factory.SetWorking(uid, false);
                continue;
            }

            var output = FactorySystem.GetOutputCoordinates(xform);
            if (_factory.CountItemsAt(output) >= receiver.MaxOutputPile)
            {
                _factory.SetWorking(uid, false);
                continue;
            }

            var (stackType, amount) = receiver.Queue[0];
            receiver.Queue.RemoveAt(0);

            if (stackType.StartsWith(ParcelPrefix) && ParcelSlot(stackType) is { } parcel)
            {
                ReleaseParcel(parcel, output, null);
                _factory.SetWorking(uid, true);
                continue;
            }

            if (_proto.TryIndex<StackPrototype>(stackType, out var stackProto))
                _stack.SpawnMultiple(stackProto.Spawn, amount, output);

            _factory.SetWorking(uid, true);
        }
    }

    private void OnTransmitterExamined(EntityUid uid, MindustryBridgeTransmitterComponent component, ExaminedEvent args)
    {
        if (!args.IsInDetailsRange)
            return;

        using (args.PushGroup(nameof(MindustryBridgeTransmitterComponent)))
        {
            PushConnectionLine(args);
            if (PendingUnits > 0)
                args.PushMarkup(Loc.GetString("mindustry-bridge-pending", ("count", PendingUnits)));

            if (CoreItems is { Count: > 0 } core)
            {
                var top = core.OrderByDescending(kv => kv.Value).Take(8)
                    .Select(kv => $"{kv.Value} {kv.Key}");
                args.PushMarkup(Loc.GetString("mindustry-bridge-core", ("items", string.Join(", ", top))));
            }
        }
    }

    private void OnReceiverExamined(EntityUid uid, MindustryBridgeReceiverComponent receiver, ExaminedEvent args)
    {
        if (!args.IsInDetailsRange)
            return;

        using (args.PushGroup(nameof(MindustryBridgeReceiverComponent)))
        {
            PushConnectionLine(args);
            args.PushMarkup(Loc.GetString("factory-output-direction"));
            if (receiver.Queue.Count > 0)
                args.PushMarkup(Loc.GetString("mindustry-bridge-queued", ("count", receiver.QueuedUnits)));
        }
    }

    private void PushConnectionLine(ExaminedEvent args)
    {
        args.PushMarkup(Loc.GetString(!_enabled || string.IsNullOrEmpty(_token)
            ? "mindustry-bridge-disabled"
            : Connected
                ? "mindustry-bridge-connected"
                : "mindustry-bridge-disconnected"));
        PushWaveLine(args);
    }

    #endregion
}
