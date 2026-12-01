#nullable enable
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using Content.Server._Horizon.MindustryBridge;
using Content.Shared._Horizon.CCVar;
using Content.Shared.Stacks;
using Robust.Shared.Maths;
using Robust.Shared.Map;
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
            pair.Server.CfgMan.SetCVar(HorizonCCVars.MindustryBridgeToken, token);
            pair.Server.CfgMan.SetCVar(HorizonCCVars.MindustryBridgeAddress, address);
            pair.Server.CfgMan.SetCVar(HorizonCCVars.MindustryBridgeEnabled, true);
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

    private static async Task<JsonObject?> RunUntilReceived(Pair.TestPair pair, FakeMindustry fake, string type, float seconds = 10f)
    {
        JsonObject? got = null;
        await RunUntil(pair, () => (got = fake.Take(type)) != null, seconds);
        return got;
    }

    private static async Task Disable(Pair.TestPair pair)
    {
        await pair.Server.WaitPost(() => pair.Server.CfgMan.SetCVar(HorizonCCVars.MindustryBridgeEnabled, false));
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

    [Test]
    public async Task RiftSendsSs14StructuresAndPeople()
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
            var belt = entMan.SpawnEntity("ConveyorBelt", At(grid, 1, 0));
            entMan.System<SharedTransformSystem>().SetLocalRotation(belt, Angle.FromDegrees(90)); // east
            entMan.SpawnEntity("WallSolid", At(grid, -1, 1));
            entMan.SpawnEntity("MobHuman", At(grid, 0, -1));
        });

        JsonObject? rift = null;
        Assert.That(await RunUntil(pair, () =>
        {
            var got = fake.Take("rift");
            if (got != null && got["tiles"] is JsonArray t && t.Count >= 2)
                rift = got;
            return rift != null;
        }), "Mindustry should get the structures built in the rift");

        var tiles = ((JsonArray) rift!["tiles"]!).OfType<JsonObject>().ToList();
        Assert.That(tiles, Has.Count.EqualTo(2), "only the conveyor and the wall, not the rift itself");
        var conveyor = tiles.Single(t => (string?) t["kind"] == "conveyor");
        Assert.That(((int) conveyor["x"]!, (int) conveyor["y"]!, (int) conveyor["rot"]!), Is.EqualTo((1, 0, 0)));
        var wall = tiles.Single(t => (string?) t["kind"] == "wall");
        Assert.That(((int) wall["x"]!, (int) wall["y"]!), Is.EqualTo((-1, 1)));

        JsonObject? person = null;
        Assert.That(await RunUntil(pair, () =>
        {
            if (fake.Take("players")?["list"] is JsonArray list && list.Count > 0)
                person = (JsonObject) list[0]!;
            return person != null;
        }), "Mindustry should get the person standing in the rift");
        Assert.That((float) person!["x"]!, Is.EqualTo(0f).Within(0.05f));
        Assert.That((float) person["y"]!, Is.EqualTo(-1f).Within(0.05f));

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RiftPlacesProxiesForMindustryStructures()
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
            // SS14's own conveyor holds (2, 0); Mindustry's wall there stays in Mindustry.
            entMan.SpawnEntity("ConveyorBelt", At(grid, 2, 0));
        });

        JsonObject Snapshot(params (int X, int Y, string Kind, int Rot)[] tiles) => new()
        {
            ["type"] = "rift", ["radius"] = 6,
            ["tiles"] = new JsonArray(tiles.Select(t => (JsonNode) new JsonObject
                { ["x"] = t.X, ["y"] = t.Y, ["kind"] = t.Kind, ["rot"] = t.Rot }).ToArray()),
        };

        var full = Snapshot((1, 0, "conveyor", 1), (-1, -1, "wall", 0), (1, 1, "block", 0), (2, 0, "wall", 0));
        fake.Send(full);

        Assert.That(await RunUntil(pair, () =>
            OnTile(entMan, "MindustryRiftConveyor", 1, 0).Count == 1
            && OnTile(entMan, "MindustryRiftWall", -1, -1).Count == 1
            && OnTile(entMan, "MindustryRiftBlock", 1, 1).Count == 1), "Proxies should appear on the matching tiles");

        EntityUid wallProxy = default;
        await server.WaitAssertion(() =>
        {
            var belt = OnTile(entMan, "MindustryRiftConveyor", 1, 0).Single();
            Assert.That(MindustryBridgeSystem.ToMindustryRotation(entMan.GetComponent<TransformComponent>(belt).LocalRotation), Is.EqualTo(1),
                "A Mindustry conveyor facing north stays facing north");
            Assert.That(OnTile(entMan, "MindustryRiftWall", 2, 0), Is.Empty, "SS14's own structure keeps its tile");
            wallProxy = OnTile(entMan, "MindustryRiftWall", -1, -1).Single();
        });

        // Someone takes the proxy wall down: it comes back while Mindustry's wall stands.
        await server.WaitPost(() => entMan.DeleteEntity(wallProxy));
        fake.Send(full);
        Assert.That(await RunUntil(pair, () => OnTile(entMan, "MindustryRiftWall", -1, -1).Count == 1),
            "A removed proxy is put back by the next snapshot");

        // Mindustry removes the block: its proxy goes too.
        fake.Send(Snapshot((1, 0, "conveyor", 1), (-1, -1, "wall", 0)));
        Assert.That(await RunUntil(pair, () => OnTile(entMan, "MindustryRiftBlock", 1, 1).Count == 0));

        // Proxies never echo back to Mindustry as SS14 structures.
        JsonObject? ours = null;
        await RunUntil(pair, () => (ours = fake.Take("rift")) != null);
        var echoed = ((JsonArray) ours!["tiles"]!).OfType<JsonObject>().ToList();
        Assert.That(echoed.Select(t => ((int) t["x"]!, (int) t["y"]!)), Is.EquivalentTo(new[] { (2, 0) }),
            "SS14 reports only its own conveyor");

        await Disable(pair);
        await server.WaitAssertion(() =>
            Assert.That(OnTile(entMan, "MindustryRiftConveyor", 1, 0), Is.Empty, "Proxies go away with the bridge"));
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task MindustryPlayersAppearAsHolograms()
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

        var players = new JsonObject
        {
            ["type"] = "players",
            ["list"] = new JsonArray(new JsonObject { ["id"] = "7", ["name"] = "alpha-pilot", ["x"] = 1.0, ["y"] = -1.0 }),
        };
        fake.Send(players);
        Assert.That(await RunUntil(pair, () => OnTile(entMan, MindustryBridgeSystem.MirrorPrototype, 1, -1).Count == 1),
            "The Mindustry drone should appear one tile east and one south of the rift");
        await server.WaitAssertion(() =>
        {
            var mirror = OnTile(entMan, MindustryBridgeSystem.MirrorPrototype, 1, -1).Single();
            Assert.That(entMan.GetComponent<MetaDataComponent>(mirror).EntityName, Does.Contain("alpha-pilot"));
        });

        fake.Send(new JsonObject { ["type"] = "players", ["list"] = new JsonArray() });
        Assert.That(await RunUntil(pair, () => OnTile(entMan, MindustryBridgeSystem.MirrorPrototype, 1, -1).Count == 0),
            "The hologram goes when the player leaves the rift");

        await Disable(pair);
        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// End to end with a real Mindustry dedicated server running the horizon-bridge mod and a map.
    /// HORIZON_MINDUSTRY_E2E = "host:port;token;FIFO piped into the Mindustry server console;Mindustry server log file".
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

        // The rift: SS14 rift at (0, -2), Mindustry rift 6 tiles west of the core.
        await server.WaitPost(() =>
        {
            entMan.SpawnEntity("MindustryRift", At(grid, 0, -2));
            entMan.SpawnEntity("WallSolid", At(grid, 0, -3));       // rift offset (0, -1)
            entMan.SpawnEntity("MobHuman", At(grid, 0, -1));        // rift offset (0, 1)
        });
        await File.AppendAllTextAsync(parts[2],
            """js var c = Vars.state.rules.defaultTeam.core(); var rx = c.tile.x - 6, ry = c.tile.y; Vars.world.tile(rx, ry).setNet(Vars.content.block("horizon-bridge-ss14-rift"), Team.sharded, 0); Vars.world.tile(rx - 2, ry).setNet(Blocks.conveyor, Team.sharded, 1); "rift placed" """ + "\n");

        // Mindustry's conveyor (offset (-2, 0), facing north) shows in SS14.
        Assert.That(await RunUntil(pair, () => OnTile(entMan, "MindustryRiftConveyor", -2, -2).Count == 1, 20f),
            "A conveyor built in the Mindustry rift should appear in SS14");
        await server.WaitAssertion(() => Assert.That(MindustryBridgeSystem.ToMindustryRotation(
            entMan.GetComponent<TransformComponent>(OnTile(entMan, "MindustryRiftConveyor", -2, -2).Single()).LocalRotation), Is.EqualTo(1)));

        // SS14's wall and person show in Mindustry: ask the server and read its log.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        var seen = false;
        while (!seen && DateTime.UtcNow < deadline)
        {
            await File.AppendAllTextAsync(parts[2],
                """js var c = Vars.state.rules.defaultTeam.core(); "RIFTCHECK " + Vars.world.tile(c.tile.x - 6, c.tile.y - 1).block().name + " humans=" + Groups.unit.count(function(u){ return u.type.name == "horizon-bridge-ss14-human" }) """ + "\n");
            await pair.RunTicksSync(Ticks(pair, 1f));
            seen = File.ReadLines(parts[3]).Any(l => l.Contains("RIFTCHECK copper-wall humans=1"));
        }
        Assert.That(seen, "Mindustry should show the SS14 wall as a copper wall and the SS14 person as a hologram unit");

        await Disable(pair);
        await pair.CleanReturnAsync();
    }
}
