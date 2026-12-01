package horizon.bridge;

import arc.Core;
import arc.Events;
import arc.files.Fi;
import arc.graphics.Color;
import arc.graphics.g2d.Draw;
import arc.graphics.g2d.Lines;
import arc.util.Time;
import arc.util.serialization.Jval;
import mindustry.game.EventType.Trigger;
import mindustry.graphics.Layer;
import arc.graphics.Pixmap;
import arc.graphics.Texture;
import arc.graphics.g2d.TextureRegion;
import arc.util.Log;
import mindustry.Vars;
import mindustry.gen.Call;

import java.util.*;

/**
 * Client side of the mod: receives the SS14 sprite sets the server relays, keeps them in a disk cache
 * (data folder / horizon-bridge-cache / &lt;hash&gt;) and turns each file into a texture. Nothing here runs on the
 * dedicated server.
 */
public final class RiftClient{
    private static final Map<String, String> readyHash = new HashMap<>();
    private static final Map<String, Map<String, TextureRegion>> textures = new HashMap<>();
    private static final Map<String, String> files = new HashMap<>(); // "key\nhash\nname" -> base64 being assembled
    private static final Map<String, String[]> fileChunks = new HashMap<>();
    private static final Map<String, Set<String>> received = new HashMap<>();
    private static final Set<String> requested = new HashSet<>();

    private RiftClient(){
    }

    // Latest SS14 scene and people around a rift block, relayed by the server.
    private static int sceneX, sceneY, peopleX, peopleY;
    private static Jval scene, people;
    private static final Map<String, Jval> metas = new HashMap<>();
    private static final Map<String, TextureRegion> frames = new HashMap<>();
    private static final Color lineColor = Color.valueOf("b496ff");
    private static final Color skin = Color.valueOf("e0b48c");

    public static void init(){
        Vars.netClient.addPacketHandler("hb-avail", RiftClient::onAvailable);
        Vars.netClient.addPacketHandler("hb-file", RiftClient::onFile);
        Vars.netClient.addPacketHandler("hb-scene", c -> {
            String[] p = c.split("\n", 3);
            if(p.length != 3) return;
            try{
                sceneX = Integer.parseInt(p[0]);
                sceneY = Integer.parseInt(p[1]);
                scene = Jval.read(p[2]);
            }catch(Exception e){
                scene = null;
            }
        });
        Vars.netClient.addPacketHandler("hb-people", c -> {
            String[] p = c.split("\n", 3);
            if(p.length != 3) return;
            try{
                peopleX = Integer.parseInt(p[0]);
                peopleY = Integer.parseInt(p[1]);
                people = Jval.read(p[2]);
            }catch(Exception e){
                people = null;
            }
        });
        Events.on(mindustry.game.EventType.WorldLoadEvent.class, e -> {
            scene = null;
            people = null;
        });
        Events.run(Trigger.draw, RiftClient::draw);
    }

    // ---- drawing ----

    private static Jval meta(String key){
        if(metas.containsKey(key)) return metas.get(key);
        String text = metaText(key);
        Jval m = null;
        try{
            if(text != null) m = Jval.read(text);
        }catch(Exception ignored){
        }
        if(m != null) metas.put(key, m);
        return m;
    }

    /**
     * The frame of an RSI state to show now: the direction for an SS14 rotation if the state has four directions
     * (S, N, E, W in RSI order), and the animation frame for the current time from the state's delays.
     * Returns the region and whether it already faces the right way.
     */
    private static TextureRegion frame(String key, String state, float rotation, boolean[] directional){
        TextureRegion sheet = region(key, state + ".png");
        Jval meta = meta(key);
        directional[0] = false;
        if(sheet == null || meta == null) return null;

        int w = meta.get("size").getInt("x", 32), h = meta.get("size").getInt("y", 32);
        int directions = 1;
        Jval delays = null;
        for(Jval st : meta.get("states").asArray()){
            if(state.equals(st.getString("name", ""))){
                directions = st.getInt("directions", 1);
                delays = st.get("delays");
                break;
            }
        }

        int dir = 0;
        if(directions >= 4){
            directional[0] = true;
            int q = ((Math.round(rotation / 90f) % 4) + 4) % 4; // 0 S, 1 E, 2 N, 3 W
            dir = new int[]{0, 2, 1, 3}[q];
        }

        int frameCount = 1, frameIndex = 0;
        if(delays != null && delays.isArray() && delays.asArray().size > dir){
            Jval d = delays.asArray().get(dir);
            frameCount = Math.max(1, d.asArray().size);
            float total = 0;
            for(Jval v : d.asArray()) total += v.asFloat();
            if(total > 0){
                float t = (Time.globalTime / 60f) % total;
                for(int i = 0; i < frameCount; i++){
                    t -= d.asArray().get(i).asFloat();
                    if(t < 0){
                        frameIndex = i;
                        break;
                    }
                }
            }
        }

        int cols = Math.max(1, sheet.width / w);
        int index = dir * frameCount + frameIndex;
        String id = key + "|" + state + "|" + index;
        TextureRegion r = frames.get(id);
        if(r == null){
            r = new TextureRegion(sheet.texture, (index % cols) * w, (index / cols) * h, w, h);
            frames.put(id, r);
        }
        return r;
    }

    private static void draw(){
        if(scene == null) return;
        float ts = Vars.tilesize;
        int hw = scene.getInt("w", 0), hh = scene.getInt("h", 0);
        boolean[] directional = {false};

        // SS14 floor of the west half, under everything Mindustry draws on the ground.
        Draw.z(Layer.blockUnder - 0.5f);
        Jval floors = scene.get("floors");
        if(floors != null && floors.isArray()){
            for(Jval f : floors.asArray()){
                TextureRegion tex = region(f.asArray().get(2).asString(), f.asArray().get(3).asString());
                if(tex == null) continue;
                String id = f.asArray().get(2).asString() + "|floor";
                TextureRegion tile = frames.get(id);
                if(tile == null){
                    int size = Math.min(tex.width, tex.height);
                    tile = new TextureRegion(tex.texture, 0, 0, size, size);
                    frames.put(id, tile);
                }
                Draw.rect(tile, (sceneX + f.asArray().get(0).asInt()) * ts, (sceneY + f.asArray().get(1).asInt()) * ts, ts, ts);
            }
        }

        // SS14 structures anywhere in the rift (their solid stand-ins draw nothing).
        Draw.z(Layer.block + 0.5f);
        Jval builds = scene.get("builds");
        if(builds != null && builds.isArray()){
            for(Jval b : builds.asArray()){
                float x = (sceneX + b.asArray().get(0).asInt()) * ts, y = (sceneY + b.asArray().get(1).asInt()) * ts;
                float rot = b.asArray().get(3).asFloat();
                for(Jval l : b.asArray().get(5).asArray()){
                    TextureRegion r = frame(l.asArray().get(0).asString(), l.asArray().get(1).asString(), rot, directional);
                    if(r == null) continue;
                    Draw.rect(r, x, y, r.width / 4f, r.height / 4f, directional[0] ? 0f : rot);
                }
            }
        }

        // SS14 people in the rift.
        if(people != null && people.isArray()){
            Draw.z(Layer.groundUnit + 1f);
            for(Jval p : people.asArray()){
                TextureRegion r = frame(p.getString("key", ""), p.getString("file", ""), 0f, directional);
                if(r == null) continue;
                Draw.color(skin);
                Draw.rect(r, (peopleX + p.getFloat("x", 0f)) * ts, (peopleY + p.getFloat("y", 0f)) * ts, r.width / 4f, r.height / 4f);
                Draw.color();
            }
        }

        // The line between the two worlds, along the west edge of the rift block.
        Draw.z(Layer.effect);
        float lx = (sceneX - 0.5f) * ts;
        Lines.stroke(2.5f, lineColor.cpy().a(0.3f));
        Lines.line(lx, (sceneY - hh - 0.5f) * ts, lx, (sceneY + hh + 0.5f) * ts);
        Lines.stroke(1f, lineColor);
        Lines.line(lx, (sceneY - hh - 0.5f) * ts, lx, (sceneY + hh + 0.5f) * ts);
        Draw.reset();
    }

    private static Fi cacheDir(){
        return Core.settings.getDataDirectory().child("horizon-bridge-cache");
    }

    public static boolean ready(String key){
        return textures.containsKey(key);
    }

    /** A texture of a ready SS14 sprite set by file name (e.g. "full.png" or "meta.json" is not a texture). */
    public static TextureRegion region(String key, String file){
        Map<String, TextureRegion> set = textures.get(key);
        return set == null ? null : set.get(file);
    }

    public static String metaText(String key){
        String hash = readyHash.get(key);
        if(hash == null) return null;
        Fi meta = cacheDir().child(hash).child("meta.json");
        return meta.exists() ? meta.readString() : null;
    }

    private static boolean safe(String s){
        return s != null && !s.isEmpty() && s.length() <= 128 && !s.contains("/") && !s.contains("\\") && !s.contains("..");
    }

    private static void onAvailable(String contents){
        String[] parts = contents.split("\n", 2);
        if(parts.length != 2 || !safe(parts[1])) return;
        String key = parts[0], hash = parts[1];
        if(hash.equals(readyHash.get(key))) return;

        Fi dir = cacheDir().child(hash);
        if(dir.child(".complete").exists()){
            load(key, hash, dir);
            return;
        }
        if(requested.add(key + "\n" + hash)) Call.serverPacketReliable("hb-req", key);
    }

    private static void onFile(String contents){
        // key, hash, name, fileIndex, fileCount, chunkIndex, chunkCount, data
        String[] p = contents.split("\n", 8);
        if(p.length != 8 || !safe(p[1]) || !safe(p[2])) return;
        String key = p[0], hash = p[1], name = p[2];
        int fileCount, chunkIndex, chunkCount;
        try{
            fileCount = Integer.parseInt(p[4]);
            chunkIndex = Integer.parseInt(p[5]);
            chunkCount = Integer.parseInt(p[6]);
        }catch(NumberFormatException e){
            return;
        }
        if(fileCount <= 0 || fileCount > 256 || chunkCount <= 0 || chunkCount > 512 || chunkIndex < 0 || chunkIndex >= chunkCount) return;

        String fileId = key + "\n" + hash + "\n" + name;
        String[] chunks = fileChunks.computeIfAbsent(fileId, k -> new String[chunkCount]);
        if(chunks.length != chunkCount) return;
        chunks[chunkIndex] = p[7];
        for(String c : chunks) if(c == null) return;

        StringBuilder whole = new StringBuilder();
        for(String c : chunks) whole.append(c);
        fileChunks.remove(fileId);

        Fi dir = cacheDir().child(hash);
        try{
            dir.child(name).writeBytes(Base64.getDecoder().decode(whole.toString()));
        }catch(IllegalArgumentException e){
            return;
        }

        Set<String> got = received.computeIfAbsent(key + "\n" + hash, k -> new HashSet<>());
        got.add(name);
        if(got.size() < fileCount) return;

        received.remove(key + "\n" + hash);
        dir.child(".complete").writeString("");
        load(key, hash, dir);
    }

    private static void load(String key, String hash, Fi dir){
        Map<String, TextureRegion> set = new HashMap<>();
        for(Fi f : dir.list()){
            if(!f.extEquals("png")) continue;
            try{
                set.put(f.name(), new TextureRegion(new Texture(new Pixmap(f.readBytes()))));
            }catch(Exception e){
                Log.err("[horizon-bridge] Bad SS14 sprite @/@: @", key, f.name(), e.getMessage());
            }
        }
        textures.put(key, set);
        readyHash.put(key, hash);
        metas.remove(key);
        frames.keySet().removeIf(k -> k.startsWith(key + "|"));
    }
}
