#nullable enable
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using Content.Server._Horizon.MindustryBridge;
using Content.Shared._Horizon.CCVar;
using Content.Shared._Horizon.MindustryBridge;
using Content.Shared.Stacks;
using Content.Shared.FixedPoint;
using Content.Shared.Damage;
using Content.Shared.Damage.Systems;
using Content.Shared.Doors.Components;
using Content.Shared.Doors.Systems;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Humanoid;
using Content.Shared.Inventory;
using Content.Client._Horizon.MindustryBridge;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Robust.Shared.Maths;
using Robust.Client.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using static Content.IntegrationTests.Tests._Horizon.FactoryTest;

namespace Content.IntegrationTests.Tests._Horizon;

/// <summary>
/// The SS14 side of the Mindustry bridge against a fake Mindustry peer that speaks the protocol in
/// <c>Content.Server/_Horizon/MindustryBridge/CONTRACT.md</c>, plus one optional run against a real Mindustry
/// server with the horizon-bridge mod (set HORIZON_MINDUSTRY_E2E).
/// </summary>
[TestFixture]
public sealed class MindustryBridgeTest
{
    private const string Token = "test-token";

    /// <summary>
    /// A stand-in for the horizon-bridge Mindustry mod: listens on an ephemeral port, answers the handshake
    /// and records every line SS14 sends.
    /// </summary>
    private sealed class FakeMindustry : IDisposable
    {
        public readonly int Port;
        public readonly ConcurrentQueue<JsonObject> Received = new();
        public volatile bool PeerClosed;

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private TcpClient? _client;
        private StreamWriter? _writer;

        public FakeMindustry()
        {
            _listener.Start();
            Port = ((IPEndPoint) _listener.LocalEndpoint).Port;
        }

        public Task AcceptAsync(string token, string session = "fake-session-1")
        {
            return Task.Run(async () =>
            {
                _client = await _listener.AcceptTcpClientAsync();
                var stream = _client.GetStream();
                _writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
                Send(new JsonObject
                {
                    ["type"] = "hello", ["proto"] = BridgeConnection.ProtocolName,
                    ["version"] = BridgeConnection.ProtocolVersion, ["side"] = "mindustry",
                    ["session"] = session, ["token"] = token,
                });

                _ = Task.Run(async () =>
                {
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    try
                    {
                        while (await reader.ReadLineAsync() is { } line)
                        {
                            if (JsonNode.Parse(line) is JsonObject obj)
                                Received.Enqueue(obj);
                        }
                    }
                    catch (IOException)
                    {
                    }

                    PeerClosed = true;
                });
            });
        }

        public void Send(JsonObject message)
        {
            lock (this)
            {
                _writer!.WriteLine(message.ToJsonString());
            }
        }

        /// <summary>
        /// Removes and returns the first received message of a type, if any.
        /// </summary>
        public JsonObject? Take(string type)
        {
            var kept = new List<JsonObject>();
            JsonObject? found = null;
            while (Received.TryDequeue(out var msg))
            {
                if (found == null && (string?) msg["type"] == type)
                    found = msg;
                else
                    kept.Add(msg);
            }

            foreach (var msg in kept)
                Received.Enqueue(msg);
            return found;
        }

        public void Dispose()
        {
            _client?.Dispose();
            _listener.Stop();
        }
    }

    private static async Task Enable(Pair.TestPair pair, string address, string token)
    {
        await pair.Server.WaitPost(() =>
        {
            pair.Server.CfgMan.SetCVar(MindustryBridgeCVars.Token, token);
            pair.Server.CfgMan.SetCVar(MindustryBridgeCVars.Address, address);
            pair.Server.CfgMan.SetCVar(MindustryBridgeCVars.Enabled, true);
        });
    }

    /// <summary>
    /// Runs the server until <paramref name="condition"/> holds (checked on the server thread) or time runs out.
    /// </summary>
    private static async Task<bool> RunUntil(Pair.TestPair pair, Func<bool> condition, float seconds = 10f)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            await pair.RunTicksSync(5);
            var done = false;
            await pair.Server.WaitPost(() => done = condition());
            if (done)
                return true;
        }

        return false;
    }

    /// <summary>
    /// A spot in a 32-tile planet square with nothing on it this far around (by the cells sent to Mindustry); if the
    /// planet came out too rocky for one, a spot cleared for the test, as a player would dig one out.
    /// </summary>
    private static async Task<(int X, int Y)> FreeSpot(Pair.TestPair pair, (EntityUid Map, Vector2i Origin, int Size) link,
        List<JsonArray> cells, int marginX, int marginY)
    {
        var free = Enumerable.Range(0, 32 * 32).Select(i => (X: i % 32, Y: i / 32))
            .Where(p => p.X > 3 && p.Y > 3 && p.X < 28 && p.Y < 28
                        && !cells.Any(c => Math.Abs((int) c[0]! - p.X) <= marginX && Math.Abs((int) c[1]! - p.Y) <= marginY))
            .Select(p => ((int X, int Y)?) p).FirstOrDefault();
        if (free is { } found)
            return found;

        var spot = (X: 12, Y: 12);
        var server = pair.Server;
        await server.WaitPost(() =>
        {
            var entMan = server.EntMan;
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(link.Map);
            var from = link.Origin + new Vector2i(spot.X - marginX, spot.Y - marginY);
            entMan.System<Content.Server.Parallax.BiomeSystem>().ReserveTiles(link.Map,
                new Box2(from, from + new Vector2i(2 * marginX + 1, 2 * marginY + 1)).Enlarged(-0.1f), new List<(Vector2i, Tile)>());
            for (var dx = -marginX; dx <= marginX; dx++)
                for (var dy = -marginY; dy <= marginY; dy++)
                    foreach (var thing in maps.GetAnchoredEntities(link.Map, grid, link.Origin + new Vector2i(spot.X + dx, spot.Y + dy)).ToList())
                        entMan.DeleteEntity(thing);
        });
        await pair.RunTicksSync(Ticks(pair, 1f));
        return spot;
    }

    private static async Task<JsonObject?> RunUntilReceived(Pair.TestPair pair, FakeMindustry fake, string type, float seconds = 10f)
    {
        JsonObject? got = null;
        await RunUntil(pair, () => (got = fake.Take(type)) != null, seconds);
        return got;
    }

    private static async Task Disable(Pair.TestPair pair)
    {
        await pair.Server.WaitPost(() => pair.Server.CfgMan.SetCVar(MindustryBridgeCVars.Enabled, false));
        await pair.RunTicksSync(2);

        // The planets a test spawned go with it: on a pooled server their dungeons' mobs would live on into the next
        // tests and die there.
        await pair.Server.WaitPost(() =>
        {
            var planets = pair.Server.System<Content.Server._Horizon.Planet.PlanetSystem>().LoadedPlanets;
            foreach (var (id, map) in planets.ToList())
            {
                if (pair.Server.EntMan.EntityExists(map))
                    pair.Server.EntMan.DeleteEntity(map);
                planets.Remove(id);
            }
        });
        await pair.RunTicksSync(2);
    }

    [Test]
    public async Task TransmitterShipsItemsAndForgetsThemOnAck()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();
        var (grid, _) = await MakeFloor(pair);

        using var fake = new FakeMindustry();
        var accept = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);

        Assert.That(await RunUntil(pair, () => bridge.Connected), "SS14 should connect and finish the handshake");
        var hello = await RunUntilReceived(pair, fake, "hello");
        Assert.That(hello, Is.Not.Null);
        Assert.That((string?) hello!["token"], Is.EqualTo(Token));
        Assert.That((string?) hello["side"], Is.EqualTo("ss14"));

        await server.WaitPost(() =>
        {
            SpawnMachine(entMan, "MindustryBridgeTransmitter", At(grid, 0, 0));
            entMan.System<SharedStackSystem>().SetCount(entMan.SpawnEntity("MindustryCopper1", At(grid, 0, 0)), 5);
            // Not in the bridge table: stays on the floor.
            entMan.SpawnEntity("SheetSteel1", At(grid, 0, 0));
        });

        var items = await RunUntilReceived(pair, fake, "items");
        Assert.That(items, Is.Not.Null, "The transmitter should ship the copper");
        Assert.That((string?) items!["item"], Is.EqualTo("copper"));
        Assert.That((int?) items["amount"], Is.EqualTo(5));

        await server.WaitAssertion(() =>
        {
            Assert.That(CountOnTile(entMan, grid, 0, 0, "MindustryCopper"), Is.EqualTo(0));
            Assert.That(CountOnTile(entMan, grid, 0, 0, "Steel"), Is.EqualTo(1), "Unmapped items stay");
            Assert.That(bridge.PendingUnits, Is.EqualTo(5), "Held until Mindustry acknowledges");
        });

        fake.Send(new JsonObject { ["type"] = "ack", ["id"] = (long) items["id"]! });
        Assert.That(await RunUntil(pair, () => bridge.PendingUnits == 0), "An ack hands the items over to Mindustry");

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ReceiverDropsIncomingItemsOnceAndRefusesUnknownOnes()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();
        var (grid, _) = await MakeFloor(pair);

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));

        // No receiver yet: Mindustry keeps the items.
        fake.Send(new JsonObject { ["type"] = "items", ["id"] = 1L, ["item"] = "lead", ["amount"] = 3 });
        var nack = await RunUntilReceived(pair, fake, "nack");
        Assert.That((string?) nack?["reason"], Is.EqualTo("no_receiver"));

        await server.WaitPost(() => SpawnMachine(entMan, "MindustryBridgeReceiver", At(grid, 0, 0)));
        await pair.RunTicksSync(2);

        fake.Send(new JsonObject { ["type"] = "items", ["id"] = 2L, ["item"] = "lead", ["amount"] = 3 });
        var ack = await RunUntilReceived(pair, fake, "ack");
        Assert.That((long?) ack?["id"], Is.EqualTo(2L));

        // The same shipment again (its ack got lost): acknowledged, not dropped twice.
        fake.Send(new JsonObject { ["type"] = "items", ["id"] = 2L, ["item"] = "lead", ["amount"] = 3 });
        Assert.That((long?) (await RunUntilReceived(pair, fake, "ack"))?["id"], Is.EqualTo(2L));

        fake.Send(new JsonObject { ["type"] = "items", ["id"] = 3L, ["item"] = "spore-pod", ["amount"] = 1 });
        Assert.That((string?) (await RunUntilReceived(pair, fake, "nack"))?["reason"], Is.EqualTo("unknown_item"));

        await pair.RunTicksSync(Ticks(pair, 1f));
        await server.WaitAssertion(() =>
            Assert.That(CountOnTile(entMan, grid, 0, -1, "MindustryLead"), Is.EqualTo(3), "3 lead dropped exactly once"));

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RefusedShipmentIsSentAgain()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();
        var (grid, _) = await MakeFloor(pair);

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));

        await server.WaitPost(() =>
        {
            SpawnMachine(entMan, "MindustryBridgeTransmitter", At(grid, 0, 0));
            entMan.SpawnEntity("Coal1", At(grid, 0, 0));
        });

        var first = await RunUntilReceived(pair, fake, "items");
        Assert.That((string?) first?["item"], Is.EqualTo("coal"));
        fake.Send(new JsonObject { ["type"] = "nack", ["id"] = (long) first!["id"]!, ["reason"] = "core_full" });

        var again = await RunUntilReceived(pair, fake, "items", 10f);
        Assert.That(again, Is.Not.Null, "A refused shipment is retried");
        Assert.That((long?) again!["id"], Is.EqualTo((long) first["id"]!), "with the same id, so Mindustry can drop repeats");

        fake.Send(new JsonObject { ["type"] = "ack", ["id"] = (long) again["id"]! });
        Assert.That(await RunUntil(pair, () => bridge.PendingUnits == 0));

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task WrongTokenIsRejected()
    {
        await using var pair = await PoolManager.GetServerClient();
        var bridge = pair.Server.System<MindustryBridgeSystem>();

        // The bridge logs the mismatch as an error on purpose; don't fail the test on that line.
        await pair.Server.WaitPost(() =>
            pair.Server.CfgMan.SetCVar(Robust.UnitTesting.RTCVars.FailureLogLevel, Robust.Shared.Log.LogLevel.Fatal));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync("not-the-token");
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);

        Assert.That(await RunUntil(pair, () => fake.PeerClosed, 10f), "SS14 should hang up on a peer with the wrong token");
        await pair.Server.WaitAssertion(() => Assert.That(bridge.Connected, Is.False));

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    // ---- Rift: structures and people across, tile for tile ----

    [Test]
    public void RotationsMapBetweenTheGames()
    {
        // SS14 0° faces south; Mindustry 0 is east, 1 north, 2 west, 3 south.
        Assert.That(MindustryBridgeSystem.ToMindustryRotation(Angle.FromDegrees(90)), Is.EqualTo(0));
        Assert.That(MindustryBridgeSystem.ToMindustryRotation(Angle.FromDegrees(180)), Is.EqualTo(1));
        Assert.That(MindustryBridgeSystem.ToMindustryRotation(Angle.FromDegrees(270)), Is.EqualTo(2));
        Assert.That(MindustryBridgeSystem.ToMindustryRotation(Angle.Zero), Is.EqualTo(3));
        Assert.That(MindustryBridgeSystem.ToMindustryRotation(Angle.FromDegrees(-90)), Is.EqualTo(2));
        for (var rot = 0; rot < 4; rot++)
            Assert.That(MindustryBridgeSystem.ToMindustryRotation(MindustryBridgeSystem.FromMindustryRotation(rot)), Is.EqualTo(rot));

        // The direction a conveyor moves things agrees: Mindustry 0 (east) is +x in SS14.
        var east = MindustryBridgeSystem.FromMindustryRotation(0).ToWorldVec();
        Assert.That(east.X, Is.EqualTo(1f).Within(1e-4));
        Assert.That(east.Y, Is.EqualTo(0f).Within(1e-4));
    }

    /// <summary>
    /// Entities of a prototype whose grid position is the centre of tile (x, y).
    /// </summary>
    private static List<EntityUid> OnTile(IEntityManager entMan, string proto, int x, int y)
    {
        var found = new List<EntityUid>();
        var query = entMan.EntityQueryEnumerator<MetaDataComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var meta, out var xform))
        {
            if (meta.EntityPrototype?.ID != proto || entMan.IsQueuedForDeletion(uid) || meta.EntityLifeStage >= EntityLifeStage.Terminating)
                continue;
            var pos = xform.LocalPosition;
            if (MathF.Abs(pos.X - (x + 0.5f)) < 0.3f && MathF.Abs(pos.Y - (y + 0.5f)) < 0.3f)
                found.Add(uid);
        }

        return found;
    }

    // ---- Sprites across the bridge ----

    [Test]
    public async Task MindustryGetsWholeRsiFromSs14()
    {
        await using var pair = await PoolManager.GetServerClient();
        var bridge = pair.Server.System<MindustryBridgeSystem>();

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));

        const string key = "ss14:rsi:Structures/Walls/solid.rsi";
        fake.Send(new JsonObject { ["type"] = "sprite-request", ["key"] = key });

        var files = new Dictionary<string, byte[]>();
        var count = -1;
        Assert.That(await RunUntil(pair, () =>
        {
            while (fake.Take("sprite-file") is { } f)
            {
                if ((string?) f["key"] != key)
                    continue;
                count = (int) f["count"]!;
                files[(string) f["name"]!] = Convert.FromBase64String((string) f["data"]!);
            }

            return count > 0 && files.Count == count;
        }), "SS14 should send every file of the RSI");

        using var meta = System.Text.Json.JsonDocument.Parse(files["meta.json"]);
        var states = meta.RootElement.GetProperty("states").EnumerateArray().Select(st => st.GetProperty("name").GetString() + ".png").ToList();
        Assert.That(states, Is.Not.Empty);
        Assert.That(files.Keys.Where(k => k != "meta.json"), Is.EquivalentTo(states), "every state of the RSI, nothing else");
        foreach (var state in states)
            Assert.That(Image.Identify(files[state]), Is.Not.Null, $"{state} is a PNG");

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    private static byte[] TestPng(byte r, byte g, byte b)
    {
        using var img = new Image<Rgba32>(32, 32, new Rgba32(r, g, b, 255));
        using var stream = new MemoryStream();
        img.SaveAsPng(stream);
        return stream.ToArray();
    }

    [Test]
    public async Task MindustrySpriteSetReachesSs14Clients()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true });
        var bridge = pair.Server.System<MindustryBridgeSystem>();
        var clientSprites = pair.Client.System<MindustrySpriteCacheSystem>();

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));

        // SS14 asks Mindustry for a set and Mindustry answers file by file.
        const string key = "md:block:test-block";
        await pair.Server.WaitPost(() => bridge.RequestMindustrySprite(key));
        var request = await RunUntilReceived(pair, fake, "sprite-request");
        Assert.That((string?) request?["key"], Is.EqualTo(key));

        var pngs = new Dictionary<string, byte[]> { ["test-block.png"] = TestPng(200, 80, 40), ["test-block-top.png"] = TestPng(40, 80, 200) };
        var i = 0;
        foreach (var (name, data) in pngs)
        {
            fake.Send(new JsonObject
            {
                ["type"] = "sprite-file", ["key"] = key, ["name"] = name, ["index"] = i++, ["count"] = pngs.Count,
                ["data"] = Convert.ToBase64String(data),
            });
        }

        Assert.That(await RunUntil(pair, () => bridge.GetMindustryBundle(key) is { Count: 2 }), "the server assembles the set");

        var ready = false;
        for (var tries = 0; tries < 60 && !ready; tries++)
        {
            await pair.RunTicksSync(5);
            await pair.Client.WaitPost(() => ready = clientSprites.IsReady(key));
        }
        Assert.That(ready, "the set reaches the connected SS14 client");

        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(clientSprites.GetFiles(key), Is.EquivalentTo(pngs.Keys));
            Assert.That(clientSprites.TryGetTexture(key, "test-block-top.png", out var texture));
            Assert.That(texture.Size, Is.EqualTo(new Vector2i(32, 32)));
        });

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    // ---- Rift: a line between the worlds; each side's structures anywhere in it ----

    [Test]
    public async Task RiftSceneCarriesSs14FloorStructuresAndPeople()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();
        var (grid, _) = await MakeFloor(pair);

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));

        await server.WaitPost(() =>
        {
            entMan.SpawnEntity("MindustryRift", At(grid, 0, 0));
            entMan.SpawnEntity("WallSolid", At(grid, -1, 0));                 // SS14's own half
            var belt = entMan.SpawnEntity("ConveyorBelt", At(grid, 1, 0));    // built on Mindustry's half
            entMan.System<SharedTransformSystem>().SetLocalRotation(belt, Angle.FromDegrees(90));
            entMan.SpawnEntity("MobHuman", At(grid, 0, -1));
        });

        var spriteKeys = new HashSet<string>();
        JsonObject? scene = null;
        Assert.That(await RunUntil(pair, () =>
        {
            while (fake.Take("sprite-file") is { } f)
                spriteKeys.Add((string) f["key"]!);
            if (fake.Take("scene") is { } got && got["builds"] is JsonArray b && b.Count >= 2)
                scene = got;
            return scene != null;
        }), "Mindustry should get SS14's scene");

        var floors = ((JsonArray) scene!["floors"]!).OfType<JsonArray>().ToList();
        Assert.That(floors, Is.Not.Empty);
        Assert.That(floors.All(f => (int) f[0]! < 0), "only SS14's own (west) half of the floor");
        Assert.That(floors.All(f => ((string) f[2]!).StartsWith("ss14:tex:") && spriteKeys.Contains((string) f[2]!)),
            "floor textures are sent before the scene");

        var builds = ((JsonArray) scene["builds"]!).OfType<JsonArray>().ToList();
        var wall = builds.Single(b => (int) b[0]! == -1 && (int) b[1]! == 0);
        Assert.That((string) wall[2]!, Is.EqualTo("wall"));
        var conveyor = builds.Single(b => (int) b[0]! == 1 && (int) b[1]! == 0);
        Assert.That((string) conveyor[2]!, Is.EqualTo("conveyor"), "SS14 structures on Mindustry's half are sent too");
        Assert.That((float) conveyor[3]!, Is.EqualTo(90f));
        foreach (var b in builds)
        {
            var layer = (JsonArray) ((JsonArray) b[5]!)[0]!;
            Assert.That((string) layer[0]!, Does.StartWith("ss14:rsi:"));
            Assert.That(spriteKeys, Does.Contain((string) layer[0]!), "each structure's RSI goes across whole");
        }

        JsonObject? person = null;
        Assert.That(await RunUntil(pair, () =>
        {
            if (fake.Take("players")?["list"] is JsonArray list && list.Count > 0)
                person = (JsonObject) list[0]!;
            return person != null;
        }));
        Assert.That((string?) person!["key"], Is.EqualTo(MindustryBridgeSystem.HumanRsiKey));
        Assert.That((float) person["y"]!, Is.EqualTo(-1f).Within(0.05f));

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// Mindustry gets what an SS14 client would see: walls joined to their neighbours (IconSmooth corner layers with
    /// their fixed directions), doors in their current state with only the layers the client shows, and people
    /// put together from body parts in their skin colour with their clothes on top.
    /// </summary>
    [Test]
    public async Task RiftSendsWhatSs14ClientsSee()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();
        var (grid, _) = await MakeFloor(pair);

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));

        EntityUid door = default, human = default;
        await server.WaitPost(() =>
        {
            // More floor to the west, so everything below can be anchored. Each new tile touches one already laid.
            var maps = entMan.System<SharedMapSystem>();
            var gridComp = entMan.GetComponent<MapGridComponent>(grid);
            var floor = maps.GetTileRef(grid, gridComp, new Vector2i(0, 0)).Tile;
            for (var x = 0; x >= -5; x--)
                for (var y = -3; y <= 3; y++)
                    maps.SetTile(grid, gridComp, new Vector2i(x, y), floor);

            entMan.SpawnEntity("MindustryRift", At(grid, 0, 0));
            entMan.SpawnEntity("WallSolid", At(grid, -3, 0));
            entMan.SpawnEntity("WallSolid", At(grid, -2, 0));
            door = entMan.SpawnEntity("Airlock", At(grid, -4, 2));
            human = entMan.SpawnEntity("MobHuman", At(grid, 0, -2));
            entMan.System<SharedGodmodeSystem>().EnableGodmode(human); // the new floor has no air
            var suit = entMan.SpawnEntity("ClothingUniformJumpsuitColorGrey", At(grid, 0, -2));
            Assert.That(entMan.System<InventorySystem>().TryEquip(human, suit, "jumpsuit", silent: true, force: true));
            entMan.System<SharedDoorSystem>().StartOpening(door);
        });

        JsonObject? person = null;
        string? lastPlayers = null;
        Assert.That(await RunUntil(pair, () =>
        {
            var players = fake.Take("players");
            if (players != null)
                lastPlayers = players.ToJsonString();
            if (players?["list"] is JsonArray list && list.Count > 0
                && list[0]!["layers"] is JsonArray { Count: > 0 })
                person = (JsonObject) list[0]!;
            return person != null;
        }), $"the person should cross with their layers; last sent: {lastPlayers}");

        JsonArray? Find(JsonObject scene, int x, int y) =>
            ((JsonArray) scene["builds"]!).OfType<JsonArray>().SingleOrDefault(b => (int) b[0]! == x && (int) b[1]! == y);

        JsonObject? scene = null;
        string? lastDoor = null;
        Assert.That(await RunUntil(pair, () =>
        {
            if (fake.Take("scene") is not { } got)
                return false;
            lastDoor = Find(got, -4, 2)?.ToJsonString();
            if (Find(got, -4, 2) is { } d && (string) ((JsonArray) ((JsonArray) d[5]!)[0]!)[1]! == "open")
                scene = got;
            return scene != null;
        }, 20f), $"the door should cross the rift open once it has opened; last sent: {lastDoor}");

        // The west wall has a wall to its east: its NE and SE corners join (IconSmoothSystem's CornerFill values).
        var wall = (JsonArray) Find(scene!, -3, 0)![5]!;
        var corners = wall.OfType<JsonArray>().Select(l => ((string) l[1]!, (int) l[2]!)).ToList();
        Assert.That(corners, Is.EquivalentTo(new[] { ("solid1", 0), ("solid4", 2), ("solid0", 1), ("solid0", 3) }),
            "four corner layers: SE (south), NE (east), NW (north), SW (west)");
        Assert.That((string) ((JsonArray) wall[0]!)[0]!, Is.EqualTo("ss14:rsi:_NF/Structures/Walls/solid.rsi"));

        // An unpowered, unwelded airlock with its panel shut shows only its base layer.
        var doorLayers = ((JsonArray) Find(scene!, -4, 2)![5]!).OfType<JsonArray>().ToList();
        Assert.That(doorLayers.Select(l => (string) l[1]!), Is.EqualTo(new[] { "open" }));

        var layers = ((JsonArray) person!["layers"]!).OfType<JsonArray>().ToList();
        var skin = "";
        await server.WaitPost(() => skin = entMan.GetComponent<HumanoidAppearanceComponent>(human).SkinColor.ToHex());
        var chest = layers.FindIndex(l => ((string) l[0]!).EndsWith("Mobs/Species/Human/parts.rsi") && ((string) l[1]!).StartsWith("torso"));
        var suitLayer = layers.FindIndex(l => (string) l[1]! == "equipped-INNERCLOTHING");
        Assert.That(chest, Is.GreaterThanOrEqualTo(0), "the body is drawn from the species' parts");
        Assert.That((string?) layers[chest][3], Is.EqualTo(skin), "body parts carry the skin colour");
        Assert.That(suitLayer, Is.GreaterThan(chest), "clothes go on top of the body");
        Assert.That((string?) layers[suitLayer][3], Is.EqualTo("#B3B3B3FF"), "the jumpsuit keeps its YAML colour");

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// A Mindustry block made of several regions (base, rotating part, top, team colour) keeps all of them.
    /// </summary>
    [Test]
    public async Task MindustryBlockKeepsAllItsLayers()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();
        var (grid, _) = await MakeFloor(pair);

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        await server.WaitPost(() => entMan.SpawnEntity("MindustryRift", At(grid, 0, 0)));

        fake.Send(new JsonObject
        {
            ["type"] = "scene", ["w"] = 10, ["h"] = 8, ["floors"] = new JsonArray(),
            ["builds"] = new JsonArray(new JsonArray(3, 1, "block", 0, 2, new JsonArray(
                new JsonArray("md:block:mechanical-drill", "mechanical-drill.png"),
                new JsonArray("md:block:mechanical-drill", "mechanical-drill-rotator.png"),
                new JsonArray("md:block:mechanical-drill", "mechanical-drill-top.png"),
                new JsonArray("md:region:block-2", "block-2.png")))),
        });

        Assert.That(await RunUntil(pair, () => bridge.Proxies.ContainsKey(new Vector2i(3, 1))));
        await server.WaitAssertion(() =>
        {
            var comp = entMan.GetComponent<MindustryRiftProxyComponent>(bridge.Proxies[new Vector2i(3, 1)]);
            Assert.That(comp.LayerFiles, Is.EqualTo(new[] { "mechanical-drill.png", "mechanical-drill-rotator.png", "mechanical-drill-top.png", "block-2.png" }));
            Assert.That(comp.LayerKeys.Last(), Is.EqualTo("md:region:block-2"));
            Assert.That(comp.File, Is.EqualTo("mechanical-drill.png"));
        });

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// Lays more floor west of the small test floor (each new tile touching one already laid).
    /// </summary>
    private static void WiderFloor(IEntityManager entMan, EntityUid grid)
    {
        var maps = entMan.System<SharedMapSystem>();
        var gridComp = entMan.GetComponent<MapGridComponent>(grid);
        var floor = maps.GetTileRef(grid, gridComp, new Vector2i(0, 0)).Tile;
        for (var x = 0; x >= -5; x--)
            for (var y = -3; y <= 3; y++)
                maps.SetTile(grid, gridComp, new Vector2i(x, y), floor);
    }

    private static IEnumerable<EntityUid> Held(IEntityManager entMan, EntityUid user) =>
        entMan.System<SharedHandsSystem>().EnumerateHeld(user);

    /// <summary>
    /// An SS14 player takes from and puts into Mindustry buildings in the rift: copper off a conveyor and back, and a
    /// paper, which has no Mindustry item, as a parcel that comes back as the same paper.
    /// </summary>
    [Test]
    public async Task Ss14PlayerTakesAndPutsAtMindustryBuildings()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();
        var (grid, _) = await MakeFloor(pair);

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));

        EntityUid human = default, paper = default;
        await server.WaitPost(() =>
        {
            WiderFloor(entMan, grid);
            entMan.SpawnEntity("MindustryRift", At(grid, 0, 0));
            human = entMan.SpawnEntity("MobHuman", At(grid, 1, 1));
            entMan.System<SharedGodmodeSystem>().EnableGodmode(human);
            paper = entMan.SpawnEntity("Paper", At(grid, 1, 1));
        });

        fake.Send(new JsonObject
        {
            ["type"] = "scene", ["w"] = 10, ["h"] = 8, ["floors"] = new JsonArray(),
            ["builds"] = new JsonArray(
                new JsonArray(2, 0, "conveyor", 0, 1, new JsonArray(new JsonArray("md:block:conveyor", "conveyor-0-0.png"))),
                new JsonArray(-3, 2, "block", 0, 2, new JsonArray(new JsonArray("md:block:container", "container.png")))),
        });
        Assert.That(await RunUntil(pair, () => bridge.Proxies.ContainsKey(new Vector2i(2, 0)) && bridge.Proxies.ContainsKey(new Vector2i(-2, 3))));

        // Empty hand on the conveyor: Mindustry gives one copper.
        await server.WaitPost(() => entMan.EventBus.RaiseLocalEvent(bridge.Proxies[new Vector2i(2, 0)], new InteractHandEvent(human, bridge.Proxies[new Vector2i(2, 0)])));
        var take = await RunUntilReceived(pair, fake, "take");
        Assert.That(((int) take!["x"]!, (int) take["y"]!), Is.EqualTo((2, 0)));
        fake.Send(new JsonObject { ["type"] = "taken", ["id"] = take["id"]!.DeepClone(), ["item"] = "copper", ["amount"] = 1 });

        EntityUid copper = default;
        Assert.That(await RunUntil(pair, () =>
        {
            copper = Held(entMan, human).FirstOrDefault(h => entMan.TryGetComponent<StackComponent>(h, out var st) && st.StackTypeId == "MindustryCopper");
            return copper != default;
        }), "the copper should end up in the player's hand");

        // Putting it on a part of the 2x2 container addresses the container's own tile.
        var part = new Vector2i(-2, 3);
        await server.WaitPost(() => entMan.EventBus.RaiseLocalEvent(bridge.Proxies[part],
            new InteractUsingEvent(human, copper, bridge.Proxies[part], entMan.GetComponent<TransformComponent>(bridge.Proxies[part]).Coordinates)));
        var put = await RunUntilReceived(pair, fake, "put");
        Assert.That(((string) put!["item"]!, (int) put["amount"]!, (int) put["x"]!, (int) put["y"]!), Is.EqualTo(("copper", 1, -3, 2)));
        fake.Send(new JsonObject { ["type"] = "put-result", ["id"] = put["id"]!.DeepClone(), ["accepted"] = 1, ["slot"] = -1 });
        Assert.That(await RunUntil(pair, () => entMan.Deleted(copper) || entMan.IsQueuedForDeletion(copper)), "the copper went into Mindustry");

        // A paper has no Mindustry item: it goes as a parcel that looks like a paper.
        await server.WaitPost(() =>
        {
            Assert.That(entMan.System<SharedHandsSystem>().TryPickupAnyHand(human, paper, checkActionBlocker: false));
            entMan.EventBus.RaiseLocalEvent(bridge.Proxies[new Vector2i(2, 0)],
                new InteractUsingEvent(human, paper, bridge.Proxies[new Vector2i(2, 0)], entMan.GetComponent<TransformComponent>(human).Coordinates));
        });
        put = await RunUntilReceived(pair, fake, "put");
        Assert.That((string) put!["item"]!, Is.EqualTo("ss14-parcel"));
        Assert.That(((JsonArray) put["layers"]!).Count, Is.GreaterThan(0), "the parcel carries the paper's sprite");
        Assert.That(Held(entMan, human), Is.Empty, "the paper is held aside until Mindustry answers");
        fake.Send(new JsonObject { ["type"] = "put-result", ["id"] = put["id"]!.DeepClone(), ["accepted"] = 1, ["slot"] = 5 });
        Assert.That(await RunUntil(pair, () => bridge.Parcels.TryGetValue(5, out var p) && p == paper));

        // Taking the parcel back gives the same paper.
        await server.WaitPost(() => entMan.EventBus.RaiseLocalEvent(bridge.Proxies[new Vector2i(2, 0)], new InteractHandEvent(human, bridge.Proxies[new Vector2i(2, 0)])));
        take = await RunUntilReceived(pair, fake, "take");
        fake.Send(new JsonObject { ["type"] = "taken", ["id"] = take!["id"]!.DeepClone(), ["item"] = MindustryBridgeSystem.ParcelPrefix + 5, ["amount"] = 1 });
        Assert.That(await RunUntil(pair, () => Held(entMan, human).Contains(paper)), "the paper comes out of its parcel");
        Assert.That(bridge.Parcels, Is.Empty);

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// A Mindustry drone picks up SS14 things lying in the rift: part of a copper stack as Mindustry copper, and a
    /// crowbar as a parcel; what the drone can't hold goes back where it lay.
    /// </summary>
    [Test]
    public async Task MindustryDronePicksUpSs14Things()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();
        var (grid, _) = await MakeFloor(pair);

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));

        EntityUid crowbar = default, copper = default;
        await server.WaitPost(() =>
        {
            WiderFloor(entMan, grid);
            entMan.SpawnEntity("MindustryRift", At(grid, 0, 0));
            crowbar = entMan.SpawnEntity("Crowbar", At(grid, -2, 1));
            copper = entMan.SpawnEntity("MindustryCopper1", At(grid, -3, -1));
            entMan.System<SharedStackSystem>().SetCount(copper, 10);
        });

        string? crowbarId = null, copperId = null;
        Assert.That(await RunUntil(pair, () =>
        {
            if (fake.Take("scene")?["loose"] is JsonArray loose)
            {
                foreach (var e in loose.OfType<JsonArray>())
                {
                    if (((float) e[1]!, (float) e[2]!) == (-2f, 1f))
                        crowbarId = (string) e[0]!;
                    if (((float) e[1]!, (float) e[2]!) == (-3f, -1f))
                        copperId = (string) e[0]!;
                }
            }
            return crowbarId != null && copperId != null;
        }), "loose things in the rift go to Mindustry with their position");

        fake.Send(new JsonObject { ["type"] = "pick", ["id"] = 1, ["entity"] = crowbarId, ["space"] = 10, ["slot"] = 3, ["holding"] = "" });
        var picked = await RunUntilReceived(pair, fake, "picked");
        Assert.That(((string) picked!["item"]!, (int) picked["amount"]!), Is.EqualTo((MindustryBridgeSystem.ParcelPrefix + 3, 1)));
        Assert.That(((JsonArray) picked["layers"]!).Count, Is.GreaterThan(0));
        Assert.That(bridge.Parcels[3], Is.EqualTo(crowbar));

        // A drone already carrying copper may take more copper, up to its space.
        fake.Send(new JsonObject { ["type"] = "pick", ["id"] = 2, ["entity"] = copperId, ["space"] = 4, ["slot"] = 4, ["holding"] = "copper" });
        picked = await RunUntilReceived(pair, fake, "picked");
        Assert.That(((string) picked!["item"]!, (int) picked["amount"]!), Is.EqualTo(("copper", 4)));
        await server.WaitAssertion(() => Assert.That(entMan.GetComponent<StackComponent>(copper).Count, Is.EqualTo(6)));

        // A drone carrying lead can't take copper.
        fake.Send(new JsonObject { ["type"] = "pick", ["id"] = 3, ["entity"] = copperId, ["space"] = 4, ["slot"] = 4, ["holding"] = "lead" });
        picked = await RunUntilReceived(pair, fake, "picked");
        Assert.That((int) picked!["amount"]!, Is.EqualTo(0));

        // What didn't fit after all comes back where it lay.
        fake.Send(new JsonObject { ["type"] = "pick-refund", ["id"] = 1, ["item"] = MindustryBridgeSystem.ParcelPrefix + 3, ["amount"] = 1 });
        Assert.That(await RunUntil(pair, () => !bridge.Parcels.ContainsKey(3)));
        await server.WaitAssertion(() =>
        {
            var xform = entMan.GetComponent<TransformComponent>(crowbar);
            Assert.That(xform.ParentUid, Is.EqualTo(grid));
            Assert.That(xform.LocalPosition.X, Is.EqualTo(-1.5f).Within(0.01f));
        });

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// A Mindustry player taking down the stand-in of an SS14 wall destroys the wall; moving the rift clears the
    /// Mindustry proxies where they stood.
    /// </summary>
    [Test]
    public async Task BreakingStandInDestroysSs14StructureAndMovingRiftClearsProxies()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();
        var (grid, _) = await MakeFloor(pair);

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));

        EntityUid wall = default, rift = default;
        await server.WaitPost(() =>
        {
            WiderFloor(entMan, grid);
            rift = entMan.SpawnEntity("MindustryRift", At(grid, 0, 0));
            wall = entMan.SpawnEntity("WallSolid", At(grid, -2, 1));
        });

        fake.Send(new JsonObject { ["type"] = "break", ["x"] = -2, ["y"] = 1 });
        Assert.That(await RunUntil(pair, () => entMan.Deleted(wall) || entMan.IsQueuedForDeletion(wall)),
            "the SS14 wall is destroyed when its stand-in is broken in Mindustry");

        var scene = new JsonObject
        {
            ["type"] = "scene", ["w"] = 10, ["h"] = 8, ["floors"] = new JsonArray(),
            ["builds"] = new JsonArray(new JsonArray(1, -1, "block", 0, 1, new JsonArray(new JsonArray("md:block:router", "router.png")))),
        };
        fake.Send(scene);
        Assert.That(await RunUntil(pair, () => bridge.Proxies.ContainsKey(new Vector2i(1, -1))));
        var oldProxy = bridge.Proxies[new Vector2i(1, -1)];

        // Move the rift two tiles west: the old proxy goes, a new one stands two tiles west of it.
        await server.WaitPost(() =>
        {
            var xform = entMan.System<SharedTransformSystem>();
            xform.Unanchor(rift);
            xform.SetCoordinates(rift, At(grid, -2, 0));
            xform.AnchorEntity(rift);
        });
        fake.Send(scene);
        Assert.That(await RunUntil(pair, () => (entMan.Deleted(oldProxy) || entMan.IsQueuedForDeletion(oldProxy))
                                              && bridge.Proxies.ContainsKey(new Vector2i(1, -1))
                                              && bridge.Proxies[new Vector2i(1, -1)] != oldProxy),
            "proxies follow the rift and none are left behind");
        await server.WaitAssertion(() =>
        {
            var pos = entMan.GetComponent<TransformComponent>(bridge.Proxies[new Vector2i(1, -1)]).LocalPosition;
            Assert.That(pos.X, Is.EqualTo(-0.5f).Within(0.01f));
        });

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// Shots cross the rift: a Mindustry bullet on the stand-in of an SS14 wall damages the wall with the matching
    /// SS14 damage type; SS14 damage on the stand-in of a Mindustry building goes to Mindustry, weighted, and the
    /// stand-in itself stays whole.
    /// </summary>
    [Test]
    public async Task ShotsDamageStructuresAcrossTheRift()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();
        var (grid, _) = await MakeFloor(pair);

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));

        EntityUid wall = default;
        await server.WaitPost(() =>
        {
            WiderFloor(entMan, grid);
            entMan.SpawnEntity("MindustryRift", At(grid, 0, 0));
            wall = entMan.SpawnEntity("WallSolid", At(grid, -2, 1));
        });

        // Mindustry: a duo bullet (pierce) and a splash hit (blast) on the SS14 wall's stand-in. The wall takes 10 off
        // each damage type before anything else, so the blast must be big enough to leave something of both halves.
        fake.Send(new JsonObject
        {
            ["type"] = "damage",
            ["hits"] = new JsonArray(new JsonArray(-2, 1, "pierce", 30f), new JsonArray(-2, 1, "blast", 60f)),
        });
        Assert.That(await RunUntil(pair, () =>
            entMan.GetComponent<DamageableComponent>(wall).Damage.GetTotal() > FixedPoint2.Zero));
        await server.WaitAssertion(() =>
        {
            var dict = entMan.GetComponent<DamageableComponent>(wall).Damage.DamageDict;
            // The wall's own resistances apply, as to any SS14 shot.
            Assert.That(dict.GetValueOrDefault("Piercing").Float(), Is.GreaterThan(0f));
            Assert.That(dict.GetValueOrDefault("Blunt").Float(), Is.GreaterThan(0f));
            Assert.That(dict.GetValueOrDefault("Structural").Float(), Is.GreaterThan(0f));
        });

        // SS14: damage on the stand-in of a Mindustry 2x2 building, through one of its part tiles.
        fake.Send(new JsonObject
        {
            ["type"] = "scene", ["w"] = 10, ["h"] = 8, ["floors"] = new JsonArray(),
            ["builds"] = new JsonArray(new JsonArray(3, 1, "block", 0, 2, new JsonArray(new JsonArray("md:block:kiln", "kiln.png")))),
        });
        Assert.That(await RunUntil(pair, () => bridge.Proxies.ContainsKey(new Vector2i(4, 2))));
        while (fake.Take("damage") != null) { }

        EntityUid part = default;
        await server.WaitPost(() =>
        {
            part = bridge.Proxies[new Vector2i(4, 2)];
            var damage = new DamageSpecifier();
            damage.DamageDict["Blunt"] = FixedPoint2.New(15);
            damage.DamageDict["Structural"] = FixedPoint2.New(10);
            entMan.System<DamageableSystem>().TryChangeDamage(part, damage);
        });

        var sent = await RunUntilReceived(pair, fake, "damage");
        var hit = (JsonArray) ((JsonArray) sent!["hits"]!)[0]!;
        Assert.That(((int) hit[0]!, (int) hit[1]!), Is.EqualTo((3, 1)), "the hit goes to the building's own tile");
        Assert.That((float) hit[2]!, Is.EqualTo(35f).Within(0.01f), "blunt counts once, structural twice");
        await server.WaitAssertion(() =>
            Assert.That(entMan.GetComponent<DamageableComponent>(part).Damage.GetTotal(), Is.EqualTo(FixedPoint2.Zero),
                "the stand-in itself doesn't wear down"));

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// The SS14 planet becomes the Mindustry map: a square of it with floors, rock (with its edges) and trees, read
    /// from the biome where nothing is spawned yet; a tree the drone breaks goes from the planet, and what SS14
    /// players build there comes over as a change.
    /// </summary>
    [Test]
    public async Task PlanetBecomesTheMindustryMap()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 48));
        EntityUid planet = default;
        await server.WaitPost(() => planet = server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));

        var full = await RunUntilReceived(pair, fake, "planet", 30f);
        Assert.That(full, Is.Not.Null, "SS14 should send its planet");
        Assert.That(((int) full!["w"]!, (int) full["h"]!), Is.EqualTo((48, 48)));
        var floors = (JsonArray) full["floors"]!;
        Assert.That(floors.Count, Is.EqualTo(48 * 48));
        Assert.That(floors.All(f => (int) f! >= 0), "every tile has an SS14 floor");
        var floorKeys = ((JsonArray) full["floorKeys"]!).OfType<JsonArray>().Select(k => (string) k[0]!).ToList();
        Assert.That(floorKeys.Any(k => k.Contains("grass", StringComparison.OrdinalIgnoreCase)), "grassland floors");

        var looks = ((JsonArray) full["looks"]!).OfType<JsonArray>().ToList();
        var cells = ((JsonArray) full["cells"]!).OfType<JsonArray>().ToList();
        var rocks = cells.Where(c => (string) c[2]! == "rock").ToList();
        var trees = cells.Where(c => (string) c[2]! == "tree").ToList();
        Assert.That(rocks, Is.Not.Empty, "the biome's rock comes over, not spawned yet");
        Assert.That(trees, Is.Not.Empty, "and its trees");
        Assert.That(cells.All(c => (int) c[3]! >= 0 && (int) c[3]! < looks.Count), "everything has its SS14 look");
        // A rock next to open ground shows an edge layer drawn on the neighbouring tile.
        Assert.That(rocks.Any(r => looks[(int) r[3]!].OfType<JsonArray>().Any(l => l.Count > 4)), "rock edges come with their offset");

        // The drone breaks a tree: it is gone from the planet.
        var tree = trees[0];
        int tx = (int) tree[0]!, ty = (int) tree[1]!;
        fake.Send(new JsonObject { ["type"] = "planet-break", ["x"] = tx, ["y"] = ty });
        JsonObject? diff = null;
        Assert.That(await RunUntil(pair, () =>
        {
            if (fake.Take("planet-diff") is { } d && ((JsonArray) d["cells"]!).OfType<JsonArray>()
                    .Any(c => (int) c[0]! == tx && (int) c[1]! == ty && (string) c[2]! == ""))
                diff = d;
            return diff != null;
        }), "the broken tree should be gone from the planet");

        // An SS14 player builds a wall on open ground: it comes over as a Sharded building enemies may shoot.
        var link = bridge.PlanetLink!.Value;
        var open = Enumerable.Range(0, 48 * 48).Select(i => (X: i % 48, Y: i / 48))
            .First(p => p.X > 2 && p.Y > 2 && !cells.Any(c => (int) c[0]! == p.X && (int) c[1]! == p.Y)
                        && Math.Abs(p.X - tx) + Math.Abs(p.Y - ty) > 3);
        EntityUid wall = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            var at = link.Origin + new Vector2i(open.X, open.Y);
            maps.SetTile(planet, grid, at, new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId));
            wall = entMan.SpawnEntity("WallSolid", maps.GridTileToLocal(planet, grid, at));
        });
        Assert.That(await RunUntil(pair, () =>
            fake.Take("planet-diff") is { } d && ((JsonArray) d["cells"]!).OfType<JsonArray>()
                .Any(c => (int) c[0]! == open.X && (int) c[1]! == open.Y && (string) c[2]! == "building")), "a new SS14 wall goes over as a building");

        // Enemy fire on it in Mindustry damages the wall here, through its armour.
        fake.Send(new JsonObject
        {
            ["type"] = "planet-damage",
            ["hits"] = new JsonArray(new JsonArray(open.X, open.Y, "pierce", 40f)),
        });
        Assert.That(await RunUntil(pair, () =>
            entMan.GetComponent<DamageableComponent>(wall).Damage.DamageDict.GetValueOrDefault("Piercing") > FixedPoint2.Zero),
            "the shot should damage the SS14 wall");

        // The drone builds over the wall: it goes without leaving a girder.
        fake.Send(new JsonObject { ["type"] = "planet-break", ["x"] = open.X, ["y"] = open.Y, ["replace"] = true });
        Assert.That(await RunUntil(pair, () => entMan.Deleted(wall)), "a Mindustry building takes the wall's place");
        await server.WaitAssertion(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            var anchored = maps.GetAnchoredEntities(planet, grid, link.Origin + new Vector2i(open.X, open.Y)).ToList();
            Assert.That(anchored, Is.Empty, "no girder is left when a wall is built over");
        });

        // A Mindustry 2x2 building on the planet stands in SS14 as solid stand-ins on all its tiles.
        fake.Send(new JsonObject
        {
            ["type"] = "planet-builds",
            ["builds"] = new JsonArray(new JsonArray(open.X, open.Y, "block", 0, 2, new JsonArray(new JsonArray("md:block:kiln", "kiln.png")))),
        });
        Assert.That(await RunUntil(pair, () => bridge.PlanetProxies.Count == 4), "the kiln covers four tiles");
        await server.WaitAssertion(() =>
        {
            foreach (var proxy in bridge.PlanetProxies.Values)
            {
                Assert.That(entMan.GetComponent<TransformComponent>(proxy).Anchored, "stand-ins are anchored");
                Assert.That(entMan.GetComponent<Robust.Shared.Physics.Components.PhysicsComponent>(proxy).Hard, "and solid, so nothing is built over them");
            }
        });

        // Taken down in Mindustry: gone here.
        fake.Send(new JsonObject { ["type"] = "planet-builds", ["builds"] = new JsonArray() });
        Assert.That(await RunUntil(pair, () => bridge.PlanetProxies.Count == 0));

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// Things in hands on the planet as in the rift: SS14 things lying on the planet go to Mindustry
    /// (<c>planet-loose</c>), a drone picks one up (<c>pick</c> with <c>where: planet</c>), and an SS14 player puts
    /// into and takes from a Mindustry building standing on the planet (<c>space: planet</c>, its tile in the square).
    /// </summary>
    [Test]
    public async Task PlanetThingsCrossByHand()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        EntityUid planet = default;
        await server.WaitPost(() => planet = server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        var full = await RunUntilReceived(pair, fake, "planet", 30f);
        Assert.That(full, Is.Not.Null);
        var cells = ((JsonArray) full!["cells"]!).OfType<JsonArray>().ToList();
        var link = bridge.PlanetLink!.Value;
        bool Clear((int X, int Y) p) => !cells.Any(c => Math.Abs((int) c[0]! - p.X) <= 1 && Math.Abs((int) c[1]! - p.Y) <= 1);
        var spots = Enumerable.Range(0, 32 * 32).Select(i => (X: i % 32, Y: i / 32))
            .Where(p => p.X > 2 && p.Y > 2 && p.X < 29 && p.Y < 29 && Clear(p)).ToList();
        var lie = spots[0];
        var stand = spots.First(p => Math.Abs(p.X - lie.X) + Math.Abs(p.Y - lie.Y) >= 4);

        EntityUid paper = default, human = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            var steel = new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId);
            foreach (var p in new[] { lie, stand, (stand.X + 1, stand.Y) })
                maps.SetTile(planet, grid, link.Origin + new Vector2i(p.Item1, p.Item2), steel);
            paper = entMan.SpawnEntity("Paper", maps.GridTileToLocal(planet, grid, link.Origin + new Vector2i(lie.X, lie.Y)));
            human = entMan.SpawnEntity("MobHuman", maps.GridTileToLocal(planet, grid, link.Origin + new Vector2i(stand.X + 1, stand.Y)));
            entMan.System<SharedGodmodeSystem>().EnableGodmode(human);
        });

        // The paper lying there goes over where it lies, with its sprite.
        var id = entMan.GetNetEntity(paper).Id.ToString();
        JsonArray? listed = null;
        Assert.That(await RunUntil(pair, () =>
        {
            if (fake.Take("planet-loose") is { } m)
                listed = ((JsonArray) m["items"]!).OfType<JsonArray>().FirstOrDefault(i => (string) i[0]! == id) ?? listed;
            return listed != null;
        }, 20f), "the paper on the planet should be listed for Mindustry");
        Assert.That((float) listed![1]!, Is.EqualTo(lie.X).Within(0.6f));
        Assert.That((float) listed[2]!, Is.EqualTo(lie.Y).Within(0.6f));
        Assert.That(((JsonArray) listed[3]!).Count, Is.GreaterThan(0));

        // A drone picks it up: it goes into the parcel slot offered.
        fake.Send(new JsonObject
        {
            ["type"] = "pick", ["id"] = 77, ["entity"] = id, ["space"] = 10, ["slot"] = 3, ["holding"] = "", ["where"] = "planet",
        });
        var picked = await RunUntilReceived(pair, fake, "picked");
        Assert.That(((string) picked!["item"]!, (int) picked["amount"]!), Is.EqualTo((MindustryBridgeSystem.ParcelPrefix + 3, 1)));
        Assert.That(bridge.Parcels.TryGetValue(3, out var held) && held == paper, "the paper waits for its parcel");

        // The drone drops it again: the paper itself lands back on the ground where the drone is.
        Assert.That(((JsonArray) full["items"]!).Select(i => (string) i!).ToList(), Does.Contain("copper"), "SS14 says which items can land");
        fake.Send(new JsonObject { ["type"] = "planet-drop", ["drops"] = new JsonArray(new JsonArray((float) stand.X, (float) stand.Y, MindustryBridgeSystem.ParcelPrefix + 3, 1)) });
        Assert.That(await RunUntil(pair, () => !bridge.Parcels.ContainsKey(3)), "the paper left its parcel");
        await server.WaitAssertion(() =>
        {
            var pos = server.System<SharedTransformSystem>().GetWorldPosition(paper) - (Vector2) link.Origin;
            Assert.That(pos.X, Is.EqualTo(stand.X + 0.5f).Within(0.6f));
            Assert.That(pos.Y, Is.EqualTo(stand.Y + 0.5f).Within(0.6f));
        });

        // A belt runs copper out onto the ground: copper stacks lie there in SS14.
        fake.Send(new JsonObject { ["type"] = "planet-drop", ["drops"] = new JsonArray(new JsonArray((float) lie.X, (float) lie.Y, "copper", 5)) });
        Assert.That(await RunUntil(pair, () =>
        {
            var total = 0;
            var q = entMan.EntityQueryEnumerator<StackComponent, TransformComponent>();
            while (q.MoveNext(out _, out var st, out var xf))
            {
                if (st.StackTypeId == "MindustryCopper" && xf.MapUid == planet)
                    total += st.Count;
            }
            return total == 5;
        }), "five copper should lie on the planet");

        // Picked up again for the rest.
        fake.Send(new JsonObject
        {
            ["type"] = "pick", ["id"] = 78, ["entity"] = id, ["space"] = 10, ["slot"] = 3, ["holding"] = "", ["where"] = "planet",
        });
        Assert.That(await RunUntilReceived(pair, fake, "picked"), Is.Not.Null);
        Assert.That(await RunUntil(pair, () => bridge.Parcels.ContainsKey(3)));

        // A Mindustry container on the planet: the SS14 player takes the parcel back out of it, then puts it in again.
        fake.Send(new JsonObject
        {
            ["type"] = "planet-builds",
            ["builds"] = new JsonArray(new JsonArray(stand.X, stand.Y, "block", 0, 1, new JsonArray(new JsonArray("md:block:container", "container.png")))),
        });
        var at = link.Origin + new Vector2i(stand.X, stand.Y);
        Assert.That(await RunUntil(pair, () => bridge.PlanetProxies.ContainsKey(at)));
        await server.WaitPost(() => entMan.EventBus.RaiseLocalEvent(bridge.PlanetProxies[at], new InteractHandEvent(human, bridge.PlanetProxies[at])));
        var take = await RunUntilReceived(pair, fake, "take");
        Assert.That(((string) take!["space"]!, (int) take["x"]!, (int) take["y"]!), Is.EqualTo(("planet", stand.X, stand.Y)));
        fake.Send(new JsonObject { ["type"] = "taken", ["id"] = take["id"]!.DeepClone(), ["item"] = MindustryBridgeSystem.ParcelPrefix + 3, ["amount"] = 1 });
        Assert.That(await RunUntil(pair, () => Held(entMan, human).Contains(paper)), "the paper comes out into the hand");

        await server.WaitPost(() => entMan.EventBus.RaiseLocalEvent(bridge.PlanetProxies[at],
            new InteractUsingEvent(human, paper, bridge.PlanetProxies[at], entMan.GetComponent<TransformComponent>(human).Coordinates)));
        var put = await RunUntilReceived(pair, fake, "put");
        Assert.That(((string) put!["space"]!, (string) put["item"]!, (int) put["x"]!), Is.EqualTo(("planet", "ss14-parcel", stand.X)));
        fake.Send(new JsonObject { ["type"] = "put-result", ["id"] = put["id"]!.DeepClone(), ["accepted"] = 1, ["slot"] = 9 });
        Assert.That(await RunUntil(pair, () => bridge.Parcels.TryGetValue(9, out var p) && p == paper), "the paper waits in parcel 9");

        // Mindustry loses its parcels (its world was loaded anew): the paper comes back out by the outpost.
        fake.Send(new JsonObject { ["type"] = "parcels-reset" });
        Assert.That(await RunUntil(pair, () => bridge.Parcels.Count == 0 && entMan.GetComponent<TransformComponent>(paper).MapUid == planet),
            "the paper should come back to the planet, not vanish");
        await server.WaitAssertion(() =>
        {
            var pos = server.System<SharedTransformSystem>().GetWorldPosition(paper) - (Vector2) link.Origin;
            Assert.That(pos.X, Is.EqualTo(16.5f).Within(1f));
            Assert.That(pos.Y, Is.EqualTo(16.5f).Within(1f));
        });

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// A running SS14 conveyor facing a Mindustry building on the planet hands it what reaches its front: copper goes
    /// in as copper; what the building refuses stays on the belt, and the building isn't asked again at once.
    /// </summary>
    [Test]
    public async Task PlanetBeltsFeedMindustry()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        EntityUid planet = default;
        await server.WaitPost(() => planet = server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        var full = await RunUntilReceived(pair, fake, "planet", 30f);
        Assert.That(full, Is.Not.Null);
        var cells = ((JsonArray) full!["cells"]!).OfType<JsonArray>().ToList();
        var link = bridge.PlanetLink!.Value;
        var spot = await FreeSpot(pair, link, cells, 2, 2);

        EntityUid belt = default;
        Vector2i front = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            var steel = new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId);
            for (var dx = -1; dx <= 1; dx++)
                for (var dy = -1; dy <= 1; dy++)
                    maps.SetTile(planet, grid, link.Origin + new Vector2i(spot.X + dx, spot.Y + dy), steel);
            belt = entMan.SpawnEntity("ConveyorBelt", maps.GridTileToLocal(planet, grid, link.Origin + new Vector2i(spot.X, spot.Y)));
            var conveyor = entMan.GetComponent<Content.Shared.Conveyor.ConveyorComponent>(belt);
            conveyor.State = Content.Shared.Conveyor.ConveyorState.Forward;
            conveyor.Powered = true;
            var xforms = entMan.System<SharedTransformSystem>();
            var (pos, rot) = xforms.GetWorldPositionRotation(belt);
            var ahead = pos + (rot + conveyor.Angle).ToWorldVec();
            front = new Vector2i((int) MathF.Floor(ahead.X), (int) MathF.Floor(ahead.Y)) - link.Origin;
        });

        fake.Send(new JsonObject
        {
            ["type"] = "planet-builds",
            ["builds"] = new JsonArray(new JsonArray(front.X, front.Y, "block", 0, 1, new JsonArray(new JsonArray("md:block:container", "container.png")))),
        });
        Assert.That(await RunUntil(pair, () => bridge.PlanetProxies.ContainsKey(link.Origin + front)));

        // Copper on the belt reaches its front and goes in.
        EntityUid copper = default;
        await server.WaitPost(() => copper = entMan.SpawnEntity("MindustryCopper1", entMan.GetComponent<TransformComponent>(belt).Coordinates));
        var put = await RunUntilReceived(pair, fake, "put", 20f);
        Assert.That(put, Is.Not.Null, "the belt should hand the copper to the Mindustry building");
        Assert.That(((string) put!["space"]!, (int) put["x"]!, (int) put["y"]!, (string) put["item"]!, (int) put["amount"]!),
            Is.EqualTo(("planet", front.X, front.Y, "copper", 1)));
        fake.Send(new JsonObject { ["type"] = "put-result", ["id"] = put["id"]!.DeepClone(), ["accepted"] = 1, ["slot"] = -1 });
        Assert.That(await RunUntil(pair, () => entMan.Deleted(copper) || entMan.IsQueuedForDeletion(copper)), "the copper went into Mindustry");

        // An SS14 glass sheet goes in as Mindustry's metaglass.
        EntityUid glass = default;
        await server.WaitPost(() => glass = entMan.SpawnEntity("SheetGlass1", entMan.GetComponent<TransformComponent>(belt).Coordinates));
        put = await RunUntilReceived(pair, fake, "put", 20f);
        Assert.That(((string) put!["item"]!, (int) put["amount"]!), Is.EqualTo(("metaglass", 1)));
        fake.Send(new JsonObject { ["type"] = "put-result", ["id"] = put["id"]!.DeepClone(), ["accepted"] = 1, ["slot"] = -1 });
        Assert.That(await RunUntil(pair, () => entMan.Deleted(glass) || entMan.IsQueuedForDeletion(glass)));

        // A crowbar the building won't take: it stays on the belt.
        EntityUid crowbar = default;
        await server.WaitPost(() => crowbar = entMan.SpawnEntity("Crowbar", entMan.GetComponent<TransformComponent>(belt).Coordinates));
        put = await RunUntilReceived(pair, fake, "put", 20f);
        Assert.That((string) put!["item"]!, Is.EqualTo("ss14-parcel"));
        fake.Send(new JsonObject { ["type"] = "put-result", ["id"] = put["id"]!.DeepClone(), ["accepted"] = 0, ["slot"] = -1 });
        Assert.That(await RunUntil(pair, () =>
        {
            var xform = entMan.GetComponent<TransformComponent>(crowbar);
            return xform.MapUid == planet && !server.System<SharedContainerSystem>().IsEntityInContainer(crowbar);
        }), "the refused crowbar is back on the planet");

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// SS14 shots and blows on the stand-in of a Mindustry building on the planet go to the building there
    /// (<c>planet-building-damage</c>, the building's own tile), weighed as across the rift; the stand-in keeps whole.
    /// </summary>
    [Test]
    public async Task PlanetShotsDamageMindustryBuildings()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        await server.WaitPost(() => server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        var full = await RunUntilReceived(pair, fake, "planet", 30f);
        Assert.That(full, Is.Not.Null);
        var cells = ((JsonArray) full!["cells"]!).OfType<JsonArray>().ToList();
        var link = bridge.PlanetLink!.Value;
        var spot = await FreeSpot(pair, link, cells, 2, 2);

        // A 2x2 kiln: its own tile and the one up and to the right of it are covered.
        fake.Send(new JsonObject
        {
            ["type"] = "planet-builds",
            ["builds"] = new JsonArray(new JsonArray(spot.X, spot.Y, "block", 0, 2, new JsonArray(new JsonArray("md:block:kiln", "kiln.png")))),
        });
        var partTile = link.Origin + new Vector2i(spot.X + 1, spot.Y + 1);
        Assert.That(await RunUntil(pair, () => bridge.PlanetProxies.ContainsKey(partTile)));
        while (fake.Take("planet-building-damage") != null) { }

        EntityUid part = default;
        await server.WaitPost(() =>
        {
            part = bridge.PlanetProxies[partTile];
            var damage = new DamageSpecifier();
            damage.DamageDict["Piercing"] = FixedPoint2.New(20);
            damage.DamageDict["Structural"] = FixedPoint2.New(5);
            entMan.System<DamageableSystem>().TryChangeDamage(part, damage);
        });

        var sent = await RunUntilReceived(pair, fake, "planet-building-damage");
        Assert.That(sent, Is.Not.Null, "the hit should go to Mindustry");
        var hit = (JsonArray) ((JsonArray) sent!["hits"]!)[0]!;
        Assert.That(((int) hit[0]!, (int) hit[1]!), Is.EqualTo((spot.X, spot.Y)), "the hit goes to the building's own tile");
        Assert.That((float) hit[2]!, Is.EqualTo(30f).Within(0.01f), "piercing counts once, structural twice");
        Assert.That(fake.Take("damage"), Is.Null, "nothing goes to the rift");
        await server.WaitAssertion(() =>
            Assert.That(entMan.GetComponent<DamageableComponent>(part).Damage.GetTotal(), Is.EqualTo(FixedPoint2.Zero),
                "the stand-in itself doesn't wear down"));

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// Ore on the planet goes to Mindustry: rock holding an ore from the table comes with its item and amount, veins
    /// the biome hasn't laid yet included; a vein Mindustry mines out (<c>planet-ore-spent</c>) turns to plain rock here.
    /// </summary>
    [Test]
    public async Task PlanetOreGoesToMindustry()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 128));
        EntityUid planet = default;
        await server.WaitPost(() => planet = server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        var full = await RunUntilReceived(pair, fake, "planet", 60f);
        Assert.That(full, Is.Not.Null);
        var link = bridge.PlanetLink!.Value;
        var ores = ((JsonArray) full!["cells"]!).OfType<JsonArray>().Where(c => c.Count >= 6).ToList();

        Assert.That(ores, Is.Not.Empty, "the planet's ore veins should go over");
        Assert.That(ores.All(c => (string) c[2]! == "rock"), "ore is in rock");
        Assert.That(ores.Select(c => (string) c[4]!).Distinct(), Is.SubsetOf(new[] { "copper", "sand", "coal", "lead", "titanium", "thorium", "scrap" }));

        // A vein not laid yet (nothing spawned on its tile): it is there all the same.
        JsonArray? unlaid = null;
        await server.WaitAssertion(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            unlaid = ores.FirstOrDefault(c =>
                !maps.GetAnchoredEntities(planet, grid, link.Origin + new Vector2i((int) c[0]!, (int) c[1]!)).Any());
        });
        Assert.That(unlaid, Is.Not.Null, "some vein should be away from the loaded part");

        // A rock of iron ore put down here: copper there.
        var spot = (X: 8, Y: 12);
        var spotTile = link.Origin + new Vector2i(spot.X, spot.Y);
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            entMan.System<Content.Server.Parallax.BiomeSystem>().ReserveTiles(planet,
                new Box2(spotTile, spotTile + Vector2i.One).Enlarged(-0.1f), new List<(Vector2i, Tile)>());
            foreach (var thing in maps.GetAnchoredEntities(planet, grid, spotTile).ToList())
                entMan.DeleteEntity(thing);
            entMan.SpawnEntity("WallRockTin", maps.GridTileToLocal(planet, grid, spotTile));
        });

        JsonArray? CellIn(JsonObject? diff, int x, int y) => diff?["cells"] is JsonArray cells
            ? cells.OfType<JsonArray>().LastOrDefault(c => (int) c[0]! == x && (int) c[1]! == y)
            : null;
        async Task<JsonArray?> NextCell(int x, int y, Func<JsonArray, bool> wanted)
        {
            JsonArray? found = null;
            await RunUntil(pair, () =>
            {
                while (fake.Take("planet-diff") is { } diff)
                {
                    if (CellIn(diff, x, y) is { } cell && wanted(cell))
                        found = cell;
                }

                return found != null;
            }, 10f);
            return found;
        }

        var placed = await NextCell(spot.X, spot.Y, c => c.Count >= 6);
        Assert.That(placed, Is.Not.Null, "the ore rock should go over");
        Assert.That(((string) placed![2]!, (string) placed[4]!, (int) placed[5]!), Is.EqualTo(("rock", "copper", 40)));

        // Mindustry mined it out: plain rock here, and no ore there.
        fake.Send(new JsonObject { ["type"] = "planet-ore-spent", ["x"] = spot.X, ["y"] = spot.Y });
        var spent = await NextCell(spot.X, spot.Y, c => c.Count == 4);
        Assert.That(spent, Is.Not.Null, "the spent vein should go over as plain rock");
        Assert.That((string) spent![2]!, Is.EqualTo("rock"));
        await server.WaitAssertion(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            var protos = maps.GetAnchoredEntities(planet, grid, spotTile)
                .Select(e => entMan.GetComponent<MetaDataComponent>(e).EntityPrototype?.ID).ToList();
            Assert.That(protos, Does.Not.Contain("WallRockTin"));
            Assert.That(protos, Does.Contain("WallRock"));
        });

        // The same for a vein not laid yet: it never comes.
        var (ux, uy) = ((int) unlaid![0]!, (int) unlaid[1]!);
        fake.Send(new JsonObject { ["type"] = "planet-ore-spent", ["x"] = ux, ["y"] = uy });
        Assert.That(await NextCell(ux, uy, c => c.Count == 4 && (string) c[2]! == "rock"), Is.Not.Null,
            "the unlaid vein should be spent too");

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// A power link on the planet goes to Mindustry as a battery of its grid (<c>power</c>), and the bridge evens out the
    /// two charges: SS14 moves energy to the emptier side, no faster than the link allows, and takes back what
    /// Mindustry couldn't use.
    /// </summary>
    [Test]
    public async Task PlanetPowerLinkEvensOutCharge()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        EntityUid planet = default;
        await server.WaitPost(() => planet = server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        var full = await RunUntilReceived(pair, fake, "planet", 30f);
        Assert.That(full, Is.Not.Null);
        var cells = ((JsonArray) full!["cells"]!).OfType<JsonArray>().ToList();
        var link = bridge.PlanetLink!.Value;
        var spot = await FreeSpot(pair, link, cells, 1, 1);

        EntityUid power = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            var steel = new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId);
            maps.SetTile(planet, grid, link.Origin + new Vector2i(spot.X, spot.Y), steel);
            power = entMan.SpawnEntity("MindustryPowerLink", maps.GridTileToLocal(planet, grid, link.Origin + new Vector2i(spot.X, spot.Y)));
            entMan.System<Content.Server.Power.EntitySystems.BatterySystem>().SetCharge(power, 2_000_000f);
        });

        Assert.That(await RunUntil(pair, () =>
        {
            while (fake.Take("planet-diff") is { } diff)
            {
                if (((JsonArray) diff["cells"]!).OfType<JsonArray>().Any(c => (int) c[0]! == spot.X && (int) c[1]! == spot.Y && (string) c[2]! == "power"))
                    return true;
            }
            return false;
        }), "the link should go over as a power cell");

        float Charge() => entMan.GetComponent<Content.Server.Power.Components.BatteryComponent>(power).CurrentCharge;

        // Full here, empty there (4000 units, 2 MJ): energy goes over, no more than the link carries in half a second.
        while (fake.Take("planet-power-move") != null) { }
        fake.Send(new JsonObject { ["type"] = "planet-power", ["links"] = new JsonArray(new JsonArray(spot.X, spot.Y, 0f, 4000f)) });
        var move = await RunUntilReceived(pair, fake, "planet-power-move");
        Assert.That(move, Is.Not.Null);
        var m = (JsonArray) ((JsonArray) move!["moves"]!)[0]!;
        var units = MindustryBridgeSystem.PowerLinkMaxWatts * 0.5f / MindustryBridgeSystem.JoulesPerPowerUnit;
        Assert.That(((int) m[0]!, (int) m[1]!, (float) m[2]!), Is.EqualTo((spot.X, spot.Y, units)));
        float afterMove = 0;
        await server.WaitAssertion(() =>
        {
            afterMove = Charge();
            Assert.That(afterMove, Is.EqualTo(2_000_000f - units * MindustryBridgeSystem.JoulesPerPowerUnit).Within(1f));
        });

        // Mindustry could only take part of it: the rest comes back here.
        fake.Send(new JsonObject { ["type"] = "planet-power-back", ["backs"] = new JsonArray(new JsonArray(spot.X, spot.Y, 50f)) });
        Assert.That(await RunUntil(pair, () => Charge() > afterMove + 1f));
        await server.WaitAssertion(() => Assert.That(Charge(), Is.EqualTo(afterMove + 50f * MindustryBridgeSystem.JoulesPerPowerUnit).Within(1f)));

        // Empty here, full there: it comes this way.
        await server.WaitPost(() => entMan.System<Content.Server.Power.EntitySystems.BatterySystem>().SetCharge(power, 0f));
        fake.Send(new JsonObject { ["type"] = "planet-power", ["links"] = new JsonArray(new JsonArray(spot.X, spot.Y, 4000f, 4000f)) });
        move = await RunUntilReceived(pair, fake, "planet-power-move");
        m = (JsonArray) ((JsonArray) move!["moves"]!)[0]!;
        Assert.That((float) m[2]!, Is.EqualTo(-units));
        await server.WaitAssertion(() =>
            Assert.That(Charge(), Is.EqualTo(units * MindustryBridgeSystem.JoulesPerPowerUnit).Within(1f)));

        // Equally full: nothing moves.
        await server.WaitPost(() => entMan.System<Content.Server.Power.EntitySystems.BatterySystem>().SetCharge(power, 1_000_000f));
        fake.Send(new JsonObject { ["type"] = "planet-power", ["links"] = new JsonArray(new JsonArray(spot.X, spot.Y, 2000f, 4000f)) });
        await pair.RunTicksSync(Ticks(pair, 1f));
        Assert.That(fake.Take("planet-power-move"), Is.Null);

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// A liquid link on the planet goes to Mindustry as a liquid block (<c>liquid</c>), and the bridge evens out how full
    /// the two sides are with a liquid of the table: the one Mindustry holds, or ours if it holds none. Other reagents
    /// stay in the tank.
    /// </summary>
    [Test]
    public async Task PlanetLiquidLinkEvensOutLevels()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        EntityUid planet = default;
        await server.WaitPost(() => planet = server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        var full = await RunUntilReceived(pair, fake, "planet", 30f);
        Assert.That(full, Is.Not.Null);
        Assert.That(((JsonArray) full!["liquids"]!).Select(l => (string) l!),
            Is.EquivalentTo(new[] { "water", "oil", "nitrogen", "hydrogen", "ozone" }));
        var cells = ((JsonArray) full["cells"]!).OfType<JsonArray>().ToList();
        var link = bridge.PlanetLink!.Value;
        var spot = await FreeSpot(pair, link, cells, 1, 3);

        var solutions = entMan.System<Content.Shared.Chemistry.EntitySystems.SharedSolutionContainerSystem>();
        EntityUid tank = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            var steel = new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId);
            maps.SetTile(planet, grid, link.Origin + new Vector2i(spot.X, spot.Y), steel);
            tank = entMan.SpawnEntity("MindustryLiquidLink", maps.GridTileToLocal(planet, grid, link.Origin + new Vector2i(spot.X, spot.Y)));
            Assert.That(solutions.TryGetSolution(tank, "tank", out var soln, out _));
            solutions.TryAddReagent(soln!.Value, "Water", FixedPoint2.New(500), out _);
            solutions.TryAddReagent(soln.Value, "Ethanol", FixedPoint2.New(100), out _);
        });

        Assert.That(await RunUntil(pair, () =>
        {
            while (fake.Take("planet-diff") is { } diff)
            {
                if (((JsonArray) diff["cells"]!).OfType<JsonArray>().Any(c => (int) c[0]! == spot.X && (int) c[1]! == spot.Y && (string) c[2]! == "liquid"))
                    return true;
            }
            return false;
        }), "the link should go over as a liquid cell");

        float Of(string reagent)
        {
            solutions.TryGetSolution(tank, "tank", out _, out var solution);
            return solution!.GetTotalPrototypeQuantity(reagent).Float();
        }

        var step = MindustryBridgeSystem.LiquidLinkMaxPerSecond * 0.5f;
        async Task<JsonArray?> Report(string liquid, float amount)
        {
            while (fake.Take("planet-liquid-move") != null) { }
            fake.Send(new JsonObject { ["type"] = "planet-liquids", ["links"] = new JsonArray(new JsonArray(spot.X, spot.Y, liquid, amount, 1000f)) });
            var move = await RunUntilReceived(pair, fake, "planet-liquid-move", 3f);
            return move == null ? null : (JsonArray) ((JsonArray) move["moves"]!)[0]!;
        }

        // Empty there: our water goes over, the ethanol stays.
        var m = await Report("", 0f);
        Assert.That(m, Is.Not.Null);
        Assert.That(((string) m![2]!, (float) m[3]!), Is.EqualTo(("water", step)));
        await server.WaitAssertion(() =>
        {
            Assert.That(Of("Water"), Is.EqualTo(500f - step).Within(0.01f));
            Assert.That(Of("Ethanol"), Is.EqualTo(100f).Within(0.01f));
        });

        // Some of it didn't fit there: it comes back.
        fake.Send(new JsonObject { ["type"] = "planet-liquid-back", ["backs"] = new JsonArray(new JsonArray(spot.X, spot.Y, "water", 10f)) });
        Assert.That(await RunUntil(pair, () => Of("Water") > 500f - step + 5f));

        // Full of water there: it comes this way.
        m = await Report("water", 1000f);
        Assert.That(((string) m![2]!, (float) m[3]!), Is.EqualTo(("water", -step)));
        await server.WaitAssertion(() => Assert.That(Of("Water"), Is.EqualTo(510f).Within(0.01f)));

        // Oil there and none here: nothing to give, and the tank isn't emptier than that side, so nothing moves.
        Assert.That(await Report("oil", 500f), Is.Null);

        // A gas link: a canister wrenched down on the planet, holding nitrogen. It goes over as a liquid cell too, and
        // its nitrogen is Mindustry's.
        var gasSpot = (X: spot.X, Y: spot.Y + 2);
        Assert.That(cells.Any(c => (int) c[0]! == gasSpot.X && (int) c[1]! == gasSpot.Y), Is.False);
        EntityUid canister = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            var steel = new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId);
            var tile = link.Origin + new Vector2i(gasSpot.X, gasSpot.Y);
            maps.SetTile(planet, grid, tile, steel);
            canister = entMan.SpawnEntity("MindustryGasLink", maps.GridTileToLocal(planet, grid, tile));
            entMan.System<SharedTransformSystem>().AnchorEntity(canister, entMan.GetComponent<TransformComponent>(canister));
            entMan.GetComponent<Content.Shared.Atmos.Piping.Unary.Components.GasCanisterComponent>(canister).Air
                .AdjustMoles(Content.Shared.Atmos.Gas.Nitrogen, 1000f);
        });
        Assert.That(await RunUntil(pair, () =>
        {
            while (fake.Take("planet-diff") is { } diff)
            {
                if (((JsonArray) diff["cells"]!).OfType<JsonArray>().Any(c => (int) c[0]! == gasSpot.X && (int) c[1]! == gasSpot.Y && (string) c[2]! == "liquid"))
                    return true;
            }
            return false;
        }), "the wrenched canister should go over as a liquid cell");

        while (fake.Take("planet-liquid-move") != null) { }
        fake.Send(new JsonObject { ["type"] = "planet-liquids", ["links"] = new JsonArray(new JsonArray(gasSpot.X, gasSpot.Y, "", 0f, 1000f)) });
        var gasMove = await RunUntilReceived(pair, fake, "planet-liquid-move", 3f);
        Assert.That(gasMove, Is.Not.Null);
        var g = (JsonArray) ((JsonArray) gasMove!["moves"]!)[0]!;
        Assert.That(((int) g[1]!, (string) g[2]!, (float) g[3]!), Is.EqualTo((gasSpot.Y, "nitrogen", step)));
        await server.WaitAssertion(() => Assert.That(
            entMan.GetComponent<Content.Shared.Atmos.Piping.Unary.Components.GasCanisterComponent>(canister).Air
                .GetMoles(Content.Shared.Atmos.Gas.Nitrogen), Is.EqualTo(1000f - step).Within(0.01f)));

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// Mindustry's waves are announced on the planet: a minute and ten seconds before, when one comes and when it is
    /// beaten; the countdown shows when the bridge's machines are examined.
    /// </summary>
    [Test]
    public async Task PlanetHearsOfWaves()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        await server.WaitPost(() => server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        Assert.That(await RunUntilReceived(pair, fake, "planet", 30f), Is.Not.Null);
        var before = bridge.WaveAnnouncements.Count;

        void Wave(int wave, float countdown, int enemies, int? started = null)
        {
            var m = new JsonObject { ["type"] = "planet-wave", ["wave"] = wave, ["countdown"] = countdown, ["enemies"] = enemies };
            if (started != null)
                m["started"] = started;
            fake.Send(m);
        }

        async Task<string?> Next()
        {
            var count = bridge.WaveAnnouncements.Count;
            return await RunUntil(pair, () => bridge.WaveAnnouncements.Count > count, 3f) ? bridge.WaveAnnouncements[^1] : null;
        }

        // Counting down to wave 3: nothing at 61 s, then a minute to go.
        Wave(3, 61f, 0);
        Assert.That(await RunUntil(pair, () => bridge.NextWave?.Countdown == 61f));
        Assert.That(bridge.WaveAnnouncements.Count, Is.EqualTo(before), "no warning before the minute");
        Assert.That(bridge.NextWave!.Value.Wave, Is.EqualTo(3));
        Wave(3, 59.5f, 0);
        Assert.That(await Next(), Does.Contain("3").And.Contain("60"));

        // Ten seconds.
        Wave(3, 30f, 0);
        Wave(3, 9.8f, 0);
        Assert.That(await Next(), Does.Contain("3").And.Contain("10"));

        // It comes: 12 enemies.
        Wave(4, 120f, 12, started: 3);
        Assert.That(await Next(), Does.Contain("3").And.Contain("12"));

        // All down: beaten.
        Wave(4, 118f, 5);
        Wave(4, 117f, 0);
        Assert.That(await Next(), Does.Contain("3"));
        Assert.That(bridge.WaveAnnouncements.Count, Is.EqualTo(before + 4));

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// One chat for both games: what is said on the Mindustry radio channel goes to Mindustry's chat, other channels
    /// don't; Mindustry's chat comes over the bridge's radio under the writer's name, and isn't echoed back.
    /// </summary>
    [Test]
    public async Task MindustryChatIsARadioChannel()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));

        EntityUid speaker = default;
        await server.WaitPost(() =>
        {
            speaker = entMan.SpawnEntity("MobHuman", MapCoordinates.Nullspace);
            entMan.System<MetaDataSystem>().SetEntityName(speaker, "Иван Петров");
            _ = bridge.RadioRelay;
        });

        // On another channel: not for Mindustry.
        while (fake.Take("chat") != null) { }
        await server.WaitPost(() => server.System<Content.Server.Radio.EntitySystems.RadioSystem>()
            .SendRadioMessage(speaker, "это не туда", "Handheld", speaker));
        await pair.RunTicksSync(Ticks(pair, 0.5f));
        Assert.That(fake.Take("chat"), Is.Null);

        // On the Mindustry channel: in Mindustry's chat, under the speaker's name.
        await server.WaitPost(() => server.System<Content.Server.Radio.EntitySystems.RadioSystem>()
            .SendRadioMessage(speaker, "Привет, Mindustry!", MindustryBridgeSystem.ChatChannel, speaker));
        var chat = await RunUntilReceived(pair, fake, "chat");
        Assert.That(chat, Is.Not.Null, "the radio message should go to Mindustry");
        Assert.That(((string) chat!["name"]!, (string) chat["text"]!), Is.EqualTo(("Иван Петров", "Привет, Mindustry!")));
        Assert.That(fake.Take("chat"), Is.Null, "once");

        // Mindustry writes: it comes over the bridge's radio, under the player's name, and doesn't go back.
        fake.Send(new JsonObject { ["type"] = "chat", ["name"] = "anuke", ["text"] = "hi from the core" });
        Assert.That(await RunUntil(pair, () => entMan.GetComponent<MetaDataComponent>(bridge.RadioRelay).EntityName.StartsWith("anuke")));
        await pair.RunTicksSync(Ticks(pair, 0.5f));
        Assert.That(fake.Take("chat"), Is.Null, "the bridge doesn't echo Mindustry back");

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// Building work across the bridge on the planet: a crowbar takes a Mindustry building down there and what it
    /// gives back falls here; a welder mends it there; an SS14 wall's damage shows in Mindustry, and Mindustry's
    /// mending heals it here.
    /// </summary>
    [Test]
    public async Task PlanetBuildingWorkCrossesTheBridge()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        await server.WaitPost(() => server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        var full = await RunUntilReceived(pair, fake, "planet", 30f);
        Assert.That(full, Is.Not.Null);
        var cells = ((JsonArray) full!["cells"]!).OfType<JsonArray>().ToList();
        var link = bridge.PlanetLink!.Value;
        var spot = await FreeSpot(pair, link, cells, 2, 2);

        // A Mindustry kiln, and an SS14 crewman beside it with a crowbar; an SS14 wall two tiles off.
        fake.Send(new JsonObject
        {
            ["type"] = "planet-builds",
            ["builds"] = new JsonArray(new JsonArray(spot.X, spot.Y, "block", 0, 1, new JsonArray(new JsonArray("md:block:kiln", "kiln.png")))),
        });
        var kilnTile = link.Origin + new Vector2i(spot.X, spot.Y);
        Assert.That(await RunUntil(pair, () => bridge.PlanetProxies.ContainsKey(kilnTile)));

        EntityUid human = default, crowbar = default, wall = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(link.Map);
            var steel = new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId);
            for (var dx = -2; dx <= 2; dx++)
                maps.SetTile(link.Map, grid, link.Origin + new Vector2i(spot.X + dx, spot.Y - 1), steel);
            maps.SetTile(link.Map, grid, link.Origin + new Vector2i(spot.X + 2, spot.Y), steel);
            human = entMan.SpawnEntity("MobHuman", maps.GridTileToLocal(link.Map, grid, link.Origin + new Vector2i(spot.X, spot.Y - 1)));
            crowbar = entMan.SpawnEntity("Crowbar", entMan.GetComponent<TransformComponent>(human).Coordinates);
            Assert.That(entMan.System<SharedHandsSystem>().TryPickupAnyHand(human, crowbar, checkActionBlocker: false));
            wall = entMan.SpawnEntity("WallSolid", maps.GridTileToLocal(link.Map, grid, link.Origin + new Vector2i(spot.X + 2, spot.Y)));
        });

        // A lit welder on it: once welded, the kiln is mended by a quarter there.
        EntityUid welder = default;
        await server.WaitPost(() =>
        {
            welder = entMan.SpawnEntity("Welder", entMan.GetComponent<TransformComponent>(human).Coordinates);
            Assert.That(entMan.System<SharedHandsSystem>().TryPickupAnyHand(human, welder, checkActionBlocker: false));
            Assert.That(entMan.System<Content.Shared.Item.ItemToggle.ItemToggleSystem>().TryActivate(welder, human));
            var proxy = bridge.PlanetProxies[kilnTile];
            server.System<SharedInteractionSystem>().InteractUsing(human, welder, proxy, entMan.GetComponent<TransformComponent>(proxy).Coordinates);
        });
        var repair = await RunUntilReceived(pair, fake, "repair", 15f);
        Assert.That(repair, Is.Not.Null);
        Assert.That(((string) repair!["space"]!, (int) repair["x"]!, (int) repair["y"]!, (float) repair["fraction"]!),
            Is.EqualTo(("planet", spot.X, spot.Y, 0.25f)));

        await server.WaitPost(() => entMan.DeleteEntity(welder));

        // The crowbar: prying takes a few seconds, then the kiln goes down there and its copper and lead fall here.
        await server.WaitPost(() =>
        {
            var proxy = bridge.PlanetProxies[kilnTile];
            server.System<SharedInteractionSystem>().InteractUsing(human, crowbar, proxy, entMan.GetComponent<TransformComponent>(proxy).Coordinates);
        });
        Assert.That(fake.Take("put"), Is.Null, "a crowbar is no parcel");
        var deconstruct = await RunUntilReceived(pair, fake, "deconstruct", 15f);
        Assert.That(deconstruct, Is.Not.Null, "the crowbar should take the building down");
        Assert.That(((int) deconstruct!["x"]!, (int) deconstruct["y"]!), Is.EqualTo((spot.X, spot.Y)));
        Assert.That(Held(entMan, human), Does.Contain(crowbar), "the crowbar stays in hand");
        fake.Send(new JsonObject
        {
            ["type"] = "deconstructed", ["id"] = deconstruct["id"]!.DeepClone(),
            ["items"] = new JsonObject { ["copper"] = 30, ["lead"] = 15 },
        });
        Assert.That(await RunUntil(pair, () =>
        {
            var copper = 0;
            var lead = 0;
            var q = entMan.EntityQueryEnumerator<StackComponent, TransformComponent>();
            while (q.MoveNext(out var stack, out var xform))
            {
                if (xform.MapUid != link.Map)
                    continue;
                if (stack.StackTypeId == "MindustryCopper") copper += stack.Count;
                if (stack.StackTypeId == "MindustryLead") lead += stack.Count;
            }
            return copper == 30 && lead == 15;
        }), "what the kiln gave back should fall here");

        // The wall is hurt: Mindustry hears how whole it is.
        while (fake.Take("planet-health") != null) { }
        float destroyedAt = 0;
        await server.WaitPost(() =>
        {
            destroyedAt = server.System<Content.Server.Destructible.DestructibleSystem>().DestroyedAt(wall).Float();
            var damage = new DamageSpecifier();
            damage.DamageDict["Blunt"] = FixedPoint2.New(destroyedAt / 2f);
            entMan.System<DamageableSystem>().TryChangeDamage(wall, damage, ignoreResistances: true);
        });
        JsonArray? health = null;
        Assert.That(await RunUntil(pair, () =>
        {
            while (fake.Take("planet-health") is { } h)
                health = ((JsonArray) h["cells"]!).OfType<JsonArray>().FirstOrDefault(c => (int) c[0]! == spot.X + 2 && (int) c[1]! == spot.Y) ?? health;
            return health != null;
        }), "the wall's health should go to Mindustry");
        Assert.That((float) health![2]!, Is.EqualTo(0.5f).Within(0.01f));

        // Mindustry's menders mend it by a fifth of its strength: it heals here.
        fake.Send(new JsonObject { ["type"] = "planet-heal", ["heals"] = new JsonArray(new JsonArray(spot.X + 2, spot.Y, 0.2f)) });
        Assert.That(await RunUntil(pair, () =>
            entMan.GetComponent<DamageableComponent>(wall).TotalDamage.Float() < destroyedAt / 2f - 1f));
        await server.WaitAssertion(() =>
            Assert.That(entMan.GetComponent<DamageableComponent>(wall).TotalDamage.Float(), Is.EqualTo(destroyedAt * 0.3f).Within(0.5f)));

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// Mindustry doors on the planet for SS14 crew: a shut one is a wall, an open one is walked through; a hand opens and
    /// shuts it, crew walking into a shut one have it opened, and it shuts behind them.
    /// </summary>
    [Test]
    public async Task MindustryDoorsLetCrewThrough()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        await server.WaitPost(() => server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        var full = await RunUntilReceived(pair, fake, "planet", 30f);
        var cells = ((JsonArray) full!["cells"]!).OfType<JsonArray>().ToList();
        var link = bridge.PlanetLink!.Value;
        var spot = await FreeSpot(pair, link, cells, 1, 1);
        var doorTile = link.Origin + new Vector2i(spot.X, spot.Y);

        void Door(bool open) => fake.Send(new JsonObject
        {
            ["type"] = "planet-builds",
            ["builds"] = new JsonArray(new JsonArray(spot.X, spot.Y, open ? "door-open" : "door", 0, 1,
                new JsonArray(new JsonArray(open ? "md:region:door-open" : "md:block:door", open ? "door-open.png" : "door.png")))),
        });
        string? ProxyProto() => bridge.PlanetProxies.TryGetValue(doorTile, out var p) && !entMan.Deleted(p)
            ? entMan.GetComponent<MetaDataComponent>(p).EntityPrototype?.ID
            : null;

        // Shut: a wall.
        Door(false);
        Assert.That(await RunUntil(pair, () => ProxyProto() == "MindustryRiftBlock"));

        EntityUid human = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(link.Map);
            var steel = new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId);
            for (var dx = -1; dx <= 1; dx++)
                for (var dy = -1; dy <= 1; dy++)
                    maps.SetTile(link.Map, grid, link.Origin + new Vector2i(spot.X + dx, spot.Y + dy), steel);
            human = entMan.SpawnEntity("MobHuman", maps.GridTileToLocal(link.Map, grid, link.Origin + new Vector2i(spot.X, spot.Y - 1)));
        });

        // A hand on it: open.
        while (fake.Take("door") != null) { }
        await server.WaitPost(() => entMan.EventBus.RaiseLocalEvent(bridge.PlanetProxies[doorTile], new InteractHandEvent(human, bridge.PlanetProxies[doorTile])));
        var ask = await RunUntilReceived(pair, fake, "door");
        Assert.That(ask, Is.Not.Null);
        Assert.That(((int) ask!["x"]!, (int) ask["y"]!, (bool) ask["open"]!), Is.EqualTo((spot.X, spot.Y, true)));
        Assert.That(fake.Take("take"), Is.Null, "a door has nothing to take");

        // Mindustry opened it: walked through here.
        Door(true);
        Assert.That(await RunUntil(pair, () => ProxyProto() == "MindustryRiftOpenDoor"));

        // A hand on it again: shut.
        await pair.RunTicksSync(Ticks(pair, 1.1f));
        await server.WaitPost(() => entMan.EventBus.RaiseLocalEvent(bridge.PlanetProxies[doorTile], new InteractHandEvent(human, bridge.PlanetProxies[doorTile])));
        ask = await RunUntilReceived(pair, fake, "door");
        Assert.That((bool) ask!["open"]!, Is.False);
        Door(false);
        Assert.That(await RunUntil(pair, () => ProxyProto() == "MindustryRiftBlock"));

        // A crewman of NanoTrasen walks up against the shut door: it is opened for him.
        await pair.RunTicksSync(Ticks(pair, 1.1f));
        while (fake.Take("door") != null) { }
        await server.WaitPost(() =>
        {
            Assert.That(entMan.System<Content.Shared.NPC.Systems.NpcFactionSystem>().IsMember(human, "NanoTrasen"), "crew are NanoTrasen");
            // Pressed against its south side.
            entMan.System<SharedTransformSystem>().SetCoordinates(human,
                entMan.GetComponent<TransformComponent>(bridge.PlanetProxies[doorTile]).Coordinates.Offset(new Vector2(0f, -0.85f)));
        });
        ask = await RunUntilReceived(pair, fake, "door", 5f);
        Assert.That(ask, Is.Not.Null, "walking into the door should open it");
        Assert.That((bool) ask!["open"]!, Is.True);
        Door(true);
        Assert.That(await RunUntil(pair, () => ProxyProto() == "MindustryRiftOpenDoor"));

        // While he stands in it, it stays open; once he has gone, it shuts behind him.
        await pair.RunTicksSync(Ticks(pair, 3f));
        Assert.That(fake.Take("door"), Is.Null, "not shut on someone");
        await server.WaitPost(() => entMan.DeleteEntity(human));
        ask = await RunUntilReceived(pair, fake, "door", 5f);
        Assert.That(ask, Is.Not.Null, "it should shut behind him");
        Assert.That((bool) ask!["open"]!, Is.False);

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// The panel of a Mindustry building: a player opens it on the building's stand-in, Mindustry is asked about the
    /// building and the panel shows its name, health, what it holds and its setting; a choice in it sets the building
    /// up in Mindustry.
    /// </summary>
    [Test]
    public async Task PanelShowsAndSetsMindustryBuildings()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true });
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        await server.WaitPost(() => server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        var full = await RunUntilReceived(pair, fake, "planet", 30f);
        var cells = ((JsonArray) full!["cells"]!).OfType<JsonArray>().ToList();
        var link = bridge.PlanetLink!.Value;
        var spot = await FreeSpot(pair, link, cells, 1, 1);
        var tile = link.Origin + new Vector2i(spot.X, spot.Y);

        fake.Send(new JsonObject
        {
            ["type"] = "planet-builds",
            ["builds"] = new JsonArray(new JsonArray(spot.X, spot.Y, "block", 0, 1, new JsonArray(new JsonArray("md:block:sorter", "sorter.png")))),
        });
        Assert.That(await RunUntil(pair, () => bridge.PlanetProxies.ContainsKey(tile)));

        // The player stands by the sorter and opens its panel.
        EntityUid human = default, proxy = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(link.Map);
            var steel = new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId);
            maps.SetTile(link.Map, grid, link.Origin + new Vector2i(spot.X, spot.Y - 1), steel);
            human = entMan.SpawnEntity("MobHuman", maps.GridTileToLocal(link.Map, grid, link.Origin + new Vector2i(spot.X, spot.Y - 1)));
            var session = server.ResolveDependency<Robust.Server.Player.IPlayerManager>().GetSessionById(pair.Client.Session!.UserId);
            server.PlayerMan.SetAttachedEntity(session, human);
            proxy = bridge.PlanetProxies[tile];
            server.System<Robust.Server.GameObjects.UserInterfaceSystem>().OpenUi(proxy, MindustryProxyUiKey.Key, human);
        });

        var inspect = await RunUntilReceived(pair, fake, "inspect");
        Assert.That(inspect, Is.Not.Null, "opening the panel asks Mindustry about the building");
        Assert.That(((string) inspect!["space"]!, (int) inspect["x"]!, (int) inspect["y"]!), Is.EqualTo(("planet", spot.X, spot.Y)));
        fake.Send(new JsonObject
        {
            ["type"] = "inspected", ["id"] = inspect["id"]!.DeepClone(), ["block"] = "sorter", ["name"] = "Sorter",
            ["health"] = 70, ["maxHealth"] = 70,
            ["items"] = new JsonArray(new JsonArray("copper", "Copper", 5, new JsonArray("md:region:item-copper", "item-copper.png"))),
            ["liquids"] = new JsonArray(),
            ["config"] = new JsonObject
            {
                ["kind"] = "item", ["value"] = "lead",
                ["options"] = new JsonArray(
                    new JsonArray("copper", "Copper", new JsonArray("md:region:item-copper", "item-copper.png")),
                    new JsonArray("lead", "Lead", new JsonArray("md:region:item-lead", "item-lead.png"))),
            },
        });

        MindustryProxyUiState? state = null;
        Assert.That(await RunUntil(pair, () =>
            server.System<Robust.Server.GameObjects.UserInterfaceSystem>().TryGetUiState(proxy, MindustryProxyUiKey.Key, out state)
            && state is { Waiting: false }));
        Assert.That((state!.Name, state.Health, state.ConfigKind, state.ConfigValue), Is.EqualTo(("Sorter", 70f, "item", "lead")));
        Assert.That(state.Items.Select(i => (i.Name, i.Amount)), Is.EqualTo(new[] { ("copper", 5f) }));
        Assert.That(state.Options.Select(o => o.Name), Is.EqualTo(new[] { "copper", "lead" }));
        Assert.That(state.Options[0].IconKey, Is.EqualTo("md:region:item-copper"));

        // The client shows it, and the player picks copper there: Mindustry sets the sorter to copper.
        MindustryProxyBoundUserInterface? bui = null;
        Assert.That(await RunUntil(pair, () =>
        {
            var clientProxy = pair.Client.EntMan.GetEntity(entMan.GetNetEntity(proxy));
            return pair.Client.System<Robust.Client.GameObjects.UserInterfaceSystem>()
                .TryGetOpenUi(clientProxy, MindustryProxyUiKey.Key, out bui);
        }), "the panel should be open on the client");
        await pair.Client.WaitPost(() => bui!.SendMessage(new MindustryProxyConfigureMessage("copper")));
        var configure = await RunUntilReceived(pair, fake, "configure");
        Assert.That(configure, Is.Not.Null, "the choice should go to Mindustry");
        Assert.That(((int) configure!["x"]!, (string) configure["value"]!), Is.EqualTo((spot.X, "copper")));

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// Mindustry's panel for SS14 machines: asked about a lathe, SS14 shows what it holds and what it can make, and a
    /// recipe pressed there is queued here; an APC on its wall shows its breaker, and the button turns it.
    /// </summary>
    [Test]
    public async Task MindustryPanelWorksSs14Machines()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        await server.WaitPost(() => server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        var full = await RunUntilReceived(pair, fake, "planet", 30f);
        var cells = ((JsonArray) full!["cells"]!).OfType<JsonArray>().ToList();
        var link = bridge.PlanetLink!.Value;
        var spot = await FreeSpot(pair, link, cells, 1, 2);

        EntityUid lathe = default, apc = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(link.Map);
            var steel = new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId);
            maps.SetTile(link.Map, grid, link.Origin + new Vector2i(spot.X, spot.Y), steel);
            maps.SetTile(link.Map, grid, link.Origin + new Vector2i(spot.X, spot.Y + 1), steel);
            lathe = entMan.SpawnEntity("Autolathe", maps.GridTileToLocal(link.Map, grid, link.Origin + new Vector2i(spot.X, spot.Y)));
            entMan.System<Content.Shared.Materials.SharedMaterialStorageSystem>().TryChangeMaterialAmount(lathe, "Steel", 5000);
            var at = maps.GridTileToLocal(link.Map, grid, link.Origin + new Vector2i(spot.X, spot.Y + 1));
            entMan.SpawnEntity("WallSolid", at);
            apc = entMan.SpawnEntity("APCBasic", at);
        });
        await pair.RunTicksSync(Ticks(pair, 1f));

        JsonObject? Panel(int id)
        {
            JsonObject? got = null;
            while (fake.Take("ss14-panel") is { } p)
            {
                if ((int?) p["id"] == id)
                    got = p;
            }
            return got;
        }

        // The lathe's panel: its steel, and what it can make of it.
        fake.Send(new JsonObject { ["type"] = "ss14-panel", ["id"] = 1, ["x"] = spot.X, ["y"] = spot.Y });
        JsonObject? panel = null;
        Assert.That(await RunUntil(pair, () => (panel = Panel(1)) != null), "SS14 should answer the panel");
        var lines = ((JsonArray) panel!["lines"]!).Select(l => (string) l!).ToList();
        var actions = ((JsonArray) panel["actions"]!).OfType<JsonArray>().Select(a => ((string) a[0]!, (string) a[1]!)).ToList();
        Assert.That(lines.Any(l => l.Contains("5000")), $"the steel inside should show: {string.Join(" | ", lines)}");
        Assert.That(actions, Is.Not.Empty, "the lathe should offer what it can make");
        Assert.That(actions.All(a => a.Item1.StartsWith("lathe:")));

        // Pressing a recipe queues it here.
        fake.Send(new JsonObject { ["type"] = "ss14-act", ["x"] = spot.X, ["y"] = spot.Y, ["action"] = actions[0].Item1 });
        Assert.That(await RunUntil(pair, () =>
        {
            var comp = entMan.GetComponent<Content.Shared.Lathe.LatheComponent>(lathe);
            return comp.Queue.Count > 0 || comp.CurrentRecipe != null;
        }), "the recipe should be queued");
        // Something no panel offered isn't done.
        fake.Send(new JsonObject { ["type"] = "ss14-act", ["x"] = spot.X, ["y"] = spot.Y, ["action"] = "lathe:NoSuchRecipe" });

        // The APC on its wall: the panel is the APC's, and its button turns the breaker.
        bool breaker = false;
        await server.WaitPost(() => breaker = entMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apc).MainBreakerEnabled);
        fake.Send(new JsonObject { ["type"] = "ss14-panel", ["id"] = 2, ["x"] = spot.X, ["y"] = spot.Y + 1 });
        Assert.That(await RunUntil(pair, () => (panel = Panel(2)) != null));
        actions = ((JsonArray) panel!["actions"]!).OfType<JsonArray>().Select(a => ((string) a[0]!, (string) a[1]!)).ToList();
        Assert.That(actions.Select(a => a.Item1), Is.EqualTo(new[] { "apc-toggle" }));
        fake.Send(new JsonObject { ["type"] = "ss14-act", ["x"] = spot.X, ["y"] = spot.Y + 1, ["action"] = "apc-toggle" });
        Assert.That(await RunUntil(pair, () =>
            entMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apc).MainBreakerEnabled != breaker), "the breaker should turn");

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// SS14 machines with a material store are fed straight from Mindustry: a lathe goes over as a <c>machine</c> cell,
    /// Mindustry is told which items it takes, and what is fed in goes into it; what it can't take is left by it.
    /// </summary>
    [Test]
    public async Task MindustryBeltsFeedSs14Machines()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        await server.WaitPost(() => server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        var full = await RunUntilReceived(pair, fake, "planet", 30f);
        var cells = ((JsonArray) full!["cells"]!).OfType<JsonArray>().ToList();
        var link = bridge.PlanetLink!.Value;
        var spot = await FreeSpot(pair, link, cells, 1, 1);

        EntityUid lathe = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(link.Map);
            var steel = new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId);
            maps.SetTile(link.Map, grid, link.Origin + new Vector2i(spot.X, spot.Y), steel);
            lathe = entMan.SpawnEntity("Autolathe", maps.GridTileToLocal(link.Map, grid, link.Origin + new Vector2i(spot.X, spot.Y)));
        });

        JsonArray? takes = null;
        async Task<bool> MachineSays(Func<JsonArray, bool> wanted)
        {
            return await RunUntil(pair, () =>
            {
                while (fake.Take("planet-machines") is { } m)
                {
                    var mine = ((JsonArray) m["machines"]!).OfType<JsonArray>().FirstOrDefault(a => (int) a[0]! == spot.X && (int) a[1]! == spot.Y);
                    if (mine != null && wanted((JsonArray) mine[2]!))
                        takes = (JsonArray) mine[2]!;
                }
                return takes != null;
            }, 15f);
        }

        // It goes over as a machine; unpowered, it takes nothing.
        Assert.That(await MachineSays(t => t.Count == 0), "the unpowered lathe should go over as a machine taking nothing");

        // Powered (no grid needed for the test), it takes copper (its steel).
        await server.WaitPost(() => entMan.RemoveComponent<Content.Server.Power.Components.ApcPowerReceiverComponent>(lathe));
        takes = null;
        Assert.That(await MachineSays(t => t.Count > 0), "the powered lathe should take items");
        var items = takes!.Select(i => (string) i!).ToList();
        Assert.That(items, Does.Contain("copper"), string.Join(",", items));

        // Copper off a Mindustry belt: into the lathe, as steel.
        fake.Send(new JsonObject { ["type"] = "planet-feed", ["feeds"] = new JsonArray(new JsonArray(spot.X, spot.Y, "copper", 8)) });
        var materials = entMan.System<Content.Shared.Materials.SharedMaterialStorageSystem>();
        Assert.That(await RunUntil(pair, () => materials.GetMaterialAmount(lathe, "Steel") == 8 * 25), "the copper should go into the lathe");

        // Something it doesn't take (offered all the same): it is left by the lathe, not lost.
        var refused = MindustryBridgeSystem.DefaultItemsNotIn(items);
        if (refused != null)
        {
            fake.Send(new JsonObject { ["type"] = "planet-feed", ["feeds"] = new JsonArray(new JsonArray(spot.X, spot.Y, refused, 3)) });
            Assert.That(await RunUntil(pair, () =>
            {
                var count = 0;
                var q = entMan.EntityQueryEnumerator<StackComponent, TransformComponent>();
                while (q.MoveNext(out var stack, out var xform))
                {
                    if (xform.MapUid == link.Map && stack.StackTypeId != "Steel")
                        count += stack.Count;
                }
                return count >= 3;
            }), $"the {refused} should be left by the lathe");
        }

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// Fire, water, shock and cold cross the bridge: statuses Mindustry's weapons put on an SS14 mob there act on it
    /// here, and a Mindustry unit's stand-in set alight here burns the unit there without being harmed itself.
    /// </summary>
    [Test]
    public async Task FireWaterAndShockCrossThePlanet()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        await server.WaitPost(() => server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        var full = await RunUntilReceived(pair, fake, "planet", 30f);
        var cells = ((JsonArray) full!["cells"]!).OfType<JsonArray>().ToList();
        var link = bridge.PlanetLink!.Value;
        var spot = await FreeSpot(pair, link, cells, 1, 1);

        EntityUid crew = default;
        string crewId = "";
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(link.Map);
            var steel = new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId);
            maps.SetTile(link.Map, grid, link.Origin + new Vector2i(spot.X, spot.Y), steel);
            crew = entMan.SpawnEntity("MobHuman", maps.GridTileToLocal(link.Map, grid, link.Origin + new Vector2i(spot.X, spot.Y)));
            crewId = entMan.GetNetEntity(crew).Id.ToString();
        });

        void Status(string status) => fake.Send(new JsonObject
        {
            ["type"] = "planet-mob-status", ["mobs"] = new JsonArray(new JsonArray(crewId, new JsonArray(status))),
        });
        bool OnFire(EntityUid uid) => entMan.GetComponent<Content.Shared.Atmos.Components.FlammableComponent>(uid).OnFire;

        // Burning there: alight here.
        Status("burning");
        Assert.That(await RunUntil(pair, () => OnFire(crew)), "Mindustry's fire should set the crewman alight");

        // Wet there: put out here.
        Status("wet");
        Assert.That(await RunUntil(pair, () => !OnFire(crew)), "Mindustry's water should put him out");

        // Shocked there: a shock here.
        Status("shocked");
        Assert.That(await RunUntil(pair, () =>
            entMan.GetComponent<DamageableComponent>(crew).Damage.DamageDict.GetValueOrDefault("Shock") > FixedPoint2.Zero),
            "Mindustry's shock should shock him");

        // Freezing there: colder here.
        float before = 0;
        await server.WaitPost(() => before = entMan.GetComponent<Content.Server.Temperature.Components.TemperatureComponent>(crew).CurrentTemperature);
        Status("freezing");
        Assert.That(await RunUntil(pair, () =>
            entMan.GetComponent<Content.Server.Temperature.Components.TemperatureComponent>(crew).CurrentTemperature < before - 0.5f),
            "Mindustry's cold should chill him");

        // A Mindustry dagger stands here; set alight, it burns there, and its stand-in takes no harm from the fire.
        fake.Send(new JsonObject { ["type"] = "planet-units", ["units"] = new JsonArray(new JsonArray(9, spot.X + 0f, spot.Y + 2f, "nt", "dagger", 0)) });
        Assert.That(await RunUntil(pair, () => bridge.UnitMirrors.ContainsKey(9)));
        while (fake.Take("planet-unit-status") != null) { }
        await server.WaitPost(() => server.System<Content.Server.Atmos.EntitySystems.FlammableSystem>()
            .AdjustFireStacks(bridge.UnitMirrors[9], 3f, ignite: true));
        JsonArray? burn = null;
        Assert.That(await RunUntil(pair, () =>
        {
            fake.Send(new JsonObject { ["type"] = "planet-units", ["units"] = new JsonArray(new JsonArray(9, spot.X + 0f, spot.Y + 2f, "nt", "dagger", 0)) });
            if (fake.Take("planet-unit-status") is { } st)
                burn = ((JsonArray) st["units"]!).OfType<JsonArray>().FirstOrDefault(u => (int) u[0]! == 9);
            return burn != null;
        }), "the burning stand-in should burn the unit in Mindustry");
        Assert.That(((JsonArray) burn![1]!).Select(x => (string) x!), Is.EqualTo(new[] { "burning" }));
        await pair.RunTicksSync(Ticks(pair, 2f));
        Assert.That(fake.Take("planet-unit-damage")?["hits"] is JsonArray hits
                    && hits.OfType<JsonArray>().Any(h => (int) h[0]! == 9), Is.False, "the fire does the stand-in no harm here");

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// An SS14 locker on the planet is a storage for Mindustry: it goes over as <c>storage</c>, Mindustry is told what
    /// is inside that it has items for and how much room is left, and its puts and takes change what is inside here.
    /// </summary>
    [Test]
    public async Task PlanetStoragesServeMindustry()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        EntityUid planet = default;
        await server.WaitPost(() => planet = server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        var full = await RunUntilReceived(pair, fake, "planet", 30f);
        Assert.That(full, Is.Not.Null);
        var cells = ((JsonArray) full!["cells"]!).OfType<JsonArray>().ToList();
        var link = bridge.PlanetLink!.Value;
        var spot = Enumerable.Range(0, 32 * 32).Select(i => (X: i % 32, Y: i / 32))
            .First(p => p.X > 2 && p.Y > 2 && !cells.Any(c => Math.Abs((int) c[0]! - p.X) <= 1 && Math.Abs((int) c[1]! - p.Y) <= 1));

        EntityUid locker = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            var at = link.Origin + new Vector2i(spot.X, spot.Y);
            maps.SetTile(planet, grid, at, new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId));
            locker = entMan.SpawnEntity("LockerSteel", maps.GridTileToLocal(planet, grid, at));
            entMan.System<SharedTransformSystem>().AnchorEntity(locker);
            var copper = entMan.SpawnEntity("MindustryCopper1", maps.GridTileToLocal(planet, grid, at));
            entMan.System<SharedStackSystem>().SetCount(copper, 10);
            Assert.That(entMan.System<Content.Shared.Storage.EntitySystems.SharedEntityStorageSystem>().Insert(copper, locker));
        });

        Assert.That(await RunUntil(pair, () =>
            fake.Take("planet-diff") is { } d && ((JsonArray) d["cells"]!).OfType<JsonArray>()
                .Any(c => (int) c[0]! == spot.X && (int) c[1]! == spot.Y && (string) c[2]! == "storage"), 20f), "the locker goes over as a storage");

        JsonArray? StoreIn(JsonObject m) => ((JsonArray) m["stores"]!).OfType<JsonArray>()
            .FirstOrDefault(e => (int) e[0]! == spot.X && (int) e[1]! == spot.Y);
        JsonObject? stores = null;
        Assert.That(await RunUntil(pair, () =>
        {
            if (fake.Take("planet-stores") is { } m && StoreIn(m) is { } e && (int?) ((JsonObject) e[3]!)["copper"] == 10)
                stores = m;
            return stores != null;
        }, 20f), "Mindustry should hear of the ten copper inside");
        Assert.That((int) StoreIn(stores!)![2]!, Is.GreaterThan(0), "with room left");

        // Mindustry puts five lead in and takes four copper out.
        fake.Send(new JsonObject
        {
            ["type"] = "planet-store", ["seq"] = 1,
            ["puts"] = new JsonArray(new JsonArray(spot.X, spot.Y, "lead", 5)),
            ["takes"] = new JsonArray(new JsonArray(spot.X, spot.Y, "copper", 4)),
        });
        Assert.That(await RunUntil(pair, () =>
            fake.Take("planet-stores") is { } m && (long) m["seq"]! == 1 && StoreIn(m) is { } e
            && (int?) ((JsonObject) e[3]!)["copper"] == 6 && (int?) ((JsonObject) e[3]!)["lead"] == 5, 20f),
            "the locker should hold six copper and five lead, counted up to that put");

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// Mindustry's items are raw materials SS14's lathes take: copper goes into an autolathe as steel.
    /// </summary>
    [Test]
    public async Task MindustryItemsFeedSs14Lathes()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var (grid, _) = await MakeFloor(pair);

        await server.WaitAssertion(() =>
        {
            var lathe = entMan.SpawnEntity("Autolathe", At(grid, 0, 0));
            entMan.RemoveComponent<Content.Server.Power.Components.ApcPowerReceiverComponent>(lathe);
            var copper = entMan.SpawnEntity("MindustryCopper1", At(grid, 0, 0));
            entMan.System<SharedStackSystem>().SetCount(copper, 8);
            var materials = entMan.System<Content.Shared.Materials.SharedMaterialStorageSystem>();
            var user = entMan.SpawnEntity("MobHuman", At(grid, 0, 0));
            Assert.That(materials.TryInsertMaterialEntity(user, copper, lathe), "the autolathe should take Mindustry copper");
            Assert.That(materials.GetMaterialAmount(lathe, "Steel"), Is.EqualTo(8 * 25));
        });

        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// An SS14 door on the planet works as a Mindustry door: it goes over shut (<c>door</c>), Mindustry asks it open
    /// for its own side (<c>planet-door</c>), the real door opens here and goes back as <c>door-open</c>, and shut again.
    /// </summary>
    [Test]
    public async Task PlanetDoorsOpenForTheirSide()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        EntityUid planet = default;
        await server.WaitPost(() => planet = server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        var full = await RunUntilReceived(pair, fake, "planet", 30f);
        Assert.That(full, Is.Not.Null);
        var cells = ((JsonArray) full!["cells"]!).OfType<JsonArray>().ToList();
        var link = bridge.PlanetLink!.Value;
        var spot = Enumerable.Range(0, 32 * 32).Select(i => (X: i % 32, Y: i / 32))
            .First(p => p.X > 2 && p.Y > 2 && !cells.Any(c => Math.Abs((int) c[0]! - p.X) <= 1 && Math.Abs((int) c[1]! - p.Y) <= 1));

        EntityUid door = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            var at = link.Origin + new Vector2i(spot.X, spot.Y);
            maps.SetTile(planet, grid, at, new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId));
            door = entMan.SpawnEntity("WoodDoor", maps.GridTileToLocal(planet, grid, at));
        });

        async Task<bool> CellBecomes(string kind) => await RunUntil(pair, () =>
            fake.Take("planet-diff") is { } d && ((JsonArray) d["cells"]!).OfType<JsonArray>()
                .Any(c => (int) c[0]! == spot.X && (int) c[1]! == spot.Y && (string) c[2]! == kind), 20f);

        Assert.That(await CellBecomes("door"), "a shut SS14 door goes over shut");

        fake.Send(new JsonObject { ["type"] = "planet-door", ["x"] = spot.X, ["y"] = spot.Y, ["open"] = true });
        Assert.That(await CellBecomes("door-open"), "asked open by Mindustry, the door opens here and goes back open");
        Assert.That(entMan.GetComponent<DoorComponent>(door).State, Is.EqualTo(DoorState.Open));

        fake.Send(new JsonObject { ["type"] = "planet-door", ["x"] = spot.X, ["y"] = spot.Y, ["open"] = false });
        Assert.That(await CellBecomes("door"), "and shut again");

        // Opened by someone here: open there too.
        await server.WaitPost(() => server.System<SharedDoorSystem>().TryOpen(door));
        Assert.That(await CellBecomes("door-open"), "a door opened in SS14 is open in Mindustry");

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// Mindustry's aggressors are the Syndicate and its Sharded NanoTrasen: an aggressor unit stands on the planet as
    /// a Syndicate mob that a NanoTrasen turret shoots (the hits go to the unit), and SS14's crew and Syndicate
    /// agents go to Mindustry on their sides; Mindustry fire on them hurts them here.
    /// </summary>
    [Test]
    public async Task SidesFightOnThePlanet()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        // StarHorizon puts NPCs with no player near to sleep every 2 s; nobody plays here, so the Duo would race it.
        await server.WaitPost(() => server.CfgMan.SetCVar(Content.Shared._Horizon.CCVar.HorizonCCVars.NpcPauseWhenNoPlayersInRange, false));
        EntityUid planet = default;
        await server.WaitPost(() => planet = server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        Assert.That(await RunUntilReceived(pair, fake, "planet", 30f), Is.Not.Null);
        var origin = bridge.PlanetLink!.Value.Origin;

        // Open ground for the fight, laid in SS14: a NanoTrasen Duo with ammo, three tiles from the aggressor.
        EntityUid crew = default, agent = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            var steel = new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId);
            for (var x = 4; x <= 14; x++)
                for (var y = 8; y <= 12; y++)
                {
                    var at = origin + new Vector2i(x, y);
                    maps.SetTile(planet, grid, at, steel);
                    foreach (var e in maps.GetAnchoredEntities(planet, grid, at).ToList())
                        entMan.DeleteEntity(e);
                }

            var duo = entMan.SpawnEntity("MindustryDuo", maps.GridTileToLocal(planet, grid, origin + new Vector2i(7, 10)));
            entMan.System<SharedStackSystem>().SetCount(entMan.SpawnEntity("MindustryGraphite1", maps.GridTileToLocal(planet, grid, origin + new Vector2i(7, 10))), 10);
            entMan.System<SharedStackSystem>().SetCount(entMan.SpawnEntity("MindustryGraphite1", maps.GridTileToLocal(planet, grid, origin + new Vector2i(7, 10))), 30);
            crew = entMan.SpawnEntity("MobHuman", maps.GridTileToLocal(planet, grid, origin + new Vector2i(5, 8)));
        });

        // The planet's own wildlife would draw the Duo's fire (and some of it errors out when it dies, in SS14 itself):
        // only the mobs of this test stay on the planet.
        void ClearWildlife()
        {
            var q = entMan.EntityQueryEnumerator<Content.Shared.Mobs.Components.MobStateComponent, TransformComponent>();
            while (q.MoveNext(out var uid, out _, out var xform))
            {
                if (xform.MapUid == planet && uid != crew && uid != agent && !bridge.UnitMirrors.Values.Contains(uid))
                    entMan.DeleteEntity(uid);
            }
        }

        await server.WaitPost(ClearWildlife);

        // An aggressor (Syndicate) dagger three tiles east of the Duo.
        fake.Send(new JsonObject { ["type"] = "planet-units", ["units"] = new JsonArray(new JsonArray(7, 10f, 10f, "syndicate", "dagger", 0)) });
        Assert.That(await RunUntil(pair, () => bridge.UnitMirrors.ContainsKey(7)), "the aggressor stands on the planet");
        await server.WaitAssertion(() =>
        {
            var mirror = bridge.UnitMirrors[7];
            Assert.That(entMan.System<Content.Shared.NPC.Systems.NpcFactionSystem>().IsMember(mirror, "Syndicate"), "aggressors are the Syndicate");
        });

        // The NanoTrasen turret shoots it; the hits go to the unit in Mindustry.
        JsonObject? hit = null;
        Assert.That(await RunUntil(pair, () =>
        {
            ClearWildlife();
            fake.Send(new JsonObject { ["type"] = "planet-units", ["units"] = new JsonArray(new JsonArray(7, 10f, 10f, "syndicate", "dagger", 0)) });
            if (fake.Take("planet-unit-damage") is { } d && ((JsonArray) d["hits"]!).OfType<JsonArray>().Any(h => (int) h[0]! == 7))
                hit = d;
            return hit != null;
        }, 30f), "the NanoTrasen Duo should shoot the aggressor");

        // A Syndicate agent too, out of the Duo's way now: only which side it is reported on counts.
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            agent = entMan.SpawnEntity("MobHumanSyndicateAgent", maps.GridTileToLocal(planet, grid, origin + new Vector2i(13, 12)));
            entMan.System<SharedGodmodeSystem>().EnableGodmode(agent);
        });

        // SS14's crew and Syndicate agents go to Mindustry on their sides.
        JsonArray? mobs = null;
        Assert.That(await RunUntil(pair, () =>
        {
            if (fake.Take("planet-mobs")?["mobs"] is JsonArray list && list.Count >= 2)
                mobs = list;
            return mobs != null;
        }));
        string crewId = "", agentId = "";
        await server.WaitPost(() =>
        {
            crewId = entMan.GetNetEntity(crew).Id.ToString();
            agentId = entMan.GetNetEntity(agent).Id.ToString();
        });
        var sides = mobs!.OfType<JsonArray>().ToDictionary(m => (string) m[0]!, m => (string) m[3]!);
        Assert.That(sides.GetValueOrDefault(crewId), Is.EqualTo("nt"), "crew are NanoTrasen: Sharded");
        Assert.That(sides.GetValueOrDefault(agentId), Is.EqualTo("syndicate"), "Syndicate agents side with the aggressors");

        // An aggressor's shot on the crewman in Mindustry hurts him here.
        fake.Send(new JsonObject { ["type"] = "planet-mob-damage", ["hits"] = new JsonArray(new JsonArray(crewId, "pierce", 20f)) });
        Assert.That(await RunUntil(pair, () =>
            entMan.GetComponent<DamageableComponent>(crew).Damage.DamageDict.GetValueOrDefault("Piercing") > FixedPoint2.Zero));

        // The unit is gone in Mindustry: gone here.
        fake.Send(new JsonObject { ["type"] = "planet-units", ["units"] = new JsonArray() });
        Assert.That(await RunUntil(pair, () => bridge.UnitMirrors.Count == 0));

        await server.WaitPost(() => server.CfgMan.SetCVar(Content.Shared._Horizon.CCVar.HorizonCCVars.NpcPauseWhenNoPlayersInRange, true));
        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// Effects cross with each game's own graphics: SS14's projectiles and the fire of its explosions go to Mindustry
    /// with their SS14 sprites, and Mindustry's bullets and effects reach SS14 clients, which draw them as
    /// Mindustry does.
    /// </summary>
    [Test]
    public async Task EffectsCrossThePlanet()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true });
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 32));
        EntityUid planet = default;
        await server.WaitPost(() => planet = server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));
        Assert.That(await RunUntilReceived(pair, fake, "planet", 30f), Is.Not.Null);
        var origin = bridge.PlanetLink!.Value.Origin;

        // SS14: a bullet in flight and an explosion on the planet.
        await server.WaitPost(() =>
        {
            var mapId = entMan.GetComponent<MapComponent>(planet).MapId;
            var bulletProto = server.ProtoMan.EnumeratePrototypes<Robust.Shared.Prototypes.EntityPrototype>()
                .First(p => !p.Abstract && p.ID.StartsWith("Bullet") && p.Components.ContainsKey("Projectile"));
            entMan.SpawnEntity(bulletProto.ID, new MapCoordinates(new Vector2(origin.X + 10.5f, origin.Y + 10.5f), mapId));
            entMan.System<Content.Server.Explosion.EntitySystems.ExplosionSystem>().QueueExplosion(
                new MapCoordinates(new Vector2(origin.X + 20.5f, origin.Y + 20.5f), mapId), "Default", 30f, 5f, 10f, null);
        });

        bool bullet = false, fire = false;
        Assert.That(await RunUntil(pair, () =>
        {
            while (fake.Take("planet-fx") is { } fx)
            {
                bullet |= ((JsonArray) fx["items"]!).OfType<JsonArray>().Any(i => ((JsonArray) i[3]!).Count > 0);
                fire |= ((JsonArray) fx["fire"]!).OfType<JsonArray>().Any(f => ((string) f[2]!).Contains("Effects/fire.rsi"));
            }
            return bullet && fire;
        }, 20f), $"Mindustry should get SS14's projectile and explosion fire (projectile {bullet}, fire {fire})");

        // Mindustry: a duo bullet, its muzzle flash, a hit, a blast and a wave effect built from parameters.
        fake.Send(new JsonObject
        {
            ["type"] = "planet-mdfx",
            ["types"] = new JsonObject
            {
                ["7"] = new JsonObject { ["kind"] = "basic", ["sprite"] = "bullet", ["width"] = 7f, ["height"] = 9f, ["front"] = "fff8e8ff", ["back"] = "f9c27aff", ["lifetime"] = 60f },
            },
            ["bullets"] = new JsonArray(new JsonArray(7, 5f, 5f, 90f, 0f, 0.3f, 0.1f, 0f)),
            ["effects"] = new JsonArray(
                new JsonArray("shootSmall", 5f, 4f, 90f, "ffffffff"),
                new JsonArray("hitBulletColor", 5f, 9f, 0f, "f9c27aff"),
                new JsonArray("blastExplosion", 6f, 9f, 0f, "ffffffff"),
                new JsonArray(new JsonObject { ["class"] = "wave", ["lifetime"] = 20f, ["sizeTo"] = 30f, ["colorFrom"] = "ffffffff" }, 6f, 6f, 0f, "ffffffff")),
        });

        var client = pair.Client.System<MindustryPlanetFxSystem>();
        Assert.That(await RunUntil(pair, () => client.Effects.Count >= 4 && client.Bullets.Count == 1, 10f),
            "the client should get Mindustry's bullets and effects");
        Assert.That(client.Types.ContainsKey(7));
        Assert.That(client.Effects.Select(e => e.Effect.Name), Is.SupersetOf(new[] { "shootSmall", "hitBulletColor", "blastExplosion", "class:wave" }));
        Assert.That(client.Effects.All(e => e.Lifetime > 0f), "each has a drawing on this side");

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task MindustryStructuresBecomeProxiesDrawnWithMindustrySprites()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true });
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();
        var (grid, _) = await MakeFloor(pair);

        using var fake = new FakeMindustry();
        _ = fake.AcceptAsync(Token);
        await Enable(pair, $"127.0.0.1:{fake.Port}", Token);
        Assert.That(await RunUntil(pair, () => bridge.Connected));

        await server.WaitPost(() =>
        {
            entMan.SpawnEntity("MindustryRift", At(grid, 0, 0));
            entMan.SpawnEntity("WallSolid", At(grid, 1, -1));   // SS14 holds this tile
        });

        JsonArray Build(int x, int y, string kind, float rot, int size, string key, string file) =>
            new(x, y, kind, rot, size, new JsonArray(new JsonArray(key, file)));

        var sceneMsg = new JsonObject
        {
            ["type"] = "scene", ["w"] = 10, ["h"] = 8,
            ["floors"] = new JsonArray(new JsonArray(0, 0, "md:floor:grass", "grass1.png"), new JsonArray(-3, 0, "md:floor:grass", "grass1.png")),
            ["builds"] = new JsonArray(
                Build(-2, 0, "conveyor", 90, 1, "md:block:conveyor", "conveyor-0-0.png"),   // on SS14's half, facing north
                Build(2, 2, "block", 0, 2, "md:block:kiln", "kiln.png"),                    // 2x2
                Build(1, -1, "wall", 0, 1, "md:block:copper-wall", "copper-wall.png")),     // tile SS14 holds
        };
        fake.Send(sceneMsg);

        Assert.That(await RunUntil(pair, () => OnTile(entMan, "MindustryRiftConveyor", -2, 0).Count == 1
                                              && OnTile(entMan, "MindustryRiftBlock", 2, 2).Count == 1),
            "Mindustry structures should get proxies, on SS14's half too");
        await server.WaitAssertion(() =>
        {
            var belt = OnTile(entMan, "MindustryRiftConveyor", -2, 0).Single();
            Assert.That(MindustryBridgeSystem.ToMindustryRotation(entMan.GetComponent<TransformComponent>(belt).LocalRotation), Is.EqualTo(1),
                "a Mindustry conveyor facing north carries things north here");
            // 2x2 at (2, 2): Mindustry covers (2..3, 2..3); one main proxy, three solid parts.
            var parts = new[] { (3, 2), (2, 3), (3, 3) }.Sum(t => OnTile(entMan, "MindustryRiftBlock", t.Item1, t.Item2).Count);
            Assert.That(parts, Is.EqualTo(3));
            Assert.That(OnTile(entMan, "MindustryRiftBlock", 1, -1), Is.Empty, "SS14's own wall keeps its tile");
        });

        // SS14 asks Mindustry for the sprites; once they arrive the client draws the proxy with them.
        var asked = new HashSet<string>();
        Assert.That(await RunUntil(pair, () =>
        {
            while (fake.Take("sprite-request") is { } r)
                asked.Add((string) r["key"]!);
            return asked.Contains("md:block:conveyor") && asked.Contains("md:floor:grass");
        }), "SS14 should ask for the Mindustry sprites it has to draw");

        fake.Send(new JsonObject
        {
            ["type"] = "sprite-file", ["key"] = "md:block:conveyor", ["name"] = "conveyor-0-0.png", ["index"] = 0, ["count"] = 1,
            ["data"] = Convert.ToBase64String(TestPng(120, 120, 130)),
        });
        fake.Send(new JsonObject
        {
            ["type"] = "sprite-file", ["key"] = "md:floor:grass", ["name"] = "grass1.png", ["index"] = 0, ["count"] = 1,
            ["data"] = Convert.ToBase64String(TestPng(60, 160, 60)),
        });
        fake.Send(sceneMsg);

        var visuals = pair.Client.System<MindustryRiftProxyVisualsSystem>();
        var overlay = pair.Client.System<MindustryRiftOverlaySystem>();
        var drawn = false;
        for (var tries = 0; tries < 80 && !drawn; tries++)
        {
            await pair.RunTicksSync(5);
            await pair.Client.WaitPost(() =>
            {
                var cq = pair.Client.EntMan.EntityQueryEnumerator<MindustryRiftProxyComponent>();
                while (cq.MoveNext(out var uid, out var comp))
                {
                    if (comp.Key == "md:block:conveyor" && visuals.IsDrawn(uid))
                        drawn = true;
                }
            });
        }
        Assert.That(drawn, "the SS14 client draws the Mindustry conveyor with Mindustry's sprite");

        // The SS14 conveyor's own visualizer must not bring its sprite back over the Mindustry one.
        await pair.RunTicksSync(30);
        await pair.Client.WaitAssertion(() =>
        {
            var cq = pair.Client.EntMan.EntityQueryEnumerator<MindustryRiftProxyComponent, SpriteComponent>();
            while (cq.MoveNext(out _, out var comp, out var sprite))
            {
                if (comp.Key != "md:block:conveyor")
                    continue;
                var visible = sprite.AllLayers.Where(l => l.Visible).ToList();
                Assert.That(visible, Has.Count.EqualTo(1), "only the Mindustry layer shows on a conveyor proxy");
                Assert.That(visible[0].RsiState.Name, Is.Null, "and it is a texture, not an SS14 RSI state");
            }
        });

        // Items riding the Mindustry conveyor reach the client.
        var overlayRift = default(NetEntity);
        await pair.Client.WaitPost(() => overlayRift = overlay.Scene!.Rift);
        fake.Send(new JsonObject
        {
            ["type"] = "belts",
            ["items"] = new JsonArray(new JsonArray(-2f, 0.25f, "md:region:item-copper", "item-copper.png")),
        });
        var belted = false;
        for (var tries = 0; tries < 40 && !belted; tries++)
        {
            await pair.RunTicksSync(5);
            await pair.Client.WaitPost(() => belted = overlay.Belts is { } b && b.Rift == overlayRift
                && b.Items.Any(i => i.Key == "md:region:item-copper" && MathHelper.CloseTo(i.Y, 0.25f)));
        }
        Assert.That(belted, "items on Mindustry conveyors are drawn on the SS14 side");

        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(overlay.Scene, Is.Not.Null);
            Assert.That(overlay.Scene!.Floors.Select(f => (int) f.X), Is.EquivalentTo(new[] { 0 }),
                "only Mindustry's own (east) half of its floor is drawn");
        });

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// End to end on the planet with a real Mindustry server (same HORIZON_MINDUSTRY_E2E as below): SS14 copper on an
    /// SS14 belt goes into a Mindustry container, a Mindustry unloader and belt carry it out onto SS14's ground, and
    /// an SS14 autolathe takes it as steel.
    /// </summary>
    [Test]
    public async Task RealMindustryPlanetItemChain()
    {
        var spec = Environment.GetEnvironmentVariable("HORIZON_MINDUSTRY_E2E");
        if (string.IsNullOrEmpty(spec))
            Assert.Ignore("Set HORIZON_MINDUSTRY_E2E to run against a real Mindustry server.");

        var parts = spec!.Split(';');
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();

        await server.WaitPost(() => server.CfgMan.SetCVar(MindustryBridgeCVars.PlanetSize, 48));
        EntityUid planet = default;
        await server.WaitPost(() => planet = server.System<Content.Server._Horizon.Planet.PlanetSystem>().SpawnPlanet("Grasslands"));

        await Enable(pair, parts[0], parts[1]);
        Assert.That(await RunUntil(pair, () => bridge.Connected, 20f), "Should connect to the real Mindustry server");
        Assert.That(await RunUntil(pair, () => bridge.PlanetLink != null, 30f), "SS14 should send its planet");
        var link = bridge.PlanetLink!.Value;
        await pair.RunTicksSync(Ticks(pair, 5f)); // Mindustry builds the planet map

        // A strip cleared for it: SS14 belt at x-1, Mindustry container (2x2) at x, unloader at x+2, belt at x+3,
        // ground at x+4.
        var spot = (X: 8, Y: 12);
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            var from = link.Origin + new Vector2i(spot.X - 2, spot.Y - 1);
            entMan.System<Content.Server.Parallax.BiomeSystem>().ReserveTiles(planet,
                new Box2(from, from + new Vector2i(9, 4)).Enlarged(-0.1f), new List<(Vector2i, Tile)>());
            for (var dx = -2; dx <= 6; dx++)
                for (var dy = -1; dy <= 2; dy++)
                    foreach (var thing in maps.GetAnchoredEntities(planet, grid, link.Origin + new Vector2i(spot.X + dx, spot.Y + dy)).ToList())
                        entMan.DeleteEntity(thing);
        });
        await pair.RunTicksSync(Ticks(pair, 2f)); // Mindustry hears the strip is clear

        EntityUid belt = default;
        await server.WaitPost(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            var steel = new Tile(server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId);
            for (var dx = -2; dx <= 6; dx++)
                for (var dy = -1; dy <= 2; dy++)
                    maps.SetTile(planet, grid, link.Origin + new Vector2i(spot.X + dx, spot.Y + dy), steel);
            belt = entMan.SpawnEntity("ConveyorBelt", maps.GridTileToLocal(planet, grid, link.Origin + new Vector2i(spot.X - 1, spot.Y)));
            entMan.System<SharedTransformSystem>().SetLocalRotation(belt, Angle.FromDegrees(90));
            var conveyor = entMan.GetComponent<Content.Shared.Conveyor.ConveyorComponent>(belt);
            conveyor.State = Content.Shared.Conveyor.ConveyorState.Forward;
            conveyor.Powered = true;
            var (pos, rot) = entMan.System<SharedTransformSystem>().GetWorldPositionRotation(belt);
            Assert.That((pos + rot.ToWorldVec() - (Vector2) link.Origin).X, Is.EqualTo(spot.X + 0.5f).Within(0.1f), "the belt runs east");
        });

        await File.AppendAllTextAsync(parts[2],
            $"js Vars.world.tile({spot.X},{spot.Y}).setNet(Blocks.container, Team.sharded, 0); " +
            $"Vars.world.tile({spot.X + 2},{spot.Y}).setNet(Blocks.unloader, Team.sharded, 0); " +
            $"Vars.world.tile({spot.X + 2},{spot.Y}).build.configure(Items.copper); " +
            $"Vars.world.tile({spot.X + 3},{spot.Y}).setNet(Blocks.conveyor, Team.sharded, 0); \"chain placed\"\n");
        Assert.That(await RunUntil(pair, () => bridge.PlanetProxies.ContainsKey(link.Origin + new Vector2i(spot.X, spot.Y)), 20f),
            "the Mindustry container stands on the planet in SS14");

        await server.WaitPost(() =>
            entMan.System<SharedStackSystem>().SetCount(entMan.SpawnEntity("MindustryCopper1", entMan.GetComponent<TransformComponent>(belt).Coordinates), 10));

        // Out on the ground at x+4: copper that went through Mindustry.
        var ground = link.Origin + new Vector2i(spot.X + 4, spot.Y);
        List<EntityUid> landed = new();
        Assert.That(await RunUntil(pair, () =>
        {
            landed.Clear();
            var q = entMan.EntityQueryEnumerator<StackComponent, TransformComponent>();
            while (q.MoveNext(out var uid, out var st, out var xf))
            {
                if (st.StackTypeId != "MindustryCopper" || xf.MapUid != planet || xf.ParentUid != xf.GridUid)
                    continue;
                var p = entMan.System<SharedTransformSystem>().GetWorldPosition(xf);
                if ((int) MathF.Floor(p.X) == ground.X && (int) MathF.Floor(p.Y) == ground.Y)
                    landed.Add(uid);
            }
            return landed.Count >= 5;
        }, 60f), "copper should come out of Mindustry onto SS14's ground");

        await server.WaitAssertion(() =>
        {
            var maps = entMan.System<SharedMapSystem>();
            var grid = entMan.GetComponent<MapGridComponent>(planet);
            var lathe = entMan.SpawnEntity("Autolathe", maps.GridTileToLocal(planet, grid, link.Origin + new Vector2i(spot.X + 5, spot.Y + 2)));
            entMan.RemoveComponent<Content.Server.Power.Components.ApcPowerReceiverComponent>(lathe);
            var user = entMan.SpawnEntity("MobHuman", maps.GridTileToLocal(planet, grid, ground));
            var materials = entMan.System<Content.Shared.Materials.SharedMaterialStorageSystem>();
            foreach (var copper in landed)
                Assert.That(materials.TryInsertMaterialEntity(user, copper, lathe));
            Assert.That(materials.GetMaterialAmount(lathe, "Steel"), Is.EqualTo(landed.Count * 25));
        });

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// End to end with a real Mindustry dedicated server running the horizon-bridge mod and a map.
    /// HORIZON_MINDUSTRY_E2E = "host:port;token;FIFO piped into the Mindustry server console[;Mindustry server log]".
    /// </summary>
    [Test]
    public async Task RealMindustryRoundTrip()
    {
        var spec = Environment.GetEnvironmentVariable("HORIZON_MINDUSTRY_E2E");
        if (string.IsNullOrEmpty(spec))
            Assert.Ignore("Set HORIZON_MINDUSTRY_E2E to run against a real Mindustry server.");

        var parts = spec!.Split(';');
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entMan = server.EntMan;
        var bridge = server.System<MindustryBridgeSystem>();
        var (grid, _) = await MakeFloor(pair);

        await Enable(pair, parts[0], parts[1]);
        Assert.That(await RunUntil(pair, () => bridge.Connected, 20f), "Should connect to the real Mindustry server");
        Assert.That(await RunUntil(pair, () => bridge.CoreItems != null, 15f), "Mindustry should report its core");

        var copperBefore = 0;
        await server.WaitPost(() =>
        {
            copperBefore = bridge.CoreItems!.GetValueOrDefault("copper");
            SpawnMachine(entMan, "MindustryBridgeTransmitter", At(grid, 0, 0));
            SpawnMachine(entMan, "MindustryBridgeReceiver", At(grid, 1, 1));
            entMan.System<SharedStackSystem>().SetCount(entMan.SpawnEntity("MindustryCopper1", At(grid, 0, 0)), 7);
        });

        Assert.That(await RunUntil(pair, () => bridge.CoreItems?.GetValueOrDefault("copper") == copperBefore + 7, 20f),
            "7 copper from SS14 should land in the Mindustry core");
        await server.WaitAssertion(() => Assert.That(bridge.PendingUnits, Is.EqualTo(0)));

        // Mindustry → SS14, through the mod's admin command that ships items like an uplink does.
        await File.AppendAllTextAsync(parts[2], "horizonbridge send lead:4\n");
        Assert.That(await RunUntil(pair, () => CountOnTile(entMan, grid, 1, 0, "MindustryLead") == 4, 20f),
            "4 lead from Mindustry should drop out of the receiver");

        // Mindustry → SS14 through the real uplink block: a copper source and a conveyor east of the core feed it.
        await File.AppendAllTextAsync(parts[2],
            "js var c = Vars.state.rules.defaultTeam.core(); var x = c.tile.x + 3, y = c.tile.y; " +
            "Vars.world.tile(x + 4, y).setNet(Blocks.itemSource, Team.sharded, 0); Vars.world.tile(x + 4, y).build.configure(Items.copper); " +
            "for (var i = 1; i <= 3; i++) Vars.world.tile(x + i, y).setNet(Blocks.conveyor, Team.sharded, 2); " +
            "Vars.world.tile(x, y).setNet(Vars.content.block(\"horizon-bridge-ss14-uplink\"), Team.sharded, 0); \"uplink placed\"\n");
        Assert.That(await RunUntil(pair, () => CountOnTile(entMan, grid, 1, 0, "MindustryCopper") > 0, 30f),
            "Copper fed into the Mindustry uplink by a conveyor should drop out of the receiver");

        // Sprites: SS14 asks for Mindustry's conveyor (all its regions, from the Mindustry jar on that machine)...
        await server.WaitPost(() => bridge.RequestMindustrySprite("md:block:conveyor"));
        Assert.That(await RunUntil(pair, () => bridge.GetMindustryBundle("md:block:conveyor") is { } c
                && c.ContainsKey("conveyor-0-0.png") && c.Keys.Count(k => k.StartsWith("conveyor-0-")) >= 2, 30f),
            "SS14 should get the conveyor's sprite regions, animation frames included, from the real Mindustry");

        // ...and Mindustry asks SS14 for the solid wall RSI.
        await File.AppendAllTextAsync(parts[2],
            "horizonbridge request ss14:rsi:Structures/Walls/solid.rsi\n");
        if (parts.Length > 3)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            var seen = false;
            while (!seen && DateTime.UtcNow < deadline)
            {
                await pair.RunTicksSync(Ticks(pair, 1f));
                await File.AppendAllTextAsync(parts[2], "horizonbridge sprites\n");
                await Task.Delay(500);
                seen = File.ReadLines(parts[3]).Any(l => l.Contains("ss14:rsi:Structures/Walls/solid.rsi"));
            }
            Assert.That(seen, "Mindustry should get the SS14 wall RSI");
        }


        await Disable(pair);
        await pair.CleanReturnAsync();
    }
}
