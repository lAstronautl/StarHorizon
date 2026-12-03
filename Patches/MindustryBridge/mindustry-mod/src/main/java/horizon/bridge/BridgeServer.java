package horizon.bridge;

import arc.Core;
import arc.math.geom.Point2;
import arc.math.geom.Vec2;
import arc.util.Log;
import arc.util.Strings;
import arc.util.serialization.Jval;
import mindustry.Vars;
import mindustry.content.Blocks;
import mindustry.game.Team;
import mindustry.gen.Building;
import mindustry.gen.Call;
import mindustry.gen.Player;
import mindustry.gen.Groups;
import mindustry.gen.Unit;
import mindustry.type.Item;
import mindustry.type.ItemStack;
import mindustry.world.Block;
import mindustry.world.Tile;
import mindustry.world.blocks.defense.Wall;
import mindustry.world.blocks.distribution.Conveyor;
import mindustry.world.blocks.storage.CoreBlock.CoreBuild;

import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.util.*;

/**
 * The Mindustry side of the Horizon bridge (see CONTRACT.md in StarHorizon): listens on 127.0.0.1 for one SS14 server,
 * puts the items SS14 sends into the default team's core, and sends what the SS14 uplink blocks take in.
 * Socket reading runs on its own thread; every message is handled on the game thread via {@code Core.app.post}.
 */
public class BridgeServer{
    public static final String PROTOCOL = "horizon-mindustry-bridge";
    public static final int VERSION = 2;
    public static final int MAX_UNACKED = 64;
    private static final long PING_MS = 5000, DEAD_MS = 15000, HELLO_MS = 5000, NACK_RETRY_MS = 2000;
    private static final int MAX_LINE = 4 * 1024 * 1024, SEEN_CAPACITY = 4096;

    private final int port;
    private final String token;
    private final String session = UUID.randomUUID().toString();

    private ServerSocket listener;
    private volatile Socket socket;
    private volatile Writer writer;
    private volatile long lastReceived, connectedAt, lastPing;
    private boolean handshaken;
    private String peerSession;

    private long nextId = 1;
    private final Map<Long, Shipment> unacked = new LinkedHashMap<>();
    private final List<Shipment> toSend = new ArrayList<>();
    /** Items taken in by uplinks and not yet packed into a shipment. */
    private final Map<String, Integer> buffered = new LinkedHashMap<>();

    /** Mindustry's own sprites, read from a client jar; null if none was configured. */
    public MindustrySprites sprites;

    /** Complete SS14 sprite sets (all files, base64) with their hash, kept for Mindustry clients. */
    private final Map<String, String[]> ss14Hashes = new HashMap<>();
    private final Map<String, Map<String, String>> ss14Bundles = new HashMap<>();
    private final Map<String, Map<String, String>> ss14Incoming = new HashMap<>();
    private final Map<String, Integer> ss14IncomingCount = new HashMap<>();
    private final Set<String> ss14Requested = new HashSet<>();

    /** Packets to Mindustry clients carry at most this many characters of base64 each. */
    private static final int CHUNK = 12000; // as PACKET_CHARS: base64 hardly compresses, so a part must fit the client's buffer as is

    private final Set<Long> seen = new HashSet<>();
    private final ArrayDeque<Long> seenOrder = new ArrayDeque<>();

    /** Loose SS14 things in the rift from the last scene: [id, x, y, layers]. */
    private Jval loose;
    /** Drones waiting for an SS14 thing they asked for: request id -> player. */
    private final Map<Long, Pick> picks = new HashMap<>();
    private long nextPick = 1;

    static final class Shipment{
        final long id;
        final String item;
        final int amount;
        long notBefore;

        Shipment(long id, String item, int amount){
            this.id = id;
            this.item = item;
            this.amount = amount;
        }
    }

    /** The SS14 planet as this server's map. */
    public final PlanetLink planet = new PlanetLink(this);
    /** Mindustry's bullets and effects for SS14. */
    public final FxLink fx = new FxLink(this);

    public BridgeServer(int port, String token){
        this.port = port;
        this.token = token;
    }

    public void start(){
        Thread thread = new Thread(this::acceptLoop, "horizon-bridge");
        thread.setDaemon(true);
        thread.start();
    }

    public boolean connected(){
        return handshaken && socket != null;
    }

    /** Units waiting in uplinks, unsent or unacknowledged. Uplinks stop accepting when this is too high. */
    public int pendingUnits(){
        int total = 0;
        for(int v : buffered.values()) total += v;
        for(Shipment s : unacked.values()) total += s.amount;
        for(Shipment s : toSend) total += s.amount;
        return total;
    }

    /** Called by uplinks on the game thread. */
    public void offer(Item item){
        buffered.merge(item.name, 1, Integer::sum);
    }

    // ---- network thread ----

    private void acceptLoop(){
        try{
            listener = new ServerSocket(port, 1, InetAddress.getLoopbackAddress());
            Log.info("[horizon-bridge] Listening on 127.0.0.1:@", port);
        }catch(IOException e){
            Log.err("[horizon-bridge] Cannot listen on port @: @", port, e.getMessage());
            return;
        }

        while(true){
            try{
                Socket s = listener.accept();
                s.setTcpNoDelay(true);
                if(socket != null){
                    // One SS14 server at a time; a new connection replaces the old one.
                    Core.app.post(() -> disconnect("replaced by a new connection"));
                }
                serve(s);
            }catch(IOException e){
                Log.err("[horizon-bridge] Accept failed: @", e.getMessage());
            }
        }
    }

    private void serve(Socket s){
        try{
            Writer w = new BufferedWriter(new OutputStreamWriter(s.getOutputStream(), StandardCharsets.UTF_8));
            Core.app.post(() -> {
                socket = s;
                writer = w;
                handshaken = false;
                connectedAt = lastReceived = System.currentTimeMillis();
                send(Json.object("type", "hello", "proto", PROTOCOL, "version", VERSION, "side", "mindustry",
                    "session", session, "token", token));
            });

            BufferedReader in = new BufferedReader(new InputStreamReader(s.getInputStream(), StandardCharsets.UTF_8));
            StringBuilder line = new StringBuilder();
            int c;
            while((c = in.read()) != -1){
                if(c != '\n'){
                    line.append((char)c);
                    if(line.length() > MAX_LINE){
                        Core.app.post(() -> disconnect("line too long"));
                        return;
                    }
                    continue;
                }
                String text = line.toString().trim();
                line.setLength(0);
                if(text.isEmpty()) continue;
                lastReceived = System.currentTimeMillis();
                Core.app.post(() -> handle(s, text));
            }
            Core.app.post(() -> { if(socket == s) disconnect("closed by SS14"); });
        }catch(IOException e){
            Core.app.post(() -> { if(socket == s) disconnect(e.getMessage()); });
        }
    }

    // ---- game thread ----

    private void handle(Socket from, String text){
        if(from != socket) return;

        Jval msg;
        try{
            msg = Jval.read(text);
        }catch(Exception e){
            disconnect("not JSON");
            return;
        }
        if(!msg.isObject()){
            disconnect("not a JSON object");
            return;
        }

        String type = msg.getString("type", "");
        if(!handshaken){
            if(!type.equals("hello") || !checkHello(msg)) disconnect("bad handshake");
            return;
        }

        switch(type){
            case "items": incoming(msg); break;
            case "ack": {
                Shipment s = unacked.remove(msg.getLong("id", -1));
                // A parcel shipped through an uplink is in SS14 now.
                if(s != null) freeParcel(RiftContent.parcelSlot(Vars.content.item(s.item)));
                break;
            }
            case "nack": {
                Shipment s = unacked.remove(msg.getLong("id", -1));
                if(s != null){
                    s.notBefore = System.currentTimeMillis() + NACK_RETRY_MS;
                    toSend.add(s);
                }
                break;
            }
            case "status": send(Json.object("type", "status", "core", coreItems())); break;
            case "scene": handleScene(msg); break;
            case "take": handleTake(msg); break;
            case "planet": planet.handleFull(msg); break;
            case "planet-diff": planet.handleDiff(msg); break;
            case "planet-mobs": planet.handleMobs(msg); break;
            case "planet-loose": planet.handleLoose(msg); break;
            case "planet-stores": planet.handleStores(msg); break;
            case "planet-machines": planet.handleMachines(msg); break;
            case "planet-fx": handlePlanetFx(msg); break;
            case "planet-unit-damage": planet.handleUnitDamage(msg); break;
            case "planet-unit-status": planet.handleUnitStatus(msg); break;
            case "planet-building-damage": planet.handleBuildingDamage(msg); break;
            case "planet-health": planet.handleHealth(msg); break;
            case "planet-power-move": planet.handlePowerMove(msg); break;
            case "chat": handleChat(msg); break;
            case "planet-liquid-move": planet.handleLiquidMove(msg); break;
            case "put": handlePut(msg); break;
            case "deconstruct": handleDeconstruct(msg); break;
            case "repair": handleRepair(msg); break;
            case "door": handleDoor(msg); break;
            case "inspect": handleInspect(msg); break;
            case "ss14-panel": planet.handlePanel(msg); break;
            case "configure": handleConfigure(msg); break;
            case "picked": handlePicked(msg); break;
            case "damage": handleDamage(msg.get("hits")); break;
            case "players": handlePeople(msg.get("list")); break;
            case "sprite-request": sendBundle(msg.getString("key", "")); break;
            case "sprite-file": handleSpriteFile(msg); break;
            case "ping": send(Json.object("type", "pong")); break;
            case "pong": break;
            default: Log.warn("[horizon-bridge] Unknown message '@'", type);
        }
    }

    private boolean checkHello(Jval hello){
        if(!PROTOCOL.equals(hello.getString("proto", ""))) return false;
        if(hello.getInt("version", -1) != VERSION){
            Log.err("[horizon-bridge] Protocol version @ differs from ours (@)", hello.getInt("version", -1), VERSION);
            return false;
        }
        if(!token.equals(hello.getString("token", ""))){
            Log.err("[horizon-bridge] Token mismatch");
            return false;
        }
        String peer = hello.getString("session", null);
        if(peer == null) return false;
        if(!peer.equals(peerSession)){
            seen.clear();
            seenOrder.clear();
            peerSession = peer;
        }
        handshaken = true;
        lastPing = System.currentTimeMillis();
        Log.info("[horizon-bridge] SS14 connected");
        return true;
    }

    private void incoming(Jval msg){
        long id = msg.getLong("id", -1);
        if(id < 0) return;
        if(seen.contains(id)){
            send(Json.object("type", "ack", "id", id));
            return;
        }

        Item item = Vars.content.item(msg.getString("item", ""));
        int amount = msg.getInt("amount", 0);
        if(item == null || amount <= 0){
            send(Json.object("type", "nack", "id", id, "reason", "unknown_item"));
            return;
        }

        CoreBuild core = Vars.state.isGame() ? Vars.state.rules.defaultTeam.core() : null;
        if(core == null){
            send(Json.object("type", "nack", "id", id, "reason", "no_core"));
            return;
        }
        if(core.items.get(item) + amount > core.storageCapacity){
            send(Json.object("type", "nack", "id", id, "reason", "core_full"));
            return;
        }

        core.items.add(item, amount);
        seen.add(id);
        seenOrder.add(id);
        while(seenOrder.size() > SEEN_CAPACITY) seen.remove(seenOrder.poll());
        send(Json.object("type", "ack", "id", id));
    }

    private Map<String, Object> coreItems(){
        Map<String, Object> out = new LinkedHashMap<>();
        CoreBuild core = Vars.state.isGame() ? Vars.state.rules.defaultTeam.core() : null;
        if(core == null) return out;
        core.items.each((item, amount) -> { if(amount > 0) out.put(item.name, amount); });
        return out;
    }

    /** Runs every half second on the game thread. */
    public void tick(){
        planet.sendBuilds();
        if(socket == null) return;
        long now = System.currentTimeMillis();

        if(!handshaken){
            if(now - connectedAt > HELLO_MS) disconnect("no hello from SS14");
            return;
        }
        if(now - lastReceived > DEAD_MS){
            disconnect("SS14 stopped answering");
            return;
        }
        if(now - lastPing > PING_MS){
            lastPing = now;
            send(Json.object("type", "ping"));
        }

        sendScene();

        // Pack what the uplinks took in into shipments, one per item kind.
        for(Map.Entry<String, Integer> e : buffered.entrySet()){
            toSend.add(new Shipment(nextId++, e.getKey(), e.getValue()));
        }
        buffered.clear();

        Iterator<Shipment> it = toSend.iterator();
        while(it.hasNext() && unacked.size() < MAX_UNACKED){
            Shipment s = it.next();
            if(s.notBefore > now) continue;
            if(!send(Json.object("type", "items", "id", s.id, "item", s.item, "amount", s.amount))) return;
            unacked.put(s.id, s);
            it.remove();
        }
    }

    // ---- sprites ----

    /** Sends one of Mindustry's sprite sets to SS14, one file per message. */
    private void sendBundle(String key){
        Map<String, byte[]> files = sprites == null || key.length() > 256 ? null : sprites.bundle(key);
        if(files == null){
            send(Json.object("type", "sprite-missing", "key", key));
            return;
        }
        int i = 0;
        for(Map.Entry<String, byte[]> f : files.entrySet()){
            send(Json.object("type", "sprite-file", "key", key, "name", f.getKey(), "index", i++, "count", files.size(),
                "data", Base64.getEncoder().encodeToString(f.getValue())));
        }
    }

    /** Asks SS14 for one of its sprite sets, once per connection. */
    public void requestSs14(String key){
        if(!connected() || ss14Bundles.containsKey(key) || !ss14Requested.add(key)) return;
        send(Json.object("type", "sprite-request", "key", key));
    }

    public int ss14SpriteCount(){
        return ss14Bundles.size();
    }

    public Set<String> ss14SpriteKeys(){
        return ss14Bundles.keySet();
    }

    private static boolean safeName(String n){
        return n != null && !n.isEmpty() && n.length() <= 128 && !n.contains("/") && !n.contains("\\") && !n.contains("..");
    }

    /** One file of an SS14 sprite set; when the last one arrives, Mindustry clients are told it exists. */
    private void handleSpriteFile(Jval msg){
        String key = msg.getString("key", ""), name = msg.getString("name", ""), data = msg.getString("data", null);
        int count = msg.getInt("count", 0);
        if(key.isEmpty() || key.length() > 256 || !safeName(name) || data == null || count <= 0 || count > 256) return;

        Integer expected = ss14IncomingCount.get(key);
        if(expected == null || expected != count){
            ss14IncomingCount.put(key, count);
            ss14Incoming.put(key, new LinkedHashMap<>());
        }
        Map<String, String> files = ss14Incoming.get(key);
        files.put(name, data);
        long size = 0;
        for(String v : files.values()) size += v.length();
        if(size > MindustrySprites.MAX_BUNDLE_BYTES * 4L / 3 + 1024){
            ss14Incoming.remove(key);
            ss14IncomingCount.remove(key);
            return;
        }
        if(files.size() < count) return;

        ss14Incoming.remove(key);
        ss14IncomingCount.remove(key);
        ss14Bundles.put(key, files);
        String hash = hashOf(files);
        ss14Hashes.put(key, new String[]{hash});
        Call.clientPacketReliable("hb-avail", key + "\n" + hash);
    }

    private static String hashOf(Map<String, String> files){
        try{
            java.security.MessageDigest sha = java.security.MessageDigest.getInstance("SHA-256");
            List<String> names = new ArrayList<>(files.keySet());
            Collections.sort(names);
            for(String n : names){
                sha.update(n.getBytes(StandardCharsets.UTF_8));
                sha.update(files.get(n).getBytes(StandardCharsets.US_ASCII));
            }
            StringBuilder hex = new StringBuilder();
            for(byte b : sha.digest()) hex.append(String.format("%02x", b));
            return hex.substring(0, 32);
        }catch(java.security.NoSuchAlgorithmException e){
            throw new RuntimeException(e);
        }
    }

    /** A Mindustry client asked for an SS14 sprite set: send it in chunks. */
    public void sendBundleToPlayer(Player player, String key){
        Map<String, String> files = ss14Bundles.get(key);
        if(files == null) return;
        String hash = ss14Hashes.get(key)[0];
        int fileIndex = 0;
        for(Map.Entry<String, String> f : files.entrySet()){
            String data = f.getValue();
            int chunks = Math.max(1, (data.length() + CHUNK - 1) / CHUNK);
            for(int c = 0; c < chunks; c++){
                String part = data.substring(c * CHUNK, Math.min(data.length(), (c + 1) * CHUNK));
                Call.clientPacketReliable(player.con, "hb-file",
                    key + "\n" + hash + "\n" + f.getKey() + "\n" + fileIndex + "\n" + files.size() + "\n" + c + "\n" + chunks + "\n" + part);
            }
            fileIndex++;
        }
    }

    /** Tells a joining Mindustry player which SS14 sprite sets exist. */
    public void announceTo(Player player){
        for(Map.Entry<String, String[]> e : ss14Hashes.entrySet()){
            Call.clientPacketReliable(player.con, "hb-avail", e.getKey() + "\n" + e.getValue()[0]);
        }
        relay(player, "hb-parcels", parcelsJson());
        planet.announceTo(player);
    }

    // ---- parcels: what SS14 thing each parcel slot holds (its SS14 sprite layers), null if free ----

    private final String[] parcelLayers = new String[RiftContent.PARCEL_SLOTS];
    private final boolean[] parcelReserved = new boolean[RiftContent.PARCEL_SLOTS];

    private int freeSlot(){
        for(int i = 0; i < parcelLayers.length; i++) if(parcelLayers[i] == null && !parcelReserved[i]) return i;
        return -1;
    }

    private void fillParcel(int slot, Jval layers){
        if(slot < 0) return;
        parcelLayers[slot] = layers != null && layers.isArray() ? layers.toString(Jval.Jformat.plain) : "[]";
        if(layers != null && layers.isArray()){
            for(Jval l : layers.asArray()) if(l.isArray() && l.asArray().size >= 1) requestSs14(l.asArray().get(0).asString());
        }
        relay(null, "hb-parcels", parcelsJson());
    }

    void freeParcel(int slot){
        if(slot < 0 || parcelLayers[slot] == null) return;
        parcelLayers[slot] = null;
        relay(null, "hb-parcels", parcelsJson());
    }

    /** A new map: the parcels of the old one are gone with it. */
    public void resetParcels(){
        Arrays.fill(parcelLayers, null);
        Arrays.fill(parcelReserved, false);
        // The parcel items went with the old world: SS14 gives their things back out.
        if(connected()) send(Json.object("type", "parcels-reset"));
    }

    private String parcelsJson(){
        StringBuilder b = new StringBuilder("{");
        for(int i = 0; i < parcelLayers.length; i++){
            if(parcelLayers[i] == null) continue;
            if(b.length() > 1) b.append(',');
            b.append('"').append(i).append("\":").append(parcelLayers[i]);
        }
        return b.append('}').toString();
    }

    // ---- rift ----
    //
    // A line along the west edge of the rift block splits a rectangle shared tile for tile with SS14: west of it is
    // SS14's world, east of it Mindustry's. Both games' structures may stand anywhere in it; each game keeps its own
    // and shows the other's as proxies. Clients draw the other game's floor beyond the line, its people and the line.

    public static final int HALF_WIDTH = 10, HALF_HEIGHT = 8;

    /**
     * Stand-ins this side placed for SS14 structures, by absolute tile (Point2.pack), and where the rift stood when
     * they were placed: if it moves or goes, they are cleared where they are, not where the rift is now.
     */
    private final Map<Integer, String> proxies = new HashMap<>();
    private int proxyRift = -1;

    private Building findRift(){
        Building found = null;
        for(Building b : Groups.build){
            if(b.block == RiftContent.rift && b.team == Vars.state.rules.defaultTeam && (found == null || b.id < found.id)) found = b;
        }
        return found;
    }

    static String kindOf(Block block){
        if(block instanceof Conveyor) return "conveyor";
        if(block instanceof Wall) return "wall";
        return "block";
    }

    /** SS14 rotation (degrees, 0 = south) to Mindustry's (0 east, 1 north, 2 west, 3 south). */
    private static int fromSs14Rotation(float degrees){
        int quarter = Math.round(degrees / 90f);
        return ((quarter - 1) % 4 + 4) % 4;
    }

    /**
     * The variant of a floor or ore Mindustry draws on a tile: Floor.drawBase picks
     * variantRegions[Mathf.randomSeed(tile.pos(), 0, variants - 1)], named &lt;floor&gt;1, &lt;floor&gt;2...
     */
    private String variant(Block floor, Tile tile){
        if(floor.variants <= 0) return region(floor.name, floor.name + "1");
        int i = arc.math.Mathf.randomSeed(tile.pos(), 0, Math.max(0, floor.variants - 1));
        return region(floor.name + (i + 1), floor.name + "1", floor.name);
    }

    /** A block's layers for the SS14 side: [key, file] each, bottom first. */
    List<Object> layers(Block block){
        List<Object> out = new ArrayList<>();
        List<String> names = sprites == null ? Collections.emptyList() : sprites.iconLayers(block);
        if(names.isEmpty()) names = Collections.singletonList(region(block.name, block.name + "-0-0", block.name + "-full"));
        for(String n : names){
            String key = n.equals(block.name) || n.startsWith(block.name + "-") ? "md:block:" + block.name : "md:region:" + n;
            out.add(Arrays.asList(key, n + ".png"));
        }
        return out;
    }

    /** A door's sprite as it stands: its own when shut, its "-open" region when open. */
    List<Object> doorLayers(Block block, boolean open){
        if(!open) return layers(block);
        String n = region(block.name + "-open", block.name);
        return Collections.singletonList(Arrays.asList("md:region:" + n, n + ".png"));
    }

    private String region(String... candidates){
        if(sprites == null) return candidates[0];
        String r = sprites.firstExisting(candidates);
        return r == null ? candidates[0] : r;
    }

    /** Runs every 0.1 s on the game thread: Mindustry players in the rift. */
    public void fastTick(){
        if(!connected()) return;
        List<Object> list = new ArrayList<>();
        Building rift = findRift();
        if(rift != null){
            Groups.player.each(p -> {
                if(p.dead()) return;
                Unit u = p.unit();
                float dx = (u.x - rift.x) / Vars.tilesize, dy = (u.y - rift.y) / Vars.tilesize;
                if(Math.abs(dx) > HALF_WIDTH + 0.5f || Math.abs(dy) > HALF_HEIGHT + 0.5f) return;
                Map<String, Object> e = new LinkedHashMap<>();
                e.put("id", String.valueOf(p.id));
                e.put("name", Strings.stripColors(p.name));
                e.put("x", Math.round(dx * 100f) / 100f);
                e.put("y", Math.round(dy * 100f) / 100f);
                e.put("key", "md:unit:" + u.type.name);
                e.put("file", region(u.type.name + "-full", u.type.name) + ".png");
                e.put("rot", Math.round(u.rotation));
                list.add(e);
            });
        }
        send(Json.object("type", "players", "list", list));
        if(rift != null) send(Json.object("type", "belts", "items", beltItems(rift)));
        flushHits(rift);
        planet.flushHits();
        planet.fastTick();
        fx.fastTick();
    }

    /**
     * Items riding Mindustry conveyors in the rift, where Mindustry draws them: [x, y, key, file], in tiles from the
     * rift. A parcel is [x, y, "parcel", slot]: SS14 draws the thing inside it.
     */
    private List<Object> beltItems(Building rift){
        List<Object> out = new ArrayList<>();
        Vec2 along = new Vec2(), across = new Vec2();
        for(int dx = -HALF_WIDTH; dx < HALF_WIDTH; dx++){
            for(int dy = -HALF_HEIGHT; dy <= HALF_HEIGHT; dy++){
                Tile tile = Vars.world.tile(rift.tileX() + dx, rift.tileY() + dy);
                if(tile == null || !(tile.build instanceof Conveyor.ConveyorBuild c) || c.tile != tile) continue;
                for(int i = 0; i < c.len && out.size() < 600; i++){
                    Item item = c.ids[i];
                    if(item == null) continue;
                    // As Conveyor.draw places it.
                    along.trns(c.rotation * 90, Vars.tilesize, 0);
                    across.trns(c.rotation * 90, -Vars.tilesize / 2f, c.xs[i] * Vars.tilesize / 2f);
                    float x = (c.x + along.x * c.ys[i] + across.x - rift.x) / Vars.tilesize;
                    float y = (c.y + along.y * c.ys[i] + across.y - rift.y) / Vars.tilesize;
                    x = Math.round(x * 100f) / 100f;
                    y = Math.round(y * 100f) / 100f;
                    int slot = RiftContent.parcelSlot(item);
                    if(slot >= 0){
                        out.add(Arrays.asList(x, y, "parcel", slot));
                    }else{
                        String r = region("item-" + item.name, item.name, "item-" + item.name + "-full");
                        out.add(Arrays.asList(x, y, "md:region:" + r, r + ".png"));
                    }
                }
            }
        }
        return out;
    }

    /** Mindustry's side: the floor of its (east) half and every Mindustry building in the rift. */
    private void sendScene(){
        List<Object> floors = new ArrayList<>(), builds = new ArrayList<>();
        Building rift = findRift();
        if(rift != null){
            for(int dx = -HALF_WIDTH; dx < HALF_WIDTH; dx++){
                for(int dy = -HALF_HEIGHT; dy <= HALF_HEIGHT; dy++){
                    Tile tile = Vars.world.tile(rift.tileX() + dx, rift.tileY() + dy);
                    if(tile == null) continue;

                    if(dx >= 0){
                        floors.add(Arrays.asList(dx, dy, "md:floor:" + tile.floor().name, variant(tile.floor(), tile) + ".png"));
                        if(tile.overlay() != Blocks.air){
                            floors.add(Arrays.asList(dx, dy, "md:floor:" + tile.overlay().name, variant(tile.overlay(), tile) + ".png"));
                        }
                    }

                    Building b = tile.build;
                    if(b == null || b.tile != tile || proxies.containsKey(tile.pos())) continue;
                    if(b.team != Vars.state.rules.defaultTeam || b.block == RiftContent.rift || b.block == RiftContent.structure) continue;
                    // Turned the way Mindustry turns the block's icon (turret heads aim on their own and their icon stays upright).
                    boolean turned = b.block.rotate && b.block.rotateDraw && b.block.rotateDrawEditor;
                    builds.add(Arrays.asList(dx, dy, kindOf(b.block), turned ? b.rotation * 90 : 0, b.block.size, layers(b.block)));
                }
            }
        }
        send(Json.object("type", "scene", "w", HALF_WIDTH, "h", HALF_HEIGHT, "floors", floors, "builds", builds));
    }

    /** SS14's side: proxies for its structures, and the scene relayed to Mindustry clients for drawing. */
    private void handleScene(Jval msg){
        Building rift = findRift();
        if(rift == null){
            clearProxies();
            return;
        }

        if(proxyRift != rift.tile.pos()){
            clearProxies();
            proxyRift = rift.tile.pos();
        }

        Jval floors = msg.get("floors"), builds = msg.get("builds");
        loose = msg.get("loose");
        if(loose != null && loose.isArray()){
            for(Jval e : loose.asArray()){
                Jval layers = e.isArray() && e.asArray().size >= 4 ? e.asArray().get(3) : null;
                if(layers != null && layers.isArray()){
                    for(Jval l : layers.asArray()) if(l.isArray() && l.asArray().size >= 1) requestSs14(l.asArray().get(0).asString());
                }
            }
        }
        Map<Integer, String> wanted = new HashMap<>();
        Map<Integer, int[]> where = new HashMap<>();
        if(builds != null && builds.isArray()){
            for(Jval b : builds.asArray()){
                if(!b.isArray() || b.asArray().size < 6) continue;
                int x = b.asArray().get(0).asInt(), y = b.asArray().get(1).asInt();
                if(Math.abs(x) > HALF_WIDTH || Math.abs(y) > HALF_HEIGHT) continue;
                String kind = b.asArray().get(2).asString();
                int rot = fromSs14Rotation(b.asArray().get(3).asFloat());
                int abs = Point2.pack(rift.tileX() + x, rift.tileY() + y);
                wanted.put(abs, kind + ":" + rot);
                where.put(abs, new int[]{x, y, rot});
                Jval layers = b.asArray().get(5);
                if(layers.isArray()) for(Jval l : layers.asArray()) if(l.isArray() && l.asArray().size >= 1) requestSs14(l.asArray().get(0).asString());
            }
        }
        if(floors != null && floors.isArray()){
            for(Jval f : floors.asArray()) if(f.isArray() && f.asArray().size >= 3) requestSs14(f.asArray().get(2).asString());
        }

        for(Integer key : new ArrayList<>(proxies.keySet())){
            if(wanted.containsKey(key) && wanted.get(key).equals(proxies.get(key))) continue;
            removeProxy(key);
        }

        for(Map.Entry<Integer, String> w : wanted.entrySet()){
            int[] xyr = where.get(w.getKey());
            Tile tile = Vars.world.tile(rift.tileX() + xyr[0], rift.tileY() + xyr[1]);
            if(tile == null) continue;
            boolean conveyor = w.getValue().startsWith("conveyor:");
            Block block = conveyor ? Blocks.conveyor : RiftContent.structure;
            if(proxies.containsKey(w.getKey())){
                if(tile.block() == block) continue;
                proxies.remove(w.getKey());
            }
            // A Mindustry building keeps its tile; terrain walls and deep water are skipped too.
            if(tile.block() != Blocks.air || tile.floor().isDeep()) continue;
            // SS14 walls and machines stand on the derelict team, so every Mindustry player's shots hit them; conveyors
            // stay on the players' team so they keep carrying their items.
            tile.setNet(block, conveyor ? Vars.state.rules.defaultTeam : Team.derelict, conveyor ? xyr[2] : 0);
            proxies.put(w.getKey(), w.getValue());
        }

        // Clients draw SS14's floor (west half), structures and the line around this rift.
        relay("hb-scene", rift.tileX() + "\n" + rift.tileY() + "\n" + msg.toString(Jval.Jformat.plain));
    }

    /** Takes a stand-in off its tile, if it is still ours there (a player may have built over it since). */
    private void removeProxy(int key){
        String kind = proxies.remove(key);
        Tile tile = Vars.world.tile(key);
        if(kind == null || tile == null || tile.build == null) return;
        Block expected = kind.startsWith("conveyor:") ? Blocks.conveyor : RiftContent.structure;
        if(tile.block() == expected) tile.setNet(Blocks.air);
    }

    private void clearProxies(){
        for(Integer key : new ArrayList<>(proxies.keySet())) removeProxy(key);
        proxyRift = -1;
    }

    // ---- shots across the rift ----

    /** Hits on SS14 stand-ins since the last flush: absolute tile -> kind -> amount. */
    private final Map<Integer, Map<String, Float>> hits = new HashMap<>();

    /** A Mindustry shot hit the stand-in of an SS14 structure (StructureBuild calls this). */
    public void structureHit(Tile tile, String kind, float amount){
        if(tile == null || !proxies.containsKey(tile.pos())) return;
        hits.computeIfAbsent(tile.pos(), k -> new HashMap<>()).merge(kind, amount, Float::sum);
    }

    /** Sends the gathered hits to SS14 as [x, y, kind, amount], tiles from the rift. */
    private void flushHits(Building rift){
        if(hits.isEmpty()) return;
        List<Object> list = new ArrayList<>();
        if(rift != null && rift.tile.pos() == proxyRift){
            for(Map.Entry<Integer, Map<String, Float>> e : hits.entrySet()){
                int x = Point2.x(e.getKey()) - rift.tileX(), y = Point2.y(e.getKey()) - rift.tileY();
                for(Map.Entry<String, Float> k : e.getValue().entrySet()){
                    list.add(Arrays.asList(x, y, k.getKey(), Math.round(k.getValue() * 100f) / 100f));
                }
            }
        }
        hits.clear();
        if(!list.isEmpty()) send(Json.object("type", "damage", "hits", list));
    }

    /** SS14 shots and blows that hit stand-ins of Mindustry buildings: [x, y, amount], the building's own tile. */
    private void handleDamage(Jval list){
        Building rift = findRift();
        if(rift == null || list == null || !list.isArray()) return;
        for(Jval h : list.asArray()){
            if(!h.isArray() || h.asArray().size < 3) continue;
            int x = h.asArray().get(0).asInt(), y = h.asArray().get(1).asInt();
            float amount = h.asArray().get(2).asFloat();
            if(Math.abs(x) > HALF_WIDTH || Math.abs(y) > HALF_HEIGHT || !(amount > 0f) || amount > 100000f) continue;
            Tile tile = Vars.world.tile(rift.tileX() + x, rift.tileY() + y);
            Building b = tile == null ? null : tile.build;
            if(b == null || b.team != Vars.state.rules.defaultTeam || b.block == RiftContent.rift || proxies.containsKey(b.tile.pos())) continue;
            b.damage(Team.derelict, amount);
        }
    }

    // ---- one chat for both games ----

    /** What a player writes here goes to the handheld radios on the Mindustry frequency in SS14. */
    public void onPlayerChat(Player player, String message){
        if(!connected() || player == null || message == null || message.startsWith("/")) return;
        String name = arc.util.Strings.stripColors(player.name()).trim(), text = arc.util.Strings.stripColors(message).trim();
        if(name.isEmpty() || text.isEmpty()) return;
        send(Json.object("type", "chat", "name", cut(name, 32), "text", cut(text, 300)));
    }

    /** What is said into those radios: in this chat, marked as from SS14. */
    private void handleChat(Jval msg){
        String name = msg.getString("name", ""), text = msg.getString("text", "");
        if(name.isEmpty() || text.isEmpty()) return;
        Log.info("[horizon-bridge] [SS14] @: @", cut(name, 32), cut(text, 300));
        mindustry.gen.Call.sendMessage("[#8fa6ff][[SS14][] " + literal(cut(name, 32)) + ": [white]" + literal(cut(text, 300)));
    }

    private static String cut(String s, int max){
        return s.length() <= max ? s : s.substring(0, max);
    }

    /** Text shown as it is: Mindustry reads [ as the start of a colour, [[ is a plain one. */
    private static String literal(String s){
        return s.replace("[", "[[");
    }

    /** A new map: the old map's stand-ins went with it. */
    public void resetProxies(){
        proxies.clear();
        hits.clear();
        proxyRift = -1;
    }

    /**
     * A Mindustry player took down a stand-in: the SS14 structure behind it is destroyed too, so it doesn't come back
     * with the next scene.
     */
    public void onBuildEnd(Tile tile, boolean breaking){
        if(!breaking || tile == null || !proxies.containsKey(tile.pos())) return;
        proxies.remove(tile.pos());
        Building rift = findRift();
        if(rift == null || !connected() || rift.tile.pos() != proxyRift) return;
        send(Json.object("type", "break", "x", tile.x - rift.tileX(), "y", tile.y - rift.tileY()));
    }

    /** SS14 people in the rift, relayed to clients for drawing. */
    private void handlePeople(Jval list){
        Building rift = findRift();
        if(rift == null || list == null || !list.isArray()) return;
        for(Jval e : list.asArray()){
            requestSs14(e.getString("key", ""));
            Jval layers = e.get("layers");
            if(layers != null && layers.isArray()){
                for(Jval l : layers.asArray()) if(l.isArray() && l.asArray().size >= 1) requestSs14(l.asArray().get(0).asString());
            }
        }
        relay("hb-people", rift.tileX() + "\n" + rift.tileY() + "\n" + list.toString(Jval.Jformat.plain));
    }

    // ---- things in hands: SS14 players at Mindustry buildings, drones at SS14 things ----

    /**
     * The building SS14 points at, ours: in the rift (tiles from its anchor), or on the planet ({@code space} "planet":
     * the map's own tiles).
     */
    private Building buildingAt(Jval msg){
        int x = msg.getInt("x", Integer.MIN_VALUE), y = msg.getInt("y", Integer.MIN_VALUE);
        Tile tile;
        if(onPlanet(msg)){
            tile = Vars.world.tile(x, y);
        }else{
            Building rift = findRift();
            if(rift == null || Math.abs(x) > HALF_WIDTH || Math.abs(y) > HALF_HEIGHT) return null;
            tile = Vars.world.tile(rift.tileX() + x, rift.tileY() + y);
        }
        Building b = tile == null ? null : tile.build;
        if(b == null || b.team != Vars.state.rules.defaultTeam || b.items == null) return null;
        if(b.block == RiftContent.rift || b.block == RiftContent.structure) return null;
        return b;
    }

    /**
     * A building of the players' team that SS14 hands may work on (take down, mend): not the rift, not SS14's own
     * stand-ins, not a core.
     */
    private Building workAt(Jval msg){
        int x = msg.getInt("x", Integer.MIN_VALUE), y = msg.getInt("y", Integer.MIN_VALUE);
        Tile tile;
        if(onPlanet(msg)){
            tile = Vars.world.tile(x, y);
        }else{
            Building rift = findRift();
            if(rift == null || Math.abs(x) > HALF_WIDTH || Math.abs(y) > HALF_HEIGHT) return null;
            tile = Vars.world.tile(rift.tileX() + x, rift.tileY() + y);
        }
        Building b = tile == null ? null : tile.build;
        if(b == null || b.dead() || b.team != Vars.state.rules.defaultTeam) return null;
        if(b.block == RiftContent.rift || b.block == RiftContent.structure || b.block instanceof RiftContent.PlanetStructure
            || b.block instanceof mindustry.world.blocks.storage.CoreBlock || b.block instanceof mindustry.world.blocks.ConstructBlock) return null;
        return b;
    }

    /**
     * An SS14 player pried a building's stand-in apart: the building is taken down here, as a drone deconstructing it
     * would, and gives back the same share of what it cost. What SS14 has a thing for falls there
     * (deconstructed {id, items}), the rest goes to the core.
     */
    private void handleDeconstruct(Jval msg){
        Building b = workAt(msg);
        Map<String, Integer> back = new LinkedHashMap<>();
        if(b != null){
            Block block = b.block;
            Tile tile = b.tile;
            mindustry.world.blocks.storage.CoreBlock.CoreBuild core = Vars.state.rules.defaultTeam.core();
            for(ItemStack stack : block.requirements){
                int amount = Math.round(stack.amount * Vars.state.rules.deconstructRefundMultiplier);
                if(amount <= 0) continue;
                if(planet.landsOnGround(stack.item)) back.merge(stack.item.name, amount, Integer::sum);
                else if(core != null) core.items.add(stack.item, Math.min(amount, core.getMaximumAccepted(stack.item) - core.items.get(stack.item)));
            }
            mindustry.gen.Call.deconstructFinish(tile, block, null);
        }
        send(Json.object("type", "deconstructed", "id", msg.getLong("id", -1), "items", back));
    }

    /** An SS14 player welded a building's stand-in: the building is mended by that share of its health. */
    private void handleRepair(Jval msg){
        Building b = workAt(msg);
        float fraction = msg.getFloat("fraction", 0f);
        if(b == null || !(fraction > 0f) || fraction > 1f || !b.damaged()) return;
        b.heal(b.maxHealth * fraction);
        mindustry.content.Fx.healBlockFull.at(b.x, b.y, 0f, mindustry.graphics.Pal.heal, b.block);
    }

    // ---- a Mindustry building's panel in SS14 ----

    /** A building SS14 may look into: any of the players' team, cores too, but not the bridge's own blocks. */
    private Building inspectAt(Jval msg){
        int x = msg.getInt("x", Integer.MIN_VALUE), y = msg.getInt("y", Integer.MIN_VALUE);
        Tile tile;
        if(onPlanet(msg)){
            tile = Vars.world.tile(x, y);
        }else{
            Building rift = findRift();
            if(rift == null || Math.abs(x) > HALF_WIDTH || Math.abs(y) > HALF_HEIGHT) return null;
            tile = Vars.world.tile(rift.tileX() + x, rift.tileY() + y);
        }
        Building b = tile == null ? null : tile.build;
        if(b == null || b.dead() || b.team != Vars.state.rules.defaultTeam) return null;
        if(b.block == RiftContent.rift || b.block == RiftContent.structure || b.block instanceof RiftContent.PlanetStructure) return null;
        return b;
    }

    /** How a building is set up, as SS14's panel shows it: item, liquid, toggle, plan, text or none. */
    private static String configKind(Building b){
        if(b.block instanceof mindustry.world.blocks.units.UnitFactory) return "plan";
        if(b.block.configurations.containsKey(mindustry.type.Item.class)) return "item";
        if(b.block.configurations.containsKey(mindustry.type.Liquid.class)) return "liquid";
        if(b.block.configurations.containsKey(Boolean.class)) return "toggle";
        if(b.block.configurations.containsKey(String.class)) return "text";
        return "none";
    }

    private List<Object> icon(String region){
        String n = region(region);
        return Arrays.asList("md:region:" + n, n + ".png");
    }

    /**
     * What SS14's panel for a building shows: inspected {id, block, name, health, maxHealth, power?, items, liquids,
     * config: {kind, value, options: [[name, label, [key, file]]]}}. Nothing comes back for what isn't there to see.
     */
    private void handleInspect(Jval msg){
        Building b = inspectAt(msg);
        long id = msg.getLong("id", -1);
        if(b == null){
            send(Json.object("type", "inspected", "id", id, "gone", true));
            return;
        }

        List<Object> items = new ArrayList<>();
        if(b.items != null) b.items.each((item, amount) -> {
            if(amount > 0 && items.size() < 40) items.add(Arrays.asList(item.name, item.localizedName, amount, icon("item-" + item.name)));
        });
        List<Object> liquids = new ArrayList<>();
        if(b.liquids != null) b.liquids.each((liquid, amount) -> {
            if(amount > 0.01f && liquids.size() < 10) liquids.add(Arrays.asList(liquid.name, liquid.localizedName, Math.round(amount * 10f) / 10f, icon("liquid-" + liquid.name)));
        });

        String kind = configKind(b);
        List<Object> options = new ArrayList<>();
        String value = "";
        Object current = b instanceof mindustry.world.blocks.defense.Door.DoorBuild door ? (Object)door.open : b.config();
        switch(kind){
            case "item":
                for(mindustry.type.Item item : Vars.content.items()){
                    if(item.isHidden()) continue;
                    options.add(Arrays.asList(item.name, item.localizedName, icon("item-" + item.name)));
                }
                if(current instanceof mindustry.type.Item item) value = item.name;
                break;
            case "liquid":
                for(mindustry.type.Liquid liquid : Vars.content.liquids()){
                    if(liquid.isHidden()) continue;
                    options.add(Arrays.asList(liquid.name, liquid.localizedName, icon("liquid-" + liquid.name)));
                }
                if(current instanceof mindustry.type.Liquid liquid) value = liquid.name;
                break;
            case "plan":
                mindustry.world.blocks.units.UnitFactory factory = (mindustry.world.blocks.units.UnitFactory)b.block;
                for(int i = 0; i < factory.plans.size; i++){
                    mindustry.type.UnitType unit = factory.plans.get(i).unit;
                    String n = region(unit.name + "-full", unit.name);
                    options.add(Arrays.asList(String.valueOf(i), unit.localizedName, Arrays.asList("md:region:" + n, n + ".png")));
                }
                if(current instanceof Integer i && i >= 0) value = String.valueOf(i);
                break;
            case "toggle":
                value = current instanceof Boolean on && on ? "true" : "false";
                break;
            case "text":
                value = current instanceof String text ? text : "";
                break;
        }

        Map<String, Object> config = new LinkedHashMap<>();
        config.put("kind", kind);
        config.put("value", value);
        config.put("options", options);

        Map<String, Object> out = new LinkedHashMap<>();
        out.put("type", "inspected");
        out.put("id", id);
        out.put("block", b.block.name);
        out.put("name", b.block.localizedName);
        out.put("health", Math.round(b.health));
        out.put("maxHealth", Math.round(b.maxHealth));
        if(b.power != null){
            if(b.block.consPower != null && b.block.consPower.buffered){
                out.put("stored", Math.round(b.power.status * b.block.consPower.capacity));
                out.put("capacity", Math.round(b.block.consPower.capacity));
            }else{
                out.put("power", Math.round(b.power.status * 100f) / 100f);
            }
        }
        out.put("items", items);
        out.put("liquids", liquids);
        out.put("config", config);
        send(Json.write(out));
    }

    /** SS14's panel set a building up: configure {x, y[, space], value}, read by the building's kind of setting. */
    private void handleConfigure(Jval msg){
        Building b = inspectAt(msg);
        if(b == null) return;
        String value = msg.getString("value", "");
        Object config;
        switch(configKind(b)){
            case "item": config = value.isEmpty() ? null : Vars.content.item(value); if(!value.isEmpty() && config == null) return; break;
            case "liquid": config = value.isEmpty() ? null : Vars.content.liquid(value); if(!value.isEmpty() && config == null) return; break;
            case "toggle": config = Boolean.parseBoolean(value); break;
            case "plan":
                try{ config = Integer.parseInt(value); }catch(NumberFormatException e){ return; }
                break;
            case "text": config = value.length() > 220 ? value.substring(0, 220) : value; break;
            default: return;
        }
        b.configureAny(config);
    }

    /** SS14 crew open or shut a door of the players' team (a hand on it, or walking up to it): door {x, y[, space], open}. */
    private void handleDoor(Jval msg){
        Building b = workAt(msg);
        if(!(b instanceof mindustry.world.blocks.defense.Door.DoorBuild door)) return;
        boolean open = msg.getBool("open", !door.open);
        if(door.open != open) door.configureAny(open);
    }

    /** A hand message about the planet map rather than the rift (it says {@code space: "planet"}). */
    private boolean onPlanet(Jval msg){
        return "planet".equals(msg.getString("space", "")) && planet.active();
    }

    /**
     * An SS14 player takes from a building with an empty hand: one item off a conveyor, or the fullest stack (at most
     * {@code max}) out of anything that can be unloaded (containers, vaults, the core, factories).
     */
    private void handleTake(Jval msg){
        long id = msg.getLong("id", -1);
        int max = Math.max(1, Math.min(msg.getInt("max", 1), 1000));
        Building b = buildingAt(msg);
        Item item = null;
        int removed = 0;
        if(b instanceof Conveyor.ConveyorBuild c){
            if(c.len > 0){
                item = c.ids[c.len - 1]; // the one at the front
                removed = c.removeStack(item, 1);
            }
        }else if(b != null && b.block.unloadable){
            Item best = null;
            int bestCount = 0;
            for(Item it : Vars.content.items()){
                int n = b.items.get(it);
                if(n > bestCount){
                    best = it;
                    bestCount = n;
                }
            }
            if(best != null){
                item = best;
                removed = b.removeStack(best, Math.min(bestCount, max));
            }
        }
        send(Json.object("type", "taken", "id", id, "item", item == null ? "" : item.name, "amount", removed));
        if(removed > 0) freeParcel(RiftContent.parcelSlot(item));
    }

    /** An SS14 player puts what they hold on a conveyor or into a building; replies how many it took. */
    private void handlePut(Jval msg){
        long id = msg.getLong("id", -1);
        Building b = buildingAt(msg);
        String name = msg.getString("item", "");
        // "ss14-parcel": an SS14 thing with no Mindustry item; it goes in a free parcel slot.
        boolean newParcel = name.equals("ss14-parcel");
        int slot = newParcel ? freeSlot() : -1;
        Item item = newParcel ? (slot >= 0 ? RiftContent.parcels[slot] : null) : Vars.content.item(name);
        int amount = newParcel ? 1 : msg.getInt("amount", 0);
        int accepted = 0;
        if(b != null && item != null && amount > 0 && (newParcel || RiftContent.parcelSlot(item) < 0)){
            accepted = b.acceptStack(item, amount, null);
            if(accepted > 0) b.handleStack(item, accepted, null);
        }
        if(newParcel && accepted > 0) fillParcel(slot, msg.get("layers"));
        send(Json.object("type", "put-result", "id", id, "accepted", Math.max(0, accepted), "slot", accepted > 0 ? slot : -1));
    }

    /**
     * A player tapped a tile: if an SS14 thing lies there and their unit is close enough and can carry it, ask SS14
     * for it. Mapped things (copper, lead...) come as that item; others as an SS14 parcel.
     */
    public void onTap(Player player, Tile tile){
        if(!connected() || player == null || tile == null || player.dead()) return;
        if(!player.within(tile.worldx(), tile.worldy(), Vars.itemTransferRange)) return;
        Unit unit = player.unit();
        int space = unit.itemCapacity() - unit.stack.amount;
        if(space <= 0) return;

        // On the planet map: the things lying there. In the rift: those in the scene, by tiles from the anchor.
        String best = null;
        boolean onPlanet = planet.active() && tile.x < Vars.world.width();
        if(onPlanet){
            best = planet.looseAt(tile.x, tile.y);
        }
        if(best == null && loose != null && loose.isArray()){
            Building rift = findRift();
            if(rift == null) return;
            float tx = tile.x - rift.tileX(), ty = tile.y - rift.tileY();
            if(Math.abs(tx) > HALF_WIDTH || Math.abs(ty) > HALF_HEIGHT) return;
            float bestDist = 0.75f;
            for(Jval e : loose.asArray()){
                if(!e.isArray() || e.asArray().size < 3) continue;
                float d = Math.max(Math.abs(e.asArray().get(1).asFloat() - tx), Math.abs(e.asArray().get(2).asFloat() - ty));
                if(d < bestDist){
                    bestDist = d;
                    best = e.asArray().get(0).asString();
                }
            }
            onPlanet = false;
        }
        if(best == null) return;

        long id = nextPick++;
        // A thing with no Mindustry item needs a parcel slot; keep one free for the answer.
        int slot = freeSlot();
        if(slot >= 0) parcelReserved[slot] = true;
        picks.put(id, new Pick(player, slot));
        send(Json.object("type", "pick", "id", id, "entity", best, "space", space, "slot", slot,
            "holding", unit.stack.amount > 0 ? unit.stack.item.name : "", "where", onPlanet ? "planet" : "rift"));
    }

    private void handlePicked(Jval msg){
        long id = msg.getLong("id", -1);
        Pick pick = picks.remove(id);
        if(pick == null) return;
        if(pick.slot >= 0) parcelReserved[pick.slot] = false;
        Item item = Vars.content.item(msg.getString("item", ""));
        int amount = msg.getInt("amount", 0);
        if(item == null || amount <= 0) return;
        int slot = RiftContent.parcelSlot(item);
        if(slot >= 0 && slot != pick.slot) return; // SS14 may only fill the slot it was offered
        if(slot >= 0) fillParcel(slot, msg.get("layers"));

        Player player = pick.player;
        Unit unit = player == null || player.dead() ? null : player.unit();
        int fits = unit == null ? 0 : Math.min(amount, unit.maxAccepted(item));
        if(fits > 0) unit.addItem(item, fits);
        // Whatever no longer fits (the drone picked up something else meanwhile) goes back where it lay.
        if(fits < amount){
            send(Json.object("type", "pick-refund", "id", id, "item", item.name, "amount", amount - fits));
            freeParcel(slot);
        }
    }

    private static final class Pick{
        final Player player;
        final int slot;

        Pick(Player player, int slot){
            this.player = player;
            this.slot = slot;
        }
    }

    /** SS14's projectiles, effects and explosion fire on the planet: relayed to clients, sprite sets fetched. */
    private void handlePlanetFx(Jval msg){
        Jval items = msg.get("items"), fire = msg.get("fire");
        if(items != null && items.isArray()){
            for(Jval i : items.asArray()){
                if(!i.isArray() || i.asArray().size < 4 || !i.asArray().get(3).isArray()) continue;
                for(Jval l : i.asArray().get(3).asArray()) if(l.isArray() && l.asArray().size >= 1) requestSs14(l.asArray().get(0).asString());
            }
        }
        if(fire != null && fire.isArray()){
            Set<String> keys = new HashSet<>();
            for(Jval f : fire.asArray()) if(f.isArray() && f.asArray().size >= 3) keys.add(f.asArray().get(2).asString());
            for(String k : keys) requestSs14(k);
        }
        relay("hb-planet-fx", msg.toString(Jval.Jformat.plain));
    }

    /**
     * Most characters of one packet to clients. A Mindustry client reads at most 25 000 bytes per packet (after LZ4)
     * and unpacks at most 32 KB, so anything bigger goes as "hb-chunk" parts: seq, type, index, count, data.
     */
    static final int PACKET_CHARS = 12000;
    private int relaySeq;

    void relay(String type, String payload){
        relay(null, type, payload);
    }

    /** To one player, or to everyone if null. */
    void relay(Player to, String type, String payload){
        if(payload.length() <= PACKET_CHARS){
            if(to == null) Call.clientPacketReliable(type, payload);
            else Call.clientPacketReliable(to.con, type, payload);
            return;
        }
        int seq = ++relaySeq;
        int count = (payload.length() + PACKET_CHARS - 1) / PACKET_CHARS;
        for(int i = 0; i < count; i++){
            String part = payload.substring(i * PACKET_CHARS, Math.min(payload.length(), (i + 1) * PACKET_CHARS));
            String packet = seq + "\n" + type + "\n" + i + "\n" + count + "\n" + part;
            if(to == null) Call.clientPacketReliable("hb-chunk", packet);
            else Call.clientPacketReliable(to.con, "hb-chunk", packet);
        }
    }

    boolean send(String line){
        Writer w = writer;
        if(w == null) return false;
        try{
            w.write(line);
            w.write('\n');
            w.flush();
            return true;
        }catch(IOException e){
            disconnect(e.getMessage());
            return false;
        }
    }

    private void disconnect(String reason){
        Socket s = socket;
        if(s == null) return;
        Log.info("[horizon-bridge] SS14 disconnected: @", reason);
        socket = null;
        writer = null;
        handshaken = false;
        ss14Requested.clear();
        ss14Incoming.clear();
        ss14IncomingCount.clear();
        clearProxies();
        try{
            s.close();
        }catch(IOException ignored){
        }
        // Everything not acknowledged is sent again on the next connection.
        List<Shipment> back = new ArrayList<>(unacked.values());
        unacked.clear();
        for(Shipment sh : back) sh.notBefore = 0;
        toSend.addAll(0, back);
    }

    public String describe(){
        return (connected() ? "connected" : socket != null ? "handshaking" : "waiting for SS14 on 127.0.0.1:" + port)
            + ", pending units: " + pendingUnits();
    }
}
