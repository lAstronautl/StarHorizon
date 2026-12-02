package horizon.bridge;

import arc.util.Log;
import arc.util.serialization.Jval;
import mindustry.Vars;
import mindustry.content.Blocks;
import mindustry.content.Items;
import mindustry.game.Rules;
import mindustry.game.Team;
import mindustry.gen.Player;
import mindustry.net.WorldReloader;
import mindustry.type.ItemStack;
import mindustry.world.Block;
import mindustry.world.Tile;

import java.util.*;

/**
 * The SS14 planet as this server's map, kept in step with it.
 *
 * SS14 sends a square of its planet around the outpost (`planet`), then what changes on it (`planet-diff`). Each cell
 * is ground or water with an SS14 floor, and maybe a thing standing on it: rock (a static wall nobody can remove,
 * which every unit goes around) or anything else (trees, SS14 buildings: a prop the player's drone can break, which
 * enemy units neither shoot nor walk through). The Mindustry core stands where the outpost is, enemy waves come from
 * the map's edges and walk around everything to reach it. When a drone breaks a prop, SS14 is told (`planet-break`)
 * and the thing goes there too.
 *
 * Clients get the same data (`hb-planet`, `hb-planet-diff`) and draw every cell with SS14's own sprites (RiftClient).
 */
public final class PlanetLink{
    public static final int NONE = 0, ROCK = 1, TREE = 2, WATER = 3;
    private static final int CORE_CLEAR = 3; // tiles kept clear around the core's centre

    private final BridgeServer bridge;
    private boolean active;
    private int width, height;
    /** Floor palette: [key, variant] as JSON. */
    private final List<String> floorKeys = new ArrayList<>();
    /** Look palette: SS14 layers as JSON. */
    private final List<String> looks = new ArrayList<>();
    private int[] floors, kinds, lookOf;

    PlanetLink(BridgeServer bridge){
        this.bridge = bridge;
    }

    public boolean active(){
        return active;
    }

    private static int kindOf(String kind){
        switch(kind){
            case "rock": return ROCK;
            case "tree": return TREE;
            case "water": return WATER;
            default: return NONE;
        }
    }

    private static String kindName(int kind){
        switch(kind){
            case ROCK: return "rock";
            case TREE: return "tree";
            case WATER: return "water";
            default: return "";
        }
    }

    // ---- from SS14 ----

    /** The whole planet square. A new size (or the first one) builds the map; otherwise it is applied as changes. */
    public void handleFull(Jval msg){
        int w = msg.getInt("w", 0), h = msg.getInt("h", 0);
        if(w < 16 || h < 16 || w > 500 || h > 500) return;

        floorKeys.clear();
        looks.clear();
        Jval fk = msg.get("floorKeys"), lk = msg.get("looks");
        if(fk != null && fk.isArray()) for(Jval k : fk.asArray()) floorKeys.add(k.toString(Jval.Jformat.plain));
        if(lk != null && lk.isArray()) for(Jval l : lk.asArray()){
            looks.add(l.toString(Jval.Jformat.plain));
            requestLayers(l);
        }
        for(Jval k : fk == null || !fk.isArray() ? new ArrayList<Jval>() : listOf(fk)){
            if(k.isArray() && k.asArray().size >= 1) bridge.requestSs14(k.asArray().get(0).asString());
        }

        int[] newFloors = new int[w * h], newKinds = new int[w * h], newLooks = new int[w * h];
        Arrays.fill(newFloors, -1);
        Arrays.fill(newLooks, -1);
        Jval fl = msg.get("floors");
        if(fl != null && fl.isArray()){
            int i = 0;
            for(Jval v : fl.asArray()){
                if(i >= newFloors.length) break;
                newFloors[i++] = v.asInt();
            }
        }
        Jval cells = msg.get("cells");
        if(cells != null && cells.isArray()){
            for(Jval c : cells.asArray()){
                if(!c.isArray() || c.asArray().size < 4) continue;
                int x = c.asArray().get(0).asInt(), y = c.asArray().get(1).asInt();
                if(x < 0 || y < 0 || x >= w || y >= h) continue;
                newKinds[y * w + x] = kindOf(c.asArray().get(2).asString());
                newLooks[y * w + x] = c.asArray().get(3).asInt();
            }
        }

        boolean rebuild = !active || w != width || h != height || Vars.state.isMenu() || Vars.world.width() != w || Vars.world.height() != h;
        width = w;
        height = h;
        floors = newFloors;
        kinds = newKinds;
        lookOf = newLooks;
        active = true;

        if(rebuild){
            buildWorld();
        }else{
            for(int y = 0; y < h; y++) for(int x = 0; x < w; x++) applyCell(x, y);
        }
        bridge.relay("hb-planet", clientJson());
    }

    /** Changes since the last message: new palette entries, floors and cells. */
    public void handleDiff(Jval msg){
        if(!active) return;
        Jval fk = msg.get("floorKeys"), lk = msg.get("looks");
        if(fk != null && fk.isArray()) for(Jval k : fk.asArray()){
            floorKeys.add(k.toString(Jval.Jformat.plain));
            if(k.isArray() && k.asArray().size >= 1) bridge.requestSs14(k.asArray().get(0).asString());
        }
        if(lk != null && lk.isArray()) for(Jval l : lk.asArray()){
            looks.add(l.toString(Jval.Jformat.plain));
            requestLayers(l);
        }

        Jval fl = msg.get("floors");
        if(fl != null && fl.isArray()){
            for(Jval f : fl.asArray()){
                if(!f.isArray() || f.asArray().size < 3) continue;
                int x = f.asArray().get(0).asInt(), y = f.asArray().get(1).asInt();
                if(x < 0 || y < 0 || x >= width || y >= height) continue;
                floors[y * width + x] = f.asArray().get(2).asInt();
            }
        }
        Jval cells = msg.get("cells");
        if(cells != null && cells.isArray()){
            for(Jval c : cells.asArray()){
                if(!c.isArray() || c.asArray().size < 4) continue;
                int x = c.asArray().get(0).asInt(), y = c.asArray().get(1).asInt();
                if(x < 0 || y < 0 || x >= width || y >= height) continue;
                kinds[y * width + x] = kindOf(c.asArray().get(2).asString());
                lookOf[y * width + x] = c.asArray().get(3).asInt();
                applyCell(x, y);
            }
        }
        bridge.relay("hb-planet-diff", msg.toString(Jval.Jformat.plain));
    }

    private void requestLayers(Jval layers){
        if(layers == null || !layers.isArray()) return;
        for(Jval l : layers.asArray()) if(l.isArray() && l.asArray().size >= 1) bridge.requestSs14(l.asArray().get(0).asString());
    }

    private static List<Jval> listOf(Jval array){
        List<Jval> out = new ArrayList<>();
        for(Jval v : array.asArray()) out.add(v);
        return out;
    }

    // ---- the Mindustry map ----

    private Block wallFor(int kind){
        return kind == ROCK ? RiftContent.planetRock : kind == TREE ? RiftContent.planetTree : Blocks.air;
    }

    private Block floorFor(int kind){
        return kind == WATER ? RiftContent.planetWater : RiftContent.planetGround;
    }

    private boolean nearCore(int x, int y){
        return Math.abs(x - width / 2) <= CORE_CLEAR && Math.abs(y - height / 2) <= CORE_CLEAR;
    }

    /** Brings one map tile in line with the SS14 cell; Mindustry's own buildings on it stay. */
    private void applyCell(int x, int y){
        Tile tile = Vars.world.tile(x, y);
        if(tile == null) return;
        int kind = kinds[y * width + x];
        Block floor = floorFor(kind);
        if(tile.floor() != floor && tile.build == null) tile.setFloorNet(floor);
        if(tile.build != null || nearCore(x, y)) return;
        Block wall = wallFor(kind);
        if(tile.block() != wall) tile.setNet(wall);
    }

    private void buildWorld(){
        Log.info("[horizon-bridge] Building the SS14 planet map, @x@", width, height);
        WorldReloader reloader = new WorldReloader();
        reloader.begin();

        Vars.world.loadGenerator(width, height, tiles -> {
            for(int y = 0; y < height; y++){
                for(int x = 0; x < width; x++){
                    int kind = kinds[y * width + x];
                    Block wall = nearCore(x, y) ? Blocks.air : wallFor(kind);
                    Block floor = nearCore(x, y) ? RiftContent.planetGround : floorFor(kind);
                    tiles.set(x, y, new Tile(x, y, floor.id, Blocks.air.id, wall.id));
                }
            }

            tiles.getn(width / 2, height / 2).setBlock(Blocks.coreShard, Team.sharded);

            // Waves come from the middle of each edge, from the first open ground inward.
            int[][] starts = {{width / 2, 2, 0, 1}, {width / 2, height - 3, 0, -1}, {2, height / 2, 1, 0}, {width - 3, height / 2, -1, 0}};
            for(int[] s : starts){
                for(int step = 0; step < Math.min(width, height) / 2 - CORE_CLEAR - 2; step++){
                    int x = s[0] + s[2] * step, y = s[1] + s[3] * step;
                    Tile t = tiles.get(x, y);
                    if(t != null && t.block() == Blocks.air && !t.floor().isDeep()){
                        t.setOverlay(Blocks.spawn);
                        break;
                    }
                }
            }
        });

        Rules rules = new Rules();
        rules.waves = true;
        rules.waveTimer = true;
        rules.waveSpacing = 2 * 60 * 60f;
        rules.initialWaveSpacing = 3 * 60 * 60f;
        rules.spawns = Vars.waves.get();
        rules.defaultTeam = Team.sharded;
        rules.waveTeam = Team.crux;
        rules.loadout = ItemStack.list(Items.copper, 3000, Items.lead, 1500, Items.graphite, 600, Items.silicon, 600, Items.titanium, 300);
        Vars.state.rules = rules;
        Vars.logic.play();
        reloader.end();
    }

    /** A drone broke something standing on the planet: it goes in SS14 too. */
    public void onBuildEnd(Tile tile, boolean breaking){
        if(!active || !breaking || tile == null || tile.x >= width || tile.y >= height) return;
        int i = tile.y * width + tile.x;
        if(kinds[i] != TREE) return;
        kinds[i] = NONE;
        lookOf[i] = -1;
        bridge.send(Json.object("type", "planet-break", "x", (int)tile.x, "y", (int)tile.y));
        bridge.relay("hb-planet-diff", Json.object("cells", Collections.singletonList(Arrays.asList((int)tile.x, (int)tile.y, "", -1))));
    }

    // ---- clients ----

    public void announceTo(Player player){
        if(active) bridge.relay(player, "hb-planet", clientJson());
    }

    /** Everything a client needs to draw the planet: palettes, floor per tile, kind and look per standing thing. */
    private String clientJson(){
        StringBuilder b = new StringBuilder(64 + width * height * 3);
        b.append("{\"w\":").append(width).append(",\"h\":").append(height).append(",\"floorKeys\":[");
        for(int i = 0; i < floorKeys.size(); i++){
            if(i > 0) b.append(',');
            b.append(floorKeys.get(i));
        }
        b.append("],\"looks\":[");
        for(int i = 0; i < looks.size(); i++){
            if(i > 0) b.append(',');
            b.append(looks.get(i));
        }
        b.append("],\"floors\":[");
        for(int i = 0; i < floors.length; i++){
            if(i > 0) b.append(',');
            b.append(floors[i]);
        }
        b.append("],\"cells\":[");
        boolean first = true;
        for(int i = 0; i < kinds.length; i++){
            if(kinds[i] == NONE && lookOf[i] < 0) continue;
            if(!first) b.append(',');
            first = false;
            b.append('[').append(i % width).append(',').append(i / width).append(",\"").append(kindName(kinds[i])).append("\",").append(lookOf[i]).append(']');
        }
        return b.append("]}").toString();
    }
}
