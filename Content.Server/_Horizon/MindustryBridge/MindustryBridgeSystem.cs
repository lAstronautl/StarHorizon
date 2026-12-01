using System.Linq;
using System.Text.Json.Nodes;
using Content.Server._Horizon.Factory;
using Content.Server._Horizon.MindustryBridge.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.Stack;
using Content.Shared._Horizon.CCVar;
using Content.Shared._Horizon.MindustryBridge;
using Content.Shared.Examine;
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
using Robust.Shared.Prototypes;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// The SS14 side of the Mindustry bridge (see <c>CONTRACT.md</c> next to this file): it keeps a connection to the
/// <c>horizon-bridge</c> mod on a Mindustry server, sends the items put on transmitters to the Mindustry core and
/// drops the items the Mindustry uplink sends out of receivers. Every shipment is acknowledged, so an item is
/// owned by exactly one game at a time and nothing is lost or doubled while both servers run.
/// </summary>
public sealed class MindustryBridgeSystem : EntitySystem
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

    /// <summary>
    /// Mirrors disappear when no snapshot came for this long.
    /// </summary>
    private static readonly TimeSpan MirrorTimeout = TimeSpan.FromSeconds(2);

    public const string MirrorPrototype = "MindustryDroneMirror";

    private const float RiftInterval = 0.5f;

    /// <summary>
    /// Stand-in prototypes for each structure kind built on the Mindustry side of the rift.
    /// </summary>
    private static readonly Dictionary<string, string> ProxyPrototypes = new()
    {
        ["conveyor"] = "MindustryRiftConveyor",
        ["wall"] = "MindustryRiftWall",
        ["block"] = "MindustryRiftBlock",
    };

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
    private float _riftAccumulator;

    /// <summary>
    /// Proxies placed for Mindustry structures, by offset from the rift anchor.
    /// </summary>
    private readonly Dictionary<Vector2i, EntityUid> _proxies = new();

    private readonly Dictionary<string, EntityUid> _mirrors = new();
    private DateTime _lastPlayers;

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

        Subs.CVar(_cfg, HorizonCCVars.MindustryBridgeEnabled, v => _enabled = v, true);
        Subs.CVar(_cfg, HorizonCCVars.MindustryBridgeAddress, v => _address = v, true);
        Subs.CVar(_cfg, HorizonCCVars.MindustryBridgeToken, v => _token = v, true);

        SubscribeLocalEvent<MindustryBridgeTransmitterComponent, ExaminedEvent>(OnTransmitterExamined);
        SubscribeLocalEvent<MindustryBridgeReceiverComponent, ExaminedEvent>(OnReceiverExamined);
        SubscribeLocalEvent<PrototypesReloadedEventArgs>(OnPrototypesReloaded);

        LoadItemTable();
    }

    public override void Shutdown()
    {
        base.Shutdown();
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
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        UpdateConnection();

        _playersAccumulator += frameTime;
        if (_playersAccumulator >= PlayersInterval)
        {
            _playersAccumulator = 0f;
            SendPlayers();
            if (_mirrors.Count > 0 && DateTime.UtcNow - _lastPlayers > MirrorTimeout)
                ClearMirrors();
        }

        _riftAccumulator += frameTime;
        if (_riftAccumulator >= RiftInterval)
        {
            _riftAccumulator = 0f;
            SendRift();
        }

        _accumulator += frameTime;
        if (_accumulator < TickInterval)
            return;

        var dt = _accumulator;
        _accumulator = 0f;

        UpdateTransmitters();
        UpdateReceivers(dt);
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
        ClearMirrors();
        ClearProxies();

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
            case "rift":
                if (message["tiles"] is JsonArray tiles)
                    HandleRift(tiles);
                break;
            case "players":
                if (message["list"] is JsonArray list)
                    HandlePlayers(list);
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
            // The Mindustry server is new or restarted: its ids start over.
            _seen.Clear();
            _seenOrder.Clear();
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

    #region Players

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

    /// <summary>
    /// Sends the living humanoids inside the rift, in tiles relative to its anchor (x east, y north).
    /// </summary>
    private void SendPlayers()
    {
        if (!Connected || _conn == null)
            return;

        var list = new JsonArray();
        if (FindRift() is { } rift)
        {
            var origin = rift.Comp2.LocalPosition;
            var grid = rift.Comp2.GridUid;
            var range = rift.Comp1.Radius + 0.5f;

            var query = EntityQueryEnumerator<HumanoidAppearanceComponent, TransformComponent>();
            while (query.MoveNext(out var uid, out _, out var xform))
            {
                if (xform.GridUid != grid || xform.ParentUid != grid || !_mobState.IsAlive(uid))
                    continue;

                var offset = xform.LocalPosition - origin;
                if (MathF.Abs(offset.X) > range || MathF.Abs(offset.Y) > range)
                    continue;

                list.Add(new JsonObject
                {
                    ["id"] = GetNetEntity(uid).Id.ToString(),
                    ["name"] = Name(uid),
                    ["x"] = MathF.Round(offset.X, 2),
                    ["y"] = MathF.Round(offset.Y, 2),
                });
            }
        }

        _conn.Send(new JsonObject { ["type"] = "players", ["list"] = list });
    }

    /// <summary>
    /// Places one mirror per Mindustry player in the rift and removes the ones that left.
    /// </summary>
    private void HandlePlayers(JsonArray list)
    {
        _lastPlayers = DateTime.UtcNow;

        if (FindRift() is not { } rift)
        {
            ClearMirrors();
            return;
        }

        var seen = new HashSet<string>();
        foreach (var node in list)
        {
            if (node is not JsonObject entry
                || (string?) entry["id"] is not { } id
                || (float?) entry["x"] is not { } x
                || (float?) entry["y"] is not { } y
                || !float.IsFinite(x) || !float.IsFinite(y)
                || MathF.Abs(x) > 500 || MathF.Abs(y) > 500)
                continue;

            seen.Add(id);
            var coords = new EntityCoordinates(rift.Comp2.ParentUid, rift.Comp2.LocalPosition + new Vector2(x, y));

            if (!_mirrors.TryGetValue(id, out var mirror) || TerminatingOrDeleted(mirror))
            {
                mirror = Spawn(MirrorPrototype, coords);
                EnsureComp<MindustryMirrorComponent>(mirror).RemoteId = id;
                _mirrors[id] = mirror;
            }
            else
            {
                _transform.SetCoordinates(mirror, coords);
            }

            var name = (string?) entry["name"];
            if (!string.IsNullOrWhiteSpace(name))
            {
                var label = Loc.GetString("mindustry-bridge-mirror-name", ("name", name.Length > 32 ? name[..32] : name));
                if (Name(mirror) != label)
                    _meta.SetEntityName(mirror, label);
            }
        }

        foreach (var (id, mirror) in _mirrors.ToArray())
        {
            if (seen.Contains(id))
                continue;

            QueueDel(mirror);
            _mirrors.Remove(id);
        }
    }

    private void ClearMirrors()
    {
        foreach (var mirror in _mirrors.Values)
            QueueDel(mirror);
        _mirrors.Clear();
    }

    #endregion

    #region Rift structures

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
    /// What kind of rift structure an SS14 entity is, or null if it doesn't cross the rift.
    /// </summary>
    private (string Kind, int Rotation)? Classify(EntityUid uid)
    {
        if (HasComp<MindustryRiftProxyComponent>(uid) || HasComp<MindustryRiftComponent>(uid) || HasComp<MindustryMirrorComponent>(uid))
            return null;

        if (HasComp<ConveyorComponent>(uid))
            return ("conveyor", ToMindustryRotation(Transform(uid).LocalRotation));

        if (_tag.HasTag(uid, WallTag))
            return ("wall", 0);

        if (HasComp<FactoryCrafterComponent>(uid) || HasComp<FactoryDrillComponent>(uid) || HasComp<FactoryUnloaderComponent>(uid)
            || HasComp<FactoryCollectorComponent>(uid) || HasComp<FactoryItemTurretComponent>(uid)
            || HasComp<MindustryBridgeTransmitterComponent>(uid) || HasComp<MindustryBridgeReceiverComponent>(uid))
            return ("block", 0);

        return null;
    }

    /// <summary>
    /// The SS14 structure on a tile that crosses the rift: conveyors first, then walls, then other blocks.
    /// </summary>
    private (string Kind, int Rotation)? OwnStructureAt(EntityUid gridUid, MapGridComponent grid, Vector2i tile)
    {
        (string Kind, int Rotation)? best = null;
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tile);
        while (anchored.MoveNext(out var ent))
        {
            if (Classify(ent.Value) is not { } found)
                continue;

            if (best == null || Priority(found.Kind) < Priority(best.Value.Kind))
                best = found;
        }

        return best;

        static int Priority(string kind) => kind switch { "conveyor" => 0, "wall" => 1, _ => 2 };
    }

    private bool TryGetRiftTile(out Entity<MindustryRiftComponent, TransformComponent> rift, out EntityUid gridUid,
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
    /// Sends the structures SS14 players built in the rift (not the proxies the bridge placed).
    /// </summary>
    private void SendRift()
    {
        if (!Connected || _conn == null)
            return;

        var tiles = new JsonArray();
        var radius = 0;
        if (TryGetRiftTile(out var rift, out var gridUid, out var grid, out var center))
        {
            radius = rift.Comp1.Radius;
            for (var x = -radius; x <= radius; x++)
            {
                for (var y = -radius; y <= radius; y++)
                {
                    if (OwnStructureAt(gridUid, grid, center + new Vector2i(x, y)) is not { } found)
                        continue;

                    tiles.Add(new JsonObject { ["x"] = x, ["y"] = y, ["kind"] = found.Kind, ["rot"] = found.Rotation });
                }
            }
        }

        _conn.Send(new JsonObject { ["type"] = "rift", ["radius"] = radius, ["tiles"] = tiles });
    }

    /// <summary>
    /// Makes the proxies match the Mindustry side's latest snapshot of its structures in the rift.
    /// </summary>
    private void HandleRift(JsonArray tiles)
    {
        if (!TryGetRiftTile(out var rift, out var gridUid, out var grid, out var center))
        {
            ClearProxies();
            return;
        }

        var radius = rift.Comp1.Radius;
        var wanted = new Dictionary<Vector2i, (string Kind, int Rotation)>();
        foreach (var node in tiles)
        {
            if (node is not JsonObject entry
                || (int?) entry["x"] is not { } x || (int?) entry["y"] is not { } y
                || Math.Abs(x) > radius || Math.Abs(y) > radius
                || (string?) entry["kind"] is not { } kind || !ProxyPrototypes.ContainsKey(kind))
                continue;

            wanted[new Vector2i(x, y)] = (kind, (int?) entry["rot"] ?? 0);
        }

        // Drop proxies that are gone on the Mindustry side, changed, or were removed here.
        foreach (var (offset, proxy) in _proxies.ToArray())
        {
            if (!TerminatingOrDeleted(proxy)
                && wanted.TryGetValue(offset, out var want)
                && TryComp<MindustryRiftProxyComponent>(proxy, out var comp)
                && comp.Kind == want.Kind && comp.Rotation == want.Rotation)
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
            // A structure built here in SS14 keeps its tile; Mindustry's shows only in Mindustry.
            if (OwnStructureAt(gridUid, grid, tile) != null)
                continue;

            var coords = _map.GridTileToLocal(gridUid, grid, tile);
            var proxy = Spawn(ProxyPrototypes[want.Kind], coords);
            if (want.Kind == "conveyor")
                _transform.SetLocalRotation(proxy, FromMindustryRotation(want.Rotation));

            var proxyComp = EnsureComp<MindustryRiftProxyComponent>(proxy);
            proxyComp.Kind = want.Kind;
            proxyComp.Rotation = want.Rotation;
            _proxies[offset] = proxy;
        }
    }

    private void ClearProxies()
    {
        foreach (var proxy in _proxies.Values)
        {
            if (!TerminatingOrDeleted(proxy))
                QueueDel(proxy);
        }

        _proxies.Clear();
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
    }

    #endregion
}
