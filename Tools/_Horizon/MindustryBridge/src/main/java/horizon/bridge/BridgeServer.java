package horizon.bridge;

import arc.Core;
import arc.util.Log;
import arc.util.serialization.Jval;
import mindustry.Vars;
import mindustry.type.Item;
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
    public static final int VERSION = 1;
    public static final int MAX_UNACKED = 64;
    private static final long PING_MS = 5000, DEAD_MS = 15000, HELLO_MS = 5000, NACK_RETRY_MS = 2000;
    private static final int MAX_LINE = 64 * 1024, SEEN_CAPACITY = 4096;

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
