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
import mindustry.type.Item;
import mindustry.world.Tile;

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
        Vars.netClient.addPacketHandler("hb-chunk", RiftClient::onChunk);
        Vars.netClient.addPacketHandler("hb-scene", RiftClient::onScene);
        Vars.netClient.addPacketHandler("hb-people", RiftClient::onPeople);
        Vars.netClient.addPacketHandler("hb-parcels", RiftClient::onParcels);
        Vars.netClient.addPacketHandler("hb-planet", RiftClient::onPlanet);
        Vars.netClient.addPacketHandler("hb-planet-diff", RiftClient::onPlanetDiff);
        Vars.netClient.addPacketHandler("hb-planet-mobs", RiftClient::onPlanetMobs);
        Vars.netClient.addPacketHandler("hb-planet-loose", RiftClient::onPlanetLoose);
        Vars.netClient.addPacketHandler("hb-ss14-panel", RiftClient::onSs14Panel);
        Vars.netClient.addPacketHandler("hb-planet-fx", RiftClient::onPlanetFx);
        Events.on(mindustry.game.EventType.WorldLoadEvent.class, e -> {
            scene = null;
            if(Vars.world.width() != planetW || Vars.world.height() != planetH) planetFloors = null;
            planetMobs = null;
            planetLoose = null;
            planetFx = null;
            people = null;
            chunks.clear();
        });
        Events.run(Trigger.draw, RiftClient::draw);
    }

    // Big packets arrive in parts (see BridgeServer.relay): seq -> parts.
    private static final Map<String, String[]> chunks = new HashMap<>();

    private static void onChunk(String c){
        String[] p = c.split("\n", 5);
        if(p.length != 5) return;
        int index, count;
        try{
            index = Integer.parseInt(p[2]);
            count = Integer.parseInt(p[3]);
        }catch(NumberFormatException e){
            return;
        }
        if(count <= 0 || count > 256 || index < 0 || index >= count) return;
        String id = p[0] + "\n" + p[1];
        String[] parts = chunks.computeIfAbsent(id, k -> new String[count]);
        if(parts.length != count) return;
        parts[index] = p[4];
        for(String part : parts) if(part == null) return;
        chunks.remove(id);
        // Older, unfinished packets of the same kind are stale now.
        chunks.keySet().removeIf(k -> k.endsWith("\n" + p[1]));
        String whole = String.join("", parts);
        if(p[1].equals("hb-scene")) onScene(whole);
        else if(p[1].equals("hb-people")) onPeople(whole);
        else if(p[1].equals("hb-parcels")) onParcels(whole);
        else if(p[1].equals("hb-planet")) onPlanet(whole);
        else if(p[1].equals("hb-planet-diff")) onPlanetDiff(whole);
        else if(p[1].equals("hb-planet-mobs")) onPlanetMobs(whole);
        else if(p[1].equals("hb-planet-loose")) onPlanetLoose(whole);
        else if(p[1].equals("hb-planet-fx")) onPlanetFx(whole);
    }

    // ---- parcels: each slot item is drawn as the SS14 thing inside it ----

    private static final Map<Integer, Jval> parcelLayers = new HashMap<>();
    private static final Set<Integer> parcelPending = new HashSet<>();
    private static final Map<Integer, Texture> parcelTextures = new HashMap<>();

    private static void onParcels(String c){
        Jval all;
        try{
            all = Jval.read(c);
        }catch(Exception e){
            return;
        }
        if(!all.isObject()) return;
        Map<Integer, Jval> next = new HashMap<>();
        for(var e : all.asObject()){
            try{
                int slot = Integer.parseInt(e.key);
                if(slot >= 0 && slot < RiftContent.PARCEL_SLOTS) next.put(slot, e.value);
            }catch(NumberFormatException ignored){
            }
        }
        for(int slot : new ArrayList<>(parcelLayers.keySet())){
            if(!next.containsKey(slot)) setParcelIcon(slot, null);
        }
        for(Map.Entry<Integer, Jval> e : next.entrySet()){
            Jval old = parcelLayers.get(e.getKey());
            if(old == null || !old.toString().equals(e.getValue().toString())) parcelPending.add(e.getKey());
        }
        parcelLayers.clear();
        parcelLayers.putAll(next);
    }

    private static void setParcelIcon(int slot, TextureRegion region){
        Item item = RiftContent.parcels[slot];
        Texture old = parcelTextures.remove(slot);
        if(old != null) old.dispose();
        TextureRegion icon = region != null ? region : Core.atlas.find(RiftContent.PARCEL_ICON);
        item.fullIcon = icon;
        item.uiIcon = icon;
        if(region != null) parcelTextures.put(slot, region.texture);
    }

    /** Builds the icons whose SS14 sprites have arrived. */
    private static void updateParcels(){
        if(parcelPending.isEmpty()) return;
        for(int slot : new ArrayList<>(parcelPending)){
            Jval layers = parcelLayers.get(slot);
            if(layers == null){
                parcelPending.remove(slot);
                continue;
            }
            Pixmap icon = compose(layers);
            if(icon == null) continue;
            setParcelIcon(slot, new TextureRegion(new Texture(icon)));
            icon.dispose();
            parcelPending.remove(slot);
        }
    }

    /**
     * One picture of an SS14 thing from its layers ([key, state, dir, color]): the first frame of each state, facing
     * the layer's direction (south if it follows the rotation), tinted and stacked. Null until every set has arrived.
     */
    private static Pixmap compose(Jval layers){
        if(!layers.isArray() || layers.asArray().isEmpty()) return null;
        Pixmap result = null;
        Color tint = new Color(), px = new Color(), under = new Color();
        for(Jval l : layers.asArray()){
            var a = l.asArray();
            if(a.size < 2) continue;
            String key = a.get(0).asString(), state = a.get(1).asString();
            int dir = a.size > 2 && a.get(2).isNumber() ? Math.max(0, a.get(2).asInt()) : 0;
            String color = a.size > 3 && a.get(3).isString() ? a.get(3).asString() : null;
            String hash = readyHash.get(key);
            Jval meta = meta(key);
            if(hash == null || meta == null){
                if(result != null) result.dispose();
                return null;
            }
            Fi file = cacheDir().child(hash).child(state + ".png");
            if(!safe(state + ".png") || !file.exists()) continue;

            int w = meta.get("size").getInt("x", 32), h = meta.get("size").getInt("y", 32);
            int directions = 1, frameCount = 1;
            for(Jval st : meta.get("states").asArray()){
                if(!state.equals(st.getString("name", ""))) continue;
                directions = st.getInt("directions", 1);
                Jval delays = st.get("delays");
                if(delays != null && delays.isArray() && delays.asArray().size > 0) frameCount = Math.max(1, delays.asArray().get(0).asArray().size);
            }
            if(dir >= directions) dir = 0;

            Pixmap sheet = new Pixmap(file);
            int cols = Math.max(1, sheet.width / w), index = dir * frameCount;
            int ox = (index % cols) * w, oy = (index / cols) * h;
            if(result == null) result = new Pixmap(w, h);
            tint.set(tint(color));
            for(int y = 0; y < Math.min(h, result.height); y++){
                for(int x = 0; x < Math.min(w, result.width); x++){
                    if(ox + x >= sheet.width || oy + y >= sheet.height) continue;
                    px.set(sheet.get(ox + x, oy + y)).mul(tint);
                    if(px.a <= 0f) continue;
                    under.set(result.get(x, y));
                    float alpha = px.a + under.a * (1f - px.a);
                    under.set(
                        (px.r * px.a + under.r * under.a * (1f - px.a)) / alpha,
                        (px.g * px.a + under.g * under.a * (1f - px.a)) / alpha,
                        (px.b * px.a + under.b * under.a * (1f - px.a)) / alpha, alpha);
                    result.set(x, y, under);
                }
            }
            sheet.dispose();
        }
        return result;
    }

    private static void onScene(String c){
        String[] p = c.split("\n", 3);
        if(p.length != 3) return;
        try{
            sceneX = Integer.parseInt(p[0]);
            sceneY = Integer.parseInt(p[1]);
            scene = Jval.read(p[2]);
        }catch(Exception e){
            scene = null;
        }
    }

    private static void onPeople(String c){
        String[] p = c.split("\n", 3);
        if(p.length != 3) return;
        try{
            peopleX = Integer.parseInt(p[0]);
            peopleY = Integer.parseInt(p[1]);
            people = Jval.read(p[2]);
        }catch(Exception e){
            people = null;
        }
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
        return frame(key, state, rotation, -1, directional);
    }

    /** As above, but a fixed RSI direction (0 S, 1 N, 2 E, 3 W) wins over the rotation when it is 0..3. */
    private static TextureRegion frame(String key, String state, float rotation, int fixedDir, boolean[] directional){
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
            if(fixedDir >= 0 && fixedDir < 4){
                dir = fixedDir;
            }else{
                int q = ((Math.round(rotation / 90f) % 4) + 4) % 4; // 0 S, 1 E, 2 N, 3 W
                dir = new int[]{0, 2, 1, 3}[q];
            }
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

    private static final Map<String, Color> colors = new HashMap<>();

    private static Color tint(String hex){
        if(hex == null || hex.isEmpty()) return Color.white;
        return colors.computeIfAbsent(hex, h -> {
            try{
                return Color.valueOf(h);
            }catch(Exception e){
                return Color.white;
            }
        });
    }

    /** Draws scene layers: [key, state] or [key, state, dir, color]. Returns how many were drawn. */
    private static int drawLayers(Jval layers, float x, float y, float rot, boolean[] directional){
        if(layers == null || !layers.isArray()) return 0;
        int drawn = 0;
        for(Jval l : layers.asArray()){
            var a = l.asArray();
            if(a.size < 2) continue;
            int dir = a.size > 2 && a.get(2).isNumber() ? a.get(2).asInt() : -1;
            String color = a.size > 3 && a.get(3).isString() ? a.get(3).asString() : null;
            TextureRegion r = frame(a.get(0).asString(), a.get(1).asString(), rot, dir, directional);
            if(r == null) continue;
            float ox = 0f, oy = 0f;
            if(a.size > 4 && a.get(4).isArray() && a.get(4).asArray().size >= 2){
                ox = a.get(4).asArray().get(0).asFloat() * Vars.tilesize;
                oy = a.get(4).asArray().get(1).asFloat() * Vars.tilesize;
            }
            Draw.color(tint(color));
            Draw.rect(r, x + ox, y + oy, r.width / 4f, r.height / 4f, directional[0] ? 0f : rot);
            drawn++;
        }
        Draw.color();
        return drawn;
    }

    // ---- the SS14 planet as the map (PlanetLink) ----

    private static int planetW, planetH;
    private static int[] planetFloors, planetLooks;
    private static final List<Jval> planetFloorKeys = new ArrayList<>(), planetLookList = new ArrayList<>();

    private static void onPlanet(String c){
        try{
            Jval m = Jval.read(c);
            int w = m.getInt("w", 0), h = m.getInt("h", 0);
            if(w <= 0 || h <= 0 || w > 500 || h > 500) return;
            planetFloorKeys.clear();
            planetLookList.clear();
            for(Jval k : m.get("floorKeys").asArray()) planetFloorKeys.add(k);
            for(Jval l : m.get("looks").asArray()) planetLookList.add(l);
            int[] floors = new int[w * h], looks = new int[w * h];
            boolean[] doors = new boolean[w * h];
            Arrays.fill(floors, -1);
            Arrays.fill(looks, -1);
            int i = 0;
            for(Jval v : m.get("floors").asArray()){
                if(i >= floors.length) break;
                floors[i++] = v.asInt();
            }
            for(Jval cell : m.get("cells").asArray()){
                var a = cell.asArray();
                int x = a.get(0).asInt(), y = a.get(1).asInt();
                if(x >= 0 && y >= 0 && x < w && y < h){
                    looks[y * w + x] = a.get(3).asInt();
                    doors[y * w + x] = a.get(2).asString().equals("door-open");
                }
            }
            planetDoorsOpen = doors;
            planetW = w;
            planetH = h;
            planetFloors = floors;
            planetLooks = looks;
        }catch(Exception e){
            Log.err("[horizon-bridge] Bad planet data: @", e.getMessage());
        }
    }

    /** Planet doors SS14 has open: units walk through them (Mindustry clients move their own unit). */
    private static boolean[] planetDoorsOpen;

    public static boolean planetDoorOpen(int x, int y){
        boolean[] d = planetDoorsOpen;
        return d != null && x >= 0 && y >= 0 && x < planetW && y < planetH && x + y * planetW < d.length && d[y * planetW + x];
    }

    private static void onPlanetDiff(String c){
        if(planetFloors == null) return;
        try{
            Jval m = Jval.read(c);
            Jval fk = m.get("floorKeys"), lk = m.get("looks"), fl = m.get("floors"), cells = m.get("cells");
            if(fk != null && fk.isArray()) for(Jval k : fk.asArray()) planetFloorKeys.add(k);
            if(lk != null && lk.isArray()) for(Jval l : lk.asArray()) planetLookList.add(l);
            if(fl != null && fl.isArray()) for(Jval f : fl.asArray()){
                var a = f.asArray();
                int x = a.get(0).asInt(), y = a.get(1).asInt();
                if(x >= 0 && y >= 0 && x < planetW && y < planetH) planetFloors[y * planetW + x] = a.get(2).asInt();
            }
            if(cells != null && cells.isArray()) for(Jval cell : cells.asArray()){
                var a = cell.asArray();
                int x = a.get(0).asInt(), y = a.get(1).asInt();
                if(x >= 0 && y >= 0 && x < planetW && y < planetH){
                    planetLooks[y * planetW + x] = a.get(3).asInt();
                    planetDoorsOpen[y * planetW + x] = a.get(2).asString().equals("door-open");
                }
            }
        }catch(Exception e){
            Log.err("[horizon-bridge] Bad planet change: @", e.getMessage());
        }
    }

    private static Jval planetMobs, planetFx;

    private static void onPlanetFx(String c){
        try{
            planetFx = Jval.read(c);
        }catch(Exception e){
            planetFx = null;
        }
    }

    /**
     * SS14's projectiles and effects (sparks, flashes, smoke) with their SS14 sprites, and the fire of its explosions,
     * each tile with the fire.rsi frame SS14 shows, animated as there.
     */
    private static void drawPlanetFx(){
        Jval fx = planetFx;
        if(fx == null || planetFloors == null) return;
        float ts = Vars.tilesize;
        boolean[] directional = {false};

        Jval fire = fx.get("fire");
        if(fire != null && fire.isArray()){
            Draw.z(Layer.effect - 1f);
            for(Jval f : fire.asArray()){
                var a = f.asArray();
                if(a.size < 4) continue;
                TextureRegion r = frame(a.get(2).asString(), a.get(3).asString(), 0f, 0, directional);
                if(r == null) continue;
                Draw.color(a.size > 4 && a.get(4).isString() ? tint(a.get(4).asString()) : Color.white);
                Draw.rect(r, a.get(0).asFloat() * ts, a.get(1).asFloat() * ts, ts, ts);
            }
            Draw.color();
        }

        Jval items = fx.get("items");
        if(items != null && items.isArray()){
            Draw.z(Layer.bullet);
            for(Jval i : items.asArray()){
                var a = i.asArray();
                if(a.size < 4) continue;
                drawLayers(a.get(3), a.get(0).asFloat() * ts, a.get(1).asFloat() * ts, a.get(2).asFloat(), directional);
            }
        }
        Draw.reset();
    }

    private static void onPlanetMobs(String c){
        try{
            planetMobs = Jval.read(c);
        }catch(Exception e){
            planetMobs = null;
            planetFx = null;
        }
    }

    /** SS14 mobs on the planet (NanoTrasen and Syndicate), drawn with their SS14 sprites where their units stand. */
    private static Jval planetLoose;

    // ---- the panel of an SS14 machine ----

    private static arc.scene.ui.layout.Table panelTable;
    private static mindustry.gen.Building panelBuild;

    /**
     * An SS14 building's panel, opened by tapping it (Mindustry's own configuration panel): SS14 is asked what to
     * show, and its lines and actions fill the panel when the answer comes.
     */
    public static void openSs14Panel(mindustry.gen.Building build, arc.scene.ui.layout.Table table){
        panelBuild = build;
        panelTable = table;
        table.clear();
        table.background(mindustry.ui.Styles.black6);
        table.add("SS14…").pad(6f);
        askPanel(build);
    }

    private static void askPanel(mindustry.gen.Building build){
        Call.serverPacketReliable("hb-ss14-panel", build.tile.x + "," + build.tile.y);
    }

    private static void onSs14Panel(String c){
        Jval msg;
        try{
            msg = Jval.read(c);
        }catch(Exception e){
            return;
        }
        Core.app.post(() -> fillPanel(msg));
    }

    private static void fillPanel(Jval msg){
        mindustry.gen.Building build = panelBuild;
        arc.scene.ui.layout.Table table = panelTable;
        if(build == null || table == null || build.tile.x != msg.getInt("x", -1) || build.tile.y != msg.getInt("y", -1)
            || Vars.control.input.config.getSelected() != build) return;

        table.clear();
        table.background(mindustry.ui.Styles.black6);
        table.defaults().left().growX().pad(2f);
        table.add("[accent]" + plain(msg.getString("title", ""))).row();
        Jval lines = msg.get("lines");
        if(lines != null && lines.isArray()) for(Jval l : lines.asArray()) table.add(plain(l.asString())).row();
        Jval actions = msg.get("actions");
        if(actions != null && actions.isArray()){
            arc.scene.ui.layout.Table buttons = new arc.scene.ui.layout.Table();
            int i = 0;
            for(Jval a : actions.asArray()){
                if(!a.isArray() || a.asArray().size < 2) continue;
                String action = a.asArray().get(0).asString(), label = plain(a.asArray().get(1).asString());
                buttons.button(label, mindustry.ui.Styles.flatBordert, () -> {
                    Call.serverPacketReliable("hb-ss14-act", build.tile.x + "," + build.tile.y + "," + action);
                }).growX().height(40f).pad(1f);
                if(++i % 2 == 0) buttons.row();
            }
            arc.scene.ui.ScrollPane pane = new arc.scene.ui.ScrollPane(buttons, mindustry.ui.Styles.smallPane);
            table.add(pane).maxHeight(300f).width(420f).row();
        }
        table.pack();
    }

    /** SS14 text shown as it is: Mindustry reads [ as the start of a colour. */
    private static String plain(String s){
        return s == null ? "" : s.replace("[", "[[");
    }

    private static void onPlanetLoose(String c){
        try{
            planetLoose = Jval.read(c);
        }catch(Exception e){
            planetLoose = null;
        }
    }

    /** SS14 things lying on the planet, with their SS14 sprites, on the ground under units. */
    private static void drawPlanetLoose(){
        Jval list = planetLoose;
        if(list == null || !list.isArray() || planetFloors == null) return;
        float ts = Vars.tilesize;
        boolean[] directional = {false};
        Draw.z(Layer.blockUnder + 0.6f);
        for(Jval m : list.asArray()){
            var a = m.asArray();
            if(a.size < 4) continue;
            drawLayers(a.get(3), a.get(1).asFloat() * ts, a.get(2).asFloat() * ts, 0f, directional);
        }
        Draw.reset();
    }

    private static void drawPlanetMobs(){
        Jval mobs = planetMobs;
        if(mobs == null || !mobs.isArray() || planetFloors == null) return;
        float ts = Vars.tilesize;
        boolean[] directional = {false};
        Draw.z(Layer.groundUnit + 1f);
        for(Jval m : mobs.asArray()){
            var a = m.asArray();
            if(a.size < 6) continue;
            drawLayers(a.get(5), a.get(1).asFloat() * ts, a.get(2).asFloat() * ts, a.get(4).asFloat(), directional);
        }
        Draw.reset();
    }

    /** Whether the client draws an SS14 thing on this tile of the planet map. */
    public static boolean planetDraws(int x, int y){
        int[] looks = planetLooks;
        if(looks == null || x < 0 || y < 0 || x >= planetW || y >= planetH) return false;
        int l = looks[y * planetW + x];
        return l >= 0 && l < planetLookList.size();
    }

    /** One variant of an SS14 floor texture (variants side by side, one tile each). */
    private static TextureRegion floorRegion(String key, int variant){
        String id = key + "|floor|" + variant;
        TextureRegion tile = frames.get(id);
        if(tile != null) return tile;
        TextureRegion tex = region(key, "texture.png");
        if(tex == null) return null;
        int size = Math.min(tex.width, tex.height);
        int columns = Math.max(1, tex.width / size);
        int v = Math.max(0, Math.min(variant, columns - 1));
        tile = new TextureRegion(tex.texture, v * size, 0, size, size);
        frames.put(id, tile);
        return tile;
    }

    /** The planet as SS14 shows it, only the part on screen: floors under everything, then rock, trees, buildings. */
    private static void drawPlanet(){
        if(planetFloors == null || Vars.world.width() != planetW || Vars.world.height() != planetH) return;
        float ts = Vars.tilesize;
        var cam = Core.camera;
        int x0 = Math.max(0, (int)((cam.position.x - cam.width / 2f) / ts) - 2), x1 = Math.min(planetW - 1, (int)((cam.position.x + cam.width / 2f) / ts) + 2);
        int y0 = Math.max(0, (int)((cam.position.y - cam.height / 2f) / ts) - 2), y1 = Math.min(planetH - 1, (int)((cam.position.y + cam.height / 2f) / ts) + 3);
        boolean[] directional = {false};

        Draw.z(Layer.floor + 0.5f);
        for(int y = y0; y <= y1; y++){
            for(int x = x0; x <= x1; x++){
                int f = planetFloors[y * planetW + x];
                if(f < 0 || f >= planetFloorKeys.size()) continue;
                var k = planetFloorKeys.get(f).asArray();
                TextureRegion r = floorRegion(k.get(0).asString(), k.size > 1 ? k.get(1).asInt() : 0);
                if(r != null) Draw.rect(r, x * ts, y * ts, ts, ts);
            }
        }

        // Top rows first, so a tall tree further south overlaps the one behind it, as in SS14.
        Draw.z(Layer.block + 0.4f);
        for(int y = y1; y >= y0; y--){
            for(int x = x0; x <= x1; x++){
                int l = planetLooks[y * planetW + x];
                if(l < 0 || l >= planetLookList.size()) continue;
                Tile tile = Vars.world.tile(x, y);
                if(tile != null && tile.build != null && !(tile.block() instanceof RiftContent.PlanetStructure)) continue; // a Mindustry player's building stands there now
                drawLayers(planetLookList.get(l), x * ts, y * ts, 0f, directional);
            }
        }
        Draw.reset();
    }

    private static void draw(){
        updateParcels();
        drawPlanet();
        drawPlanetLoose();
        drawPlanetMobs();
        drawPlanetFx();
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
                drawLayers(b.asArray().get(5), x, y, rot, directional);
            }
        }

        // Loose SS14 things lying in the rift; a drone picks one up by tapping it.
        Jval loose = scene.get("loose");
        if(loose != null && loose.isArray()){
            Draw.z(Layer.blockUnder + 0.5f);
            for(Jval e : loose.asArray()){
                if(!e.isArray() || e.asArray().size < 4) continue;
                float x = (sceneX + e.asArray().get(1).asFloat()) * ts, y = (sceneY + e.asArray().get(2).asFloat()) * ts;
                drawLayers(e.asArray().get(3), x, y, 0f, directional);
            }
        }

        // SS14 people in the rift.
        if(people != null && people.isArray()){
            Draw.z(Layer.groundUnit + 1f);
            for(Jval p : people.asArray()){
                float px = (peopleX + p.getFloat("x", 0f)) * ts, py = (peopleY + p.getFloat("y", 0f)) * ts;
                // The person as SS14 draws them: body parts, markings and clothing; else a plain body while those load.
                if(drawLayers(p.get("layers"), px, py, p.getFloat("rot", 0f), directional) > 0) continue;
                TextureRegion r = frame(p.getString("key", ""), p.getString("file", ""), 0f, directional);
                if(r == null) continue;
                Draw.color(skin);
                Draw.rect(r, px, py, r.width / 4f, r.height / 4f);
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
