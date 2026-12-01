package horizon.bridge;

import arc.Core;
import arc.util.Log;
import arc.util.Strings;
import arc.util.serialization.Jval;
import mindustry.Vars;
import mindustry.content.Blocks;
import mindustry.gen.Building;
import mindustry.gen.Call;
import mindustry.gen.Player;
import mindustry.gen.Groups;
import mindustry.gen.Unit;
import mindustry.type.Item;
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

    /** Half size of the shared rift square, in tiles. Matches SS14's MindustryRiftComponent.Radius. */
    public static final int RIFT_RADIUS = 6;

    /** Stand-ins this side placed for SS14 structures, by packed offset from the rift, with their kind and rotation. */
    private final Map<Integer, String> proxies = new HashMap<>();
    /** Hologram units for SS14 people, by SS14 id. */
    private final Map<String, Unit> mirrors = new HashMap<>();
    private long lastPlayers;

    /** Mindustry's own sprites, read from a client jar; null if none was configured. */
    public MindustrySprites sprites;

    /** Complete SS14 sprite sets (all files, base64) with their hash, kept for Mindustry clients. */
    private final Map<String, String[]> ss14Hashes = new HashMap<>();
    private final Map<String, Map<String, String>> ss14Bundles = new HashMap<>();
    private final Map<String, Map<String, String>> ss14Incoming = new HashMap<>();
    private final Map<String, Integer> ss14IncomingCount = new HashMap<>();
    private final Set<String> ss14Requested = new HashSet<>();

    /** Packets to Mindustry clients carry at most this many characters of base64 each. */
    private static final int CHUNK = 30000;

    private final Set<Long> seen = new HashSet<>();
    private final ArrayDeque<Long> seenOrder = new ArrayDeque<>();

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
            case "ack": unacked.remove(msg.getLong("id", -1)); break;
            case "nack": {
                Shipment s = unacked.remove(msg.getLong("id", -1));
                if(s != null){
                    s.notBefore = System.currentTimeMillis() + NACK_RETRY_MS;
                    toSend.add(s);
                }
                break;
            }
            case "status": send(Json.object("type", "status", "core", coreItems())); break;
            case "rift": handleRift(msg.get("tiles")); break;
            case "players": handlePlayers(msg.get("list")); break;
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

        sendRift();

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
    }

    // ---- rift ----

    private Building findRift(){
        Building found = null;
        for(Building b : Groups.build){
            if(b.block == RiftContent.rift && b.team == Vars.state.rules.defaultTeam && (found == null || b.id < found.id)) found = b;
        }
        return found;
    }

    private static int pack(int x, int y){
        return (x + 1024) * 2048 + (y + 1024);
    }

    private static String kindOf(Block block){
        if(block instanceof Conveyor) return "conveyor";
        if(block instanceof Wall) return "wall";
        return "block";
    }

    private static Block blockFor(String kind){
        switch(kind){
            case "conveyor": return Blocks.conveyor;
            case "wall": return Blocks.copperWall;
            default: return RiftContent.structure;
        }
    }

    /** Runs every 0.1 s on the game thread: player snapshot. */
    public void fastTick(){
        if(!connected()) return;
        if(!mirrors.isEmpty() && System.currentTimeMillis() - lastPlayers > 2000) clearMirrors();

        List<Object> list = new ArrayList<>();
        Building rift = findRift();
        if(rift != null){
            float range = RIFT_RADIUS + 0.5f;
            Groups.player.each(p -> {
                if(p.dead()) return;
                Unit u = p.unit();
                float dx = (u.x - rift.x) / Vars.tilesize, dy = (u.y - rift.y) / Vars.tilesize;
                if(Math.abs(dx) > range || Math.abs(dy) > range) return;
                Map<String, Object> e = new LinkedHashMap<>();
                e.put("id", String.valueOf(p.id));
                e.put("name", Strings.stripColors(p.name));
                e.put("x", Math.round(dx * 100f) / 100f);
                e.put("y", Math.round(dy * 100f) / 100f);
                list.add(e);
            });
        }
        send(Json.object("type", "players", "list", list));
    }

    /** Sends the structures Mindustry players built in the rift. */
    private void sendRift(){
        List<Object> tiles = new ArrayList<>();
        Building rift = findRift();
        if(rift != null){
            for(int dx = -RIFT_RADIUS; dx <= RIFT_RADIUS; dx++){
                for(int dy = -RIFT_RADIUS; dy <= RIFT_RADIUS; dy++){
                    if(dx == 0 && dy == 0) continue;
                    Tile tile = Vars.world.tile(rift.tileX() + dx, rift.tileY() + dy);
                    if(tile == null || tile.build == null || proxies.containsKey(pack(dx, dy))) continue;
                    Building b = tile.build;
                    if(b.team != Vars.state.rules.defaultTeam || b.block == RiftContent.rift) continue;
                    Map<String, Object> e = new LinkedHashMap<>();
                    e.put("x", dx);
                    e.put("y", dy);
                    e.put("kind", kindOf(b.block));
                    e.put("rot", b.block instanceof Conveyor ? b.rotation : 0);
                    tiles.add(e);
                }
            }
        }
        send(Json.object("type", "rift", "radius", rift == null ? 0 : RIFT_RADIUS, "tiles", tiles));
    }

    /** Makes the stand-ins match SS14's latest snapshot of its structures in the rift. */
    private void handleRift(Jval tiles){
        Building rift = findRift();
        if(rift == null || tiles == null || !tiles.isArray()){
            clearProxies();
            return;
        }

        Map<Integer, String> wanted = new HashMap<>();
        Map<Integer, int[]> where = new HashMap<>();
        for(Jval e : tiles.asArray()){
            int x = e.getInt("x", 99), y = e.getInt("y", 99);
            String kind = e.getString("kind", "");
            if(Math.abs(x) > RIFT_RADIUS || Math.abs(y) > RIFT_RADIUS || (x == 0 && y == 0)) continue;
            if(!kind.equals("conveyor") && !kind.equals("wall") && !kind.equals("block")) continue;
            int rot = ((e.getInt("rot", 0) % 4) + 4) % 4;
            wanted.put(pack(x, y), kind + ":" + rot);
            where.put(pack(x, y), new int[]{x, y, rot});
        }

        // Remove stand-ins SS14 no longer has.
        for(Integer key : new ArrayList<>(proxies.keySet())){
            if(wanted.containsKey(key) && wanted.get(key).equals(proxies.get(key))) continue;
            int x = key / 2048 - 1024, y = key % 2048 - 1024;
            Tile tile = Vars.world.tile(rift.tileX() + x, rift.tileY() + y);
            if(tile != null && tile.build != null) tile.setNet(Blocks.air);
            proxies.remove(key);
        }

        // Place missing ones, and put back any a player took apart.
        for(Map.Entry<Integer, String> w : wanted.entrySet()){
            int[] xyr = where.get(w.getKey());
            Tile tile = Vars.world.tile(rift.tileX() + xyr[0], rift.tileY() + xyr[1]);
            if(tile == null) continue;
            String kind = w.getValue().substring(0, w.getValue().indexOf(':'));
            Block block = blockFor(kind);

            if(proxies.containsKey(w.getKey())){
                if(tile.block() == block) continue;
                proxies.remove(w.getKey());
            }

            // A structure built here in Mindustry keeps its tile; terrain walls and deep water are skipped too.
            if(tile.block() != Blocks.air || tile.floor().isDeep()) continue;

            tile.setNet(block, Vars.state.rules.defaultTeam, kind.equals("conveyor") ? xyr[2] : 0);
            proxies.put(w.getKey(), w.getValue());
        }
    }

    private void clearProxies(){
        Building rift = findRift();
        if(rift != null){
            for(Integer key : proxies.keySet()){
                int x = key / 2048 - 1024, y = key % 2048 - 1024;
                Tile tile = Vars.world.tile(rift.tileX() + x, rift.tileY() + y);
                if(tile != null && tile.build != null) tile.setNet(Blocks.air);
            }
        }
        proxies.clear();
    }

    /** Places one hologram unit per SS14 person in the rift and removes the ones that left. */
    private void handlePlayers(Jval list){
        lastPlayers = System.currentTimeMillis();
        Building rift = findRift();
        if(rift == null || list == null || !list.isArray()){
            clearMirrors();
            return;
        }

        Set<String> present = new HashSet<>();
        for(Jval e : list.asArray()){
            String id = e.getString("id", null);
            if(id == null) continue;
            float x = (float)e.getDouble("x", Double.NaN), y = (float)e.getDouble("y", Double.NaN);
            if(Float.isNaN(x) || Float.isNaN(y) || Math.abs(x) > 500 || Math.abs(y) > 500) continue;
            present.add(id);

            float wx = rift.x + x * Vars.tilesize, wy = rift.y + y * Vars.tilesize;
            Unit u = mirrors.get(id);
            if(u == null || !u.isValid()){
                u = RiftContent.human.create(Vars.state.rules.defaultTeam);
                u.set(wx, wy);
                u.add();
                mirrors.put(id, u);
            }else{
                u.set(wx, wy);
            }
        }

        for(String id : new ArrayList<>(mirrors.keySet())){
            if(present.contains(id)) continue;
            Unit u = mirrors.remove(id);
            if(u != null && u.isValid()) u.remove();
        }
    }

    private void clearMirrors(){
        for(Unit u : mirrors.values()){
            if(u != null && u.isValid()) u.remove();
        }
        mirrors.clear();
    }

    private boolean send(String line){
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
        clearMirrors();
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
