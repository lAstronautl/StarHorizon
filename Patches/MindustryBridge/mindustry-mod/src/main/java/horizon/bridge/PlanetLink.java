package horizon.bridge;

import arc.util.Log;
import arc.util.serialization.Jval;
import mindustry.Vars;
import mindustry.content.Blocks;
import mindustry.content.Items;
import mindustry.game.Rules;
import mindustry.game.Team;
import mindustry.gen.Building;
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
 * which every unit goes around), a tree or SS14 building that blocks SS14 mobs (a solid prop the player's drone can
 * break, which enemy units neither shoot nor walk through), an SS14 building (a Sharded building enemies shoot down),
 * a door (a Sharded door, shut or open as it is in SS14: see RiftContent.PlanetDoor) or another thing SS14 mobs walk
 * through (a prop units walk through too). The Mindustry core stands where the outpost is, enemy waves come from
 * the map's edges and walk around everything to reach it. When a drone breaks a prop, SS14 is told (`planet-break`)
 * and the thing goes there too.
 *
 * Clients get the same data (`hb-planet`, `hb-planet-diff`) and draw every cell with SS14's own sprites (RiftClient).
 */
public final class PlanetLink{
    public static final int NONE = 0, ROCK = 1, TREE = 2, WATER = 3, DECO = 4, BUILDING = 5, DOOR = 6, DOOR_OPEN = 7, STORAGE = 8, POWER = 9, LIQUID = 10, MACHINE = 11;
    private static final int CORE_CLEAR = 3; // tiles kept clear around the core's centre

    private final BridgeServer bridge;
    private boolean active;
    private int width, height;
    /** Floor palette: [key, variant] as JSON. */
    private final List<String> floorKeys = new ArrayList<>();
    /** Look palette: SS14 layers as JSON. */
    private final List<String> looks = new ArrayList<>();
    private int[] floors, kinds, lookOf;
    /** The ore in each rock cell (null for none) and how much of it Mindustry may still mine. */
    private mindustry.type.Item[] ores;
    private float[] oreLeft;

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
            case "deco": return DECO;
            case "building": return BUILDING;
            case "door": return DOOR;
            case "door-open": return DOOR_OPEN;
            case "storage": return STORAGE;
            case "power": return POWER;
            case "liquid": return LIQUID;
            case "machine": return MACHINE;
            default: return NONE;
        }
    }

    private static String kindName(int kind){
        switch(kind){
            case ROCK: return "rock";
            case TREE: return "tree";
            case WATER: return "water";
            case DECO: return "deco";
            case BUILDING: return "building";
            case DOOR: return "door";
            case DOOR_OPEN: return "door-open";
            case STORAGE: return "storage";
            case POWER: return "power";
            case LIQUID: return "liquid";
            case MACHINE: return "machine";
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
        mindustry.type.Item[] newOres = new mindustry.type.Item[w * h];
        float[] newOreLeft = new float[w * h];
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
                readOre(c, y * w + x, newKinds, newOres, newOreLeft);
            }
        }

        lastBuilds = ""; // SS14 (re)connected: it needs our buildings again
        groundItems.clear();
        Jval known = msg.get("items");
        if(known != null && known.isArray()) for(Jval k : known.asArray()) groundItems.add(k.asString());
        linkLiquids.clear();
        Jval liquidNames = msg.get("liquids");
        if(liquidNames != null && liquidNames.isArray()) for(Jval k : liquidNames.asArray()) linkLiquids.add(k.asString());
        bridge.fx.forgetTypes();
        boolean rebuild = !active || w != width || h != height || Vars.state.isMenu() || Vars.world.width() != w || Vars.world.height() != h;
        width = w;
        height = h;
        floors = newFloors;
        kinds = newKinds;
        lookOf = newLooks;
        ores = newOres;
        oreLeft = newOreLeft;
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
                readOre(c, y * width + x, kinds, ores, oreLeft);
                applyCell(x, y);
            }
        }
        bridge.relay("hb-planet-diff", msg.toString(Jval.Jformat.plain));
    }

    /** A cell's ore: [x, y, "rock", look, item, amount]; a cell without one has none. */
    private static void readOre(Jval cell, int i, int[] kinds, mindustry.type.Item[] ores, float[] left){
        mindustry.type.Item item = null;
        float amount = 0f;
        if(kinds[i] == ROCK && cell.asArray().size >= 6){
            item = Vars.content.item(cell.asArray().get(4).asString());
            amount = cell.asArray().get(5).asFloat();
            if(item == null || !RiftContent.planetOreRocks.containsKey(item) || !(amount > 0f) || amount > 100000f){
                item = null;
                amount = 0f;
            }
        }
        // The same ore again keeps what is left of it.
        if(item != null && ores[i] == item && left[i] > 0f) return;
        ores[i] = item;
        left[i] = amount;
    }

    /**
     * Every frame on the server: what units mine from SS14 ore rock comes off the vein, counted as Mindustry counts
     * mining (an item each 50 + hardness × 15 of mining time). A spent vein turns to plain rock here and in SS14
     * (planet-ore-spent).
     */
    public void trackMining(){
        if(!active || ores == null || Vars.net.client() || Vars.state.isPaused() || Vars.world.width() != width || Vars.world.height() != height) return;
        mindustry.gen.Groups.unit.each(u -> {
            Tile t = u.mineTile;
            if(t == null || !u.mining() || t.x >= width || t.y >= height) return;
            int i = t.y * width + t.x;
            mindustry.type.Item item = ores[i];
            if(item == null || t.block() != RiftContent.planetOreRocks.get(item) || u.getMineResult(t) != item) return;
            float rate = arc.util.Time.delta * u.type.mineSpeed * Vars.state.rules.unitMineSpeed(u.team);
            oreLeft[i] -= rate / (50f + (u.type.mineHardnessScaling ? item.hardness * 15f : 15f));
            if(oreLeft[i] <= 0f){
                ores[i] = null;
                oreLeft[i] = 0f;
                applyCell(t.x, t.y);
                if(bridge.connected()) bridge.send(Json.object("type", "planet-ore-spent", "x", (int)t.x, "y", (int)t.y));
            }
        });
    }

    // ---- power links ----

    private int powerTicks;

    /** How full each SS14 power link is here, twice a second: planet-power {links: [[x, y, stored, capacity]]}. */
    private void sendPower(){
        List<Object> links = new ArrayList<>();
        for(int i = 0; i < kinds.length && links.size() < 500; i++){
            if(kinds[i] != POWER) continue;
            Tile tile = Vars.world.tile(i % width, i / width);
            if(tile == null || !(tile.build instanceof RiftContent.PlanetPower.PlanetPowerBuild link)) continue;
            links.add(Arrays.asList(i % width, i / width, Math.round(link.stored() * 100f) / 100f, link.block.consPower.capacity));
        }
        if(!links.isEmpty()) bridge.send(Json.object("type", "planet-power", "links", links));
    }

    /**
     * SS14 evened out a link's charge: planet-power-move {moves: [[x, y, units]]}, to this side if positive. What
     * doesn't fit here (or isn't here to give) goes back: planet-power-back {backs: [[x, y, units]]}.
     */
    public void handlePowerMove(Jval msg){
        Jval moves = msg.get("moves");
        if(!active || moves == null || !moves.isArray()) return;
        List<Object> backs = new ArrayList<>();
        for(Jval m : moves.asArray()){
            if(!m.isArray() || m.asArray().size < 3) continue;
            int x = m.asArray().get(0).asInt(), y = m.asArray().get(1).asInt();
            float units = m.asArray().get(2).asFloat();
            if(!Float.isFinite(units) || Math.abs(units) > 1e7f) continue;
            Tile tile = x < 0 || y < 0 || x >= width || y >= height ? null : Vars.world.tile(x, y);
            float left = tile != null && tile.build instanceof RiftContent.PlanetPower.PlanetPowerBuild link ? link.charge(units) : units;
            if(Math.abs(left) > 0.01f) backs.add(Arrays.asList(x, y, Math.round(left * 100f) / 100f));
        }
        if(!backs.isEmpty()) bridge.send(Json.object("type", "planet-power-back", "backs", backs));
    }

    // ---- SS14 machines fed from belts ----

    /** What each SS14 machine takes now, by tile pos (planet-machines), and what went in since the last flush. */
    private final Map<Integer, Set<String>> machineTakes = new HashMap<>();
    private final Map<Integer, Map<String, Integer>> feeds = new HashMap<>();

    /** SS14 says which items each machine takes now: planet-machines {machines: [[x, y, [items]]]}. */
    public void handleMachines(Jval msg){
        Jval list = msg.get("machines");
        if(!active || list == null || !list.isArray()) return;
        machineTakes.clear();
        for(Jval m : list.asArray()){
            if(!m.isArray() || m.asArray().size < 3 || !m.asArray().get(2).isArray()) continue;
            int x = m.asArray().get(0).asInt(), y = m.asArray().get(1).asInt();
            if(x < 0 || y < 0 || x >= width || y >= height) continue;
            Set<String> items = new HashSet<>();
            for(Jval i : m.asArray().get(2).asArray()) items.add(i.asString());
            machineTakes.put(arc.math.geom.Point2.pack(x, y), items);
        }
    }

    public boolean machineTakes(Tile tile, mindustry.type.Item item){
        Set<String> items = tile == null ? null : machineTakes.get(tile.pos());
        // A machine takes only so much before SS14 says again: no more than a stack in flight.
        Map<String, Integer> pending = feeds.get(tile == null ? 0 : tile.pos());
        int inFlight = pending == null ? 0 : pending.values().stream().mapToInt(Integer::intValue).sum();
        return items != null && items.contains(item.name) && inFlight < 30;
    }

    public void machineFeed(Tile tile, mindustry.type.Item item, int amount){
        if(!active || tile == null) return;
        feeds.computeIfAbsent(tile.pos(), k -> new HashMap<>()).merge(item.name, amount, Integer::sum);
    }

    /** Sends what went into SS14 machines: planet-feed {feeds: [[x, y, item, amount]]}. */
    private void flushFeeds(){
        if(feeds.isEmpty()) return;
        List<Object> list = new ArrayList<>();
        for(Map.Entry<Integer, Map<String, Integer>> e : feeds.entrySet()){
            for(Map.Entry<String, Integer> i : e.getValue().entrySet()){
                list.add(Arrays.asList(arc.math.geom.Point2.x(e.getKey()), arc.math.geom.Point2.y(e.getKey()), i.getKey(), i.getValue()));
            }
        }
        feeds.clear();
        bridge.send(Json.object("type", "planet-feed", "feeds", list));
    }

    // ---- Mindustry's panel for SS14 machines ----

    /** Panels asked for, by request id: who asked. */
    private final Map<Long, Player> panelAsks = new LinkedHashMap<>();
    private long nextPanel;

    /** The SS14 building a player may work at: one of SS14's on the planet, within the player's building range. */
    private Tile panelTile(Player player, String x, String y){
        if(!active || player == null || player.unit() == null || player.dead() || !bridge.connected()) return null;
        Tile tile;
        try{
            tile = Vars.world.tile(Integer.parseInt(x), Integer.parseInt(y));
        }catch(NumberFormatException e){
            return null;
        }
        if(tile == null || tile.x >= width || tile.y >= height || !(tile.build instanceof RiftContent.PlanetStructure.PlanetStructureBuild)
            || !player.unit().within(tile.worldx(), tile.worldy(), Vars.buildingRange)) return null;
        return tile;
    }

    /** A player opened an SS14 building's panel ("x,y"): SS14 is asked what it shows. */
    public void panelAsked(Player player, String payload){
        String[] p = payload == null ? new String[0] : payload.split(",", 2);
        Tile tile = p.length < 2 ? null : panelTile(player, p[0], p[1]);
        if(tile == null) return;
        long id = ++nextPanel;
        panelAsks.put(id, player);
        while(panelAsks.size() > 100) panelAsks.remove(panelAsks.keySet().iterator().next());
        bridge.send(Json.object("type", "ss14-panel", "id", id, "x", (int)tile.x, "y", (int)tile.y));
    }

    /** SS14's answer: to the player who asked. */
    public void handlePanel(Jval msg){
        Player player = panelAsks.remove(msg.getLong("id", -1));
        if(player != null && player.con != null) bridge.relay(player, "hb-ss14-panel", msg.toString(Jval.Jformat.plain));
    }

    /** A player pressed an action on the panel ("x,y,action"): SS14 does it, and the panel is shown again. */
    public void panelAct(Player player, String payload){
        String[] p = payload == null ? new String[0] : payload.split(",", 3);
        Tile tile = p.length < 3 ? null : panelTile(player, p[0], p[1]);
        if(tile == null || p[2].isEmpty() || p[2].length() > 200) return;
        bridge.send(Json.object("type", "ss14-act", "x", (int)tile.x, "y", (int)tile.y, "action", p[2]));
        panelAsked(player, p[0] + "," + p[1]);
    }

    // ---- waves ----

    private int waveTicks;

    /**
     * The enemy waves for SS14 to announce: planet-wave {wave, countdown, enemies[, started]}, each second and when a
     * wave comes (started: the wave that came; wave: the next one, as Mindustry's HUD numbers them).
     */
    public void sendWave(int started){
        if(!active || !bridge.connected() || !Vars.state.rules.waves || Vars.world.width() != width || Vars.world.height() != height) return;
        Object[] fields = started > 0
            ? new Object[]{"type", "planet-wave", "wave", Vars.state.wave, "countdown", Math.round(Vars.state.wavetime / 60f * 10f) / 10f, "enemies", Vars.state.enemies, "started", started}
            : new Object[]{"type", "planet-wave", "wave", Vars.state.wave, "countdown", Math.round(Vars.state.wavetime / 60f * 10f) / 10f, "enemies", Vars.state.enemies};
        bridge.send(Json.object(fields));
    }

    // ---- liquid links ----

    /** The Mindustry liquids SS14 has a reagent for (sent with the planet); only these go into a liquid link. */
    private final Set<String> linkLiquids = new HashSet<>();

    public boolean knowsLiquid(mindustry.type.Liquid liquid){
        return liquid != null && linkLiquids.contains(liquid.name);
    }

    /** What each SS14 liquid link holds here, twice a second: planet-liquids {links: [[x, y, liquid, amount, capacity]]}. */
    private void sendLiquids(){
        List<Object> links = new ArrayList<>();
        for(int i = 0; i < kinds.length && links.size() < 500; i++){
            if(kinds[i] != LIQUID) continue;
            Tile tile = Vars.world.tile(i % width, i / width);
            if(tile == null || !(tile.build instanceof RiftContent.PlanetLiquid.PlanetLiquidBuild link)) continue;
            float amount = link.liquids.currentAmount();
            String liquid = amount > 0.01f ? link.liquids.current().name : "";
            links.add(Arrays.asList(i % width, i / width, liquid, Math.round(amount * 100f) / 100f, link.block.liquidCapacity));
        }
        if(!links.isEmpty()) bridge.send(Json.object("type", "planet-liquids", "links", links));
    }

    /**
     * SS14 evened out a liquid link: planet-liquid-move {moves: [[x, y, liquid, units]]}, to this side if positive.
     * What doesn't fit here (or isn't here) goes back: planet-liquid-back {backs: [[x, y, liquid, units]]}.
     */
    public void handleLiquidMove(Jval msg){
        Jval moves = msg.get("moves");
        if(!active || moves == null || !moves.isArray()) return;
        List<Object> backs = new ArrayList<>();
        for(Jval m : moves.asArray()){
            if(!m.isArray() || m.asArray().size < 4) continue;
            int x = m.asArray().get(0).asInt(), y = m.asArray().get(1).asInt();
            String name = m.asArray().get(2).asString();
            float units = m.asArray().get(3).asFloat();
            if(!Float.isFinite(units) || Math.abs(units) > 1e6f) continue;
            mindustry.type.Liquid liquid = Vars.content.liquid(name);
            Tile tile = x < 0 || y < 0 || x >= width || y >= height ? null : Vars.world.tile(x, y);
            float left = liquid != null && knowsLiquid(liquid) && tile != null && tile.build instanceof RiftContent.PlanetLiquid.PlanetLiquidBuild link
                ? link.fill(liquid, units) : units;
            if(Math.abs(left) > 0.01f) backs.add(Arrays.asList(x, y, name, Math.round(left * 100f) / 100f));
        }
        if(!backs.isEmpty()) bridge.send(Json.object("type", "planet-liquid-back", "backs", backs));
    }

    /** Ore left in a cell, for tests and the console. */
    public float oreLeft(int x, int y){
        return !active || ores == null || x < 0 || y < 0 || x >= width || y >= height || ores[y * width + x] == null ? 0f : oreLeft[y * width + x];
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
        switch(kind){
            case ROCK: return RiftContent.planetRock;
            case TREE: return RiftContent.planetTree;
            case DECO: return RiftContent.planetDeco;
            case BUILDING: return RiftContent.planetBuilding;
            case DOOR: case DOOR_OPEN: return RiftContent.planetDoor;
            case STORAGE: return RiftContent.planetStorage;
            case POWER: return RiftContent.planetPower;
            case LIQUID: return RiftContent.planetLiquid;
            case MACHINE: return RiftContent.planetMachine;
            default: return Blocks.air;
        }
    }

    /** The wall for a cell: its kind's, or for rock holding ore the ore rock. */
    private Block wallAt(int i){
        if(kinds[i] == ROCK && ores != null && ores[i] != null) return RiftContent.planetOreRocks.get(ores[i]);
        return wallFor(kinds[i]);
    }

    private Block floorFor(int kind){
        return kind == WATER ? RiftContent.planetWater : RiftContent.planetGround;
    }

    private boolean nearCore(int x, int y){
        return Math.abs(x - width / 2) <= CORE_CLEAR && Math.abs(y - height / 2) <= CORE_CLEAR;
    }

    /** Brings one map tile in line with the SS14 cell; Mindustry's own buildings on it stay. */
    private static boolean isTeamKind(int kind){
        return kind == BUILDING || kind == DOOR || kind == DOOR_OPEN || kind == STORAGE || kind == POWER || kind == LIQUID || kind == MACHINE;
    }

    private static boolean ours(Block block){
        return block == RiftContent.planetBuilding || block == RiftContent.planetDoor || block == RiftContent.planetStorage
            || block == RiftContent.planetPower || block == RiftContent.planetLiquid || block == RiftContent.planetMachine;
    }

    /** Brings one map tile in line with the SS14 cell; buildings Mindustry players put there stay. */
    private void applyCell(int x, int y){
        Tile tile = Vars.world.tile(x, y);
        if(tile == null) return;
        int kind = kinds[y * width + x];
        if(tile.build != null && !ours(tile.block())) return;
        Block floor = floorFor(kind);
        if(tile.floor() != floor && tile.build == null) tile.setFloorNet(floor);
        if(nearCore(x, y)) return;
        Block wall = wallAt(y * width + x);
        if(tile.block() != wall){
            if(isTeamKind(kind)) tile.setNet(wall, Vars.state.rules.defaultTeam, 0);
            else tile.setNet(wall);
        }
        if(tile.build instanceof RiftContent.PlanetDoor.PlanetDoorBuild door) door.setOpen(kind == DOOR_OPEN);
    }

    /** A door here should open or close (a unit of ours came up to it, or a player tapped it): SS14 decides. */
    public void askDoor(Tile tile, boolean open){
        if(!active || tile == null || tile.x >= width || tile.y >= height || !bridge.connected()) return;
        bridge.send(Json.object("type", "planet-door", "x", (int)tile.x, "y", (int)tile.y, "open", open));
    }

    private void buildWorld(){
        Log.info("[horizon-bridge] Building the SS14 planet map, @x@", width, height);
        WorldReloader reloader = new WorldReloader();
        reloader.begin();

        Vars.world.loadGenerator(width, height, tiles -> {
            for(int y = 0; y < height; y++){
                for(int x = 0; x < width; x++){
                    int kind = kinds[y * width + x];
                    Block wall = nearCore(x, y) || isTeamKind(kind) ? Blocks.air : wallAt(y * width + x);
                    Block floor = nearCore(x, y) ? RiftContent.planetGround : floorFor(kind);
                    tiles.set(x, y, new Tile(x, y, floor.id, Blocks.air.id, wall.id));
                }
            }

            // SS14 buildings stand as Sharded buildings.
            for(int y = 0; y < height; y++){
                for(int x = 0; x < width; x++){
                    int kind = kinds[y * width + x];
                    if(isTeamKind(kind) && !nearCore(x, y)){
                        tiles.getn(x, y).setBlock(wallFor(kind), Team.sharded);
                        if(tiles.getn(x, y).build instanceof RiftContent.PlanetDoor.PlanetDoorBuild door) door.open = kind == DOOR_OPEN;
                    }
                }
            }

            tiles.getn(width / 2, height / 2).setBlock(Blocks.coreShard, Team.sharded);

            // Waves come from near the middle of each edge, but only from ground connected to the core: rock and trees
            // are never crossed, SS14 buildings are (enemies shoot their way through), so a pocket walled in by rock
            // gets no spawn.
            boolean[] reach = new boolean[width * height];
            ArrayDeque<Integer> queue = new ArrayDeque<>();
            int start = (height / 2) * width + width / 2;
            reach[start] = true;
            queue.add(start);
            while(!queue.isEmpty()){
                int i = queue.poll(), x = i % width, y = i / width;
                int[][] next = {{x + 1, y}, {x - 1, y}, {x, y + 1}, {x, y - 1}};
                for(int[] n : next){
                    if(n[0] < 0 || n[1] < 0 || n[0] >= width || n[1] >= height) continue;
                    int j = n[1] * width + n[0];
                    if(reach[j]) continue;
                    int kind = kinds[j];
                    if(!nearCore(n[0], n[1]) && (kind == ROCK || kind == TREE || kind == WATER)) continue;
                    reach[j] = true;
                    queue.add(j);
                }
            }

            int[][] edges = {{width / 2, 0}, {width / 2, height - 1}, {0, height / 2}, {width - 1, height / 2}};
            for(int[] e : edges){
                int best = -1;
                float bestDist = Float.MAX_VALUE;
                for(int i = 0; i < reach.length; i++){
                    int x = i % width, y = i / width;
                    if(!reach[i] || kinds[i] != NONE || x < 2 || y < 2 || x > width - 3 || y > height - 3) continue;
                    float d = arc.math.Mathf.dst(x, y, e[0], e[1]);
                    if(d < bestDist){
                        bestDist = d;
                        best = i;
                    }
                }
                // Not right by the core: a spawn too close would be no defence at all.
                if(best >= 0 && arc.math.Mathf.dst(best % width, best / width, width / 2f, height / 2f) > Math.min(width, height) / 4f){
                    tiles.getn(best % width, best / width).setOverlay(Blocks.spawn);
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

    private boolean rebuildPending;

    /**
     * Another map was loaded (the server moves on to its next map after a lost game): the planet is the map, so it is
     * built again as the SS14 planet stands now and the defence starts over.
     */
    public void onWorldLoad(){
        if(!active || rebuildPending || (Vars.world.width() == width && Vars.world.height() == height)) return;
        rebuildPending = true;
        arc.util.Timer.schedule(() -> arc.Core.app.post(() -> {
            rebuildPending = false;
            if(active && (Vars.world.width() != width || Vars.world.height() != height || Vars.state.isMenu())){
                Log.info("[horizon-bridge] Another map was loaded; building the SS14 planet again");
                buildWorld();
                bridge.relay("hb-planet", clientJson());
                if(loose != null) bridge.relay("hb-planet-loose", loose.toString(Jval.Jformat.plain));
            }
        }), 2f);
    }

    /**
     * A drone started building over SS14 things (trees, small things, SS14 buildings; rock can't be built over):
     * its building takes their place, and they go in SS14 too, without debris.
     */
    public void onBuildBegin(Tile tile, boolean breaking){
        if(!active || breaking || tile == null || tile.build == null) return;
        Block block = tile.build instanceof mindustry.world.blocks.ConstructBlock.ConstructBuild c && c.current != null ? c.current : tile.block();
        int offset = -(block.size - 1) / 2;
        List<Object> cells = new ArrayList<>();
        for(int dx = 0; dx < block.size; dx++){
            for(int dy = 0; dy < block.size; dy++){
                int x = tile.x + offset + dx, y = tile.y + offset + dy;
                if(x < 0 || y < 0 || x >= width || y >= height) continue;
                int i = y * width + x;
                if(kinds[i] != TREE && kinds[i] != DECO && !isTeamKind(kinds[i])) continue;
                kinds[i] = NONE;
                lookOf[i] = -1;
                bridge.send(Json.object("type", "planet-break", "x", x, "y", y, "replace", true));
                cells.add(Arrays.asList(x, y, "", -1));
            }
        }
        if(!cells.isEmpty()) bridge.relay("hb-planet-diff", Json.object("cells", cells));
    }

    private String lastBuilds = "";

    /**
     * The players' own buildings on the planet, so SS14 shows them and nobody there builds over them:
     * planet-builds {builds: [[x, y, kind, rot, size, layers]]}, sent when they change.
     */
    public void sendBuilds(){
        if(!active || !bridge.connected() || Vars.world.width() != width || Vars.world.height() != height) return;
        List<Object> builds = new ArrayList<>();
        // All the team's buildings: Groups.build holds only those that update (no walls).
        Vars.state.rules.defaultTeam.data().buildings.each(b -> {
            if(b.team != Vars.state.rules.defaultTeam || ours(b.block) || b.block == RiftContent.rift || b.block == RiftContent.structure) return;
            if(b.tile.x >= width || b.tile.y >= height || builds.size() >= 4000) return;
            boolean turned = b.block.rotate && b.block.rotateDraw && b.block.rotateDrawEditor;
            // A door goes as it stands, open or shut, with the sprite for that: SS14 lets its crew through an open one.
            if(b instanceof mindustry.world.blocks.defense.Door.DoorBuild door){
                builds.add(Arrays.asList((int)b.tile.x, (int)b.tile.y, door.open ? "door-open" : "door", 0, b.block.size, bridge.doorLayers(b.block, door.open)));
                return;
            }
            builds.add(Arrays.asList((int)b.tile.x, (int)b.tile.y, BridgeServer.kindOf(b.block), turned ? b.rotation * 90 : 0, b.block.size, bridge.layers(b.block)));
        });
        String json = Json.object("type", "planet-builds", "builds", builds);
        if(json.equals(lastBuilds)) return;
        lastBuilds = json;
        bridge.send(json);
    }

    /** A drone broke something standing on the planet: it goes in SS14 too. */
    public void onBuildEnd(Tile tile, boolean breaking){
        if(!active || !breaking || tile == null || tile.x >= width || tile.y >= height) return;
        int i = tile.y * width + tile.x;
        if(kinds[i] != TREE && kinds[i] != DECO && !isTeamKind(kinds[i])) return;
        kinds[i] = NONE;
        lookOf[i] = -1;
        bridge.send(Json.object("type", "planet-break", "x", (int)tile.x, "y", (int)tile.y));
        bridge.relay("hb-planet-diff", Json.object("cells", Collections.singletonList(Arrays.asList((int)tile.x, (int)tile.y, "", -1))));
    }

    // ---- enemy fire on SS14 buildings ----

    /** Hits on SS14 buildings since the last flush: tile pos -> kind -> amount. */
    private final Map<Integer, Map<String, Float>> hits = new HashMap<>();

    public void structureHit(Tile tile, String kind, float amount){
        if(!active || tile == null || tile.x >= width || tile.y >= height) return;
        hits.computeIfAbsent(tile.pos(), k -> new HashMap<>()).merge(kind, amount, Float::sum);
    }

    /** Mending done on SS14 buildings since the last flush: tile pos -> share of their health. */
    private final Map<Integer, Float> heals = new HashMap<>();

    /** A mender or repair projector mended an SS14 building by this share of its health: SS14 heals it. */
    public void structureHeal(Tile tile, float share){
        if(!active || tile == null || tile.x >= width || tile.y >= height || !(share > 0f)) return;
        heals.merge(tile.pos(), share, Float::sum);
    }

    /** How whole SS14 says its buildings are: planet-health {cells: [[x, y, fraction]]}. Mindustry shows it and mends them. */
    public void handleHealth(Jval msg){
        Jval cells = msg.get("cells");
        if(!active || cells == null || !cells.isArray()) return;
        for(Jval c : cells.asArray()){
            if(!c.isArray() || c.asArray().size < 3) continue;
            int x = c.asArray().get(0).asInt(), y = c.asArray().get(1).asInt();
            float share = c.asArray().get(2).asFloat();
            Tile tile = x < 0 || y < 0 || x >= width || y >= height ? null : Vars.world.tile(x, y);
            if(tile == null || !(tile.build instanceof RiftContent.PlanetStructure.PlanetStructureBuild b) || !Float.isFinite(share)) continue;
            b.health = Math.max(1f, Math.min(1f, share) * b.maxHealth);
            b.healthChanged();
        }
    }

    /** Sends the gathered hits to SS14: planet-damage {hits: [[x, y, kind, amount]]}, and the mending: planet-heal. */
    public void flushHits(){
        if(!heals.isEmpty()){
            List<Object> list = new ArrayList<>();
            for(Map.Entry<Integer, Float> e : heals.entrySet()){
                list.add(Arrays.asList(arc.math.geom.Point2.x(e.getKey()), arc.math.geom.Point2.y(e.getKey()), Math.round(e.getValue() * 1000f) / 1000f));
            }
            heals.clear();
            bridge.send(Json.object("type", "planet-heal", "heals", list));
        }
        if(hits.isEmpty()) return;
        List<Object> list = new ArrayList<>();
        for(Map.Entry<Integer, Map<String, Float>> e : hits.entrySet()){
            int x = arc.math.geom.Point2.x(e.getKey()), y = arc.math.geom.Point2.y(e.getKey());
            for(Map.Entry<String, Float> k : e.getValue().entrySet()){
                list.add(Arrays.asList(x, y, k.getKey(), Math.round(k.getValue() * 100f) / 100f));
            }
        }
        hits.clear();
        bridge.send(Json.object("type", "planet-damage", "hits", list));
    }

    // ---- the two sides at war: aggressors are the Syndicate, Sharded are NanoTrasen ----

    /** SS14 mobs standing in as units here, by SS14 id. */
    private final Map<String, mindustry.gen.Unit> mobs = new HashMap<>();

    private static boolean isMob(mindustry.gen.Unit u){
        return u != null && u.type == RiftContent.ss14Mob;
    }

    /**
     * SS14's living NanoTrasen and Syndicate mobs on the planet: [id, x, y, faction, rot, layers], tiles of the map.
     * Each stands here as a unit of its side; ones gone from the list go.
     */
    public void handleMobs(Jval msg){
        if(!active || Vars.world.width() != width) return;
        Jval list = msg.get("mobs");
        Set<String> seen = new HashSet<>();
        if(list != null && list.isArray()){
            for(Jval m : list.asArray()){
                if(!m.isArray() || m.asArray().size < 5) continue;
                String id = m.asArray().get(0).asString();
                float x = m.asArray().get(1).asFloat(), y = m.asArray().get(2).asFloat();
                if(x < 0 || y < 0 || x >= width || y >= height) continue;
                Team team = m.asArray().get(3).asString().equals("syndicate") ? Vars.state.rules.waveTeam : Vars.state.rules.defaultTeam;
                mindustry.gen.Unit u = mobs.get(id);
                if(u == null || !u.isAdded() || u.team != team){
                    if(u != null && u.isAdded()) u.remove();
                    u = RiftContent.ss14Mob.create(team);
                    u.set(x * Vars.tilesize, y * Vars.tilesize);
                    u.add();
                    mobs.put(id, u);
                }
                u.set(x * Vars.tilesize, y * Vars.tilesize);
                u.vel.setZero();
                u.rotation = m.asArray().get(4).asFloat();
                seen.add(id);
            }
        }
        for(Iterator<Map.Entry<String, mindustry.gen.Unit>> it = mobs.entrySet().iterator(); it.hasNext();){
            Map.Entry<String, mindustry.gen.Unit> e = it.next();
            if(seen.contains(e.getKey())) continue;
            if(e.getValue().isAdded()) e.getValue().remove();
            it.remove();
        }
        bridge.relay("hb-planet-mobs", list == null ? "[]" : list.toString(Jval.Jformat.plain));
    }

    /**
     * Runs every 0.1 s: damage done to the SS14 mobs here goes to them in SS14 (planet-mob-damage), and the
     * Mindustry units on the planet go to SS14 (planet-units: [id, x, y, side, type, rot]) so its turrets fight them.
     */
    public void fastTick(){
        if(!active || !bridge.connected() || Vars.world.width() != width || Vars.world.height() != height) return;
        beltsOntoGround();
        flushDrops();
        flushStore();
        flushFeeds();
        if(++powerTicks >= 5){
            powerTicks = 0;
            sendPower();
            sendLiquids();
        }
        if(++waveTicks >= 10){
            waveTicks = 0;
            sendWave(-1);
        }

        List<Object> hurt = new ArrayList<>();
        for(Map.Entry<String, mindustry.gen.Unit> e : mobs.entrySet()){
            mindustry.gen.Unit u = e.getValue();
            if(!u.isAdded()) continue;
            float lost = u.maxHealth - u.health;
            if(lost > 0.01f){
                hurt.add(Arrays.asList(e.getKey(), "pierce", Math.round(lost * 100f) / 100f));
                u.health = u.maxHealth;
            }
        }
        if(!hurt.isEmpty()) bridge.send(Json.object("type", "planet-mob-damage", "hits", hurt));

        // Fire, water, shock and cold on them go to the mobs too; here they are taken off again (the mob decides).
        List<Object> statuses = new ArrayList<>();
        for(Map.Entry<String, mindustry.gen.Unit> e : mobs.entrySet()){
            mindustry.gen.Unit u = e.getValue();
            if(!u.isAdded()) continue;
            List<Object> on = new ArrayList<>();
            for(mindustry.type.StatusEffect effect : CROSSING){
                if(u.hasEffect(effect)) on.add(effect.name);
            }
            if(on.isEmpty()) continue;
            statuses.add(Arrays.asList(e.getKey(), on));
            u.clearStatuses();
        }
        if(!statuses.isEmpty()) bridge.send(Json.object("type", "planet-mob-status", "mobs", statuses));

        List<Object> units = new ArrayList<>();
        mindustry.gen.Groups.unit.each(u -> {
            if(isMob(u) || u.dead() || units.size() >= 500) return;
            String side = u.team == Vars.state.rules.waveTeam ? "syndicate" : u.team == Vars.state.rules.defaultTeam ? "nt" : null;
            if(side == null) return;
            float x = u.x / Vars.tilesize, y = u.y / Vars.tilesize;
            if(x < 0 || y < 0 || x >= width || y >= height) return;
            units.add(Arrays.asList(u.id, Math.round(x * 100f) / 100f, Math.round(y * 100f) / 100f, side, u.type.name, Math.round(u.rotation)));
        });
        bridge.send(Json.object("type", "planet-units", "units", units));
    }

    /** The statuses that cross to SS14 mobs. */
    private static final mindustry.type.StatusEffect[] CROSSING = {
        mindustry.content.StatusEffects.burning, mindustry.content.StatusEffects.melting, mindustry.content.StatusEffects.wet,
        mindustry.content.StatusEffects.shocked, mindustry.content.StatusEffects.freezing
    };

    /** Mindustry units whose stand-ins burn in SS14: planet-unit-status {units: [[id, [status]]]}, three seconds each. */
    public void handleUnitStatus(Jval msg){
        Jval units = msg.get("units");
        if(!active || units == null || !units.isArray()) return;
        for(Jval u : units.asArray()){
            if(!u.isArray() || u.asArray().size < 2 || !u.asArray().get(1).isArray()) continue;
            mindustry.gen.Unit unit = mindustry.gen.Groups.unit.getByID(u.asArray().get(0).asInt());
            if(unit == null || isMob(unit) || unit.dead()) continue;
            for(Jval s : u.asArray().get(1).asArray()){
                if("burning".equals(s.asString())) unit.apply(mindustry.content.StatusEffects.burning, 180f);
            }
        }
    }

    /** SS14 fire on the Mindustry units mirrored there: [[id, amount]]. */
    public void handleUnitDamage(Jval msg){
        Jval hits = msg.get("hits");
        if(!active || hits == null || !hits.isArray()) return;
        for(Jval h : hits.asArray()){
            if(!h.isArray() || h.asArray().size < 2) continue;
            mindustry.gen.Unit u = mindustry.gen.Groups.unit.getByID(h.asArray().get(0).asInt());
            float amount = h.asArray().get(1).asFloat();
            if(u == null || isMob(u) || u.dead() || !(amount > 0f) || amount > 100000f) continue;
            u.damage(amount);
        }
    }

    /** SS14 shots and blows on the stand-ins of the team's buildings: [[x, y, amount]], the building's own tile. */
    public void handleBuildingDamage(Jval msg){
        Jval hits = msg.get("hits");
        if(!active || hits == null || !hits.isArray()) return;
        for(Jval h : hits.asArray()){
            if(!h.isArray() || h.asArray().size < 3) continue;
            int x = h.asArray().get(0).asInt(), y = h.asArray().get(1).asInt();
            float amount = h.asArray().get(2).asFloat();
            if(x < 0 || y < 0 || x >= width || y >= height || !(amount > 0f) || amount > 100000f) continue;
            Tile tile = Vars.world.tile(x, y);
            Building b = tile == null ? null : tile.build;
            if(b == null || b.dead() || b.team != Vars.state.rules.defaultTeam || ours(b.block) || b.block == RiftContent.rift
                || b.block == RiftContent.structure) continue;
            b.damage(Team.derelict, amount);
        }
    }

    // ---- clients ----

    public void announceTo(Player player){
        if(!active) return;
        bridge.relay(player, "hb-planet", clientJson());
        if(loose != null) bridge.relay(player, "hb-planet-loose", loose.toString(Jval.Jformat.plain));
    }

    // ---- things put down on SS14's ground ----

    /** Mindustry items SS14 has a thing for (sent with the planet); others can't land there. */
    private final Set<String> groundItems = new HashSet<>();
    /** Items landing on SS14's ground since the last flush: [x, y, item, amount], x and y in tiles. */
    private final List<Object> drops = new ArrayList<>();
    /** Items put down per tile since the last flush, so a belt doesn't pile up more than lies there. */
    private final Map<Integer, Integer> dropsAt = new HashMap<>();
    /** Most things a belt piles up on one SS14 tile before it stops, like a blocked belt. */
    private static final int PILE = 8;

    boolean landsOnGround(mindustry.type.Item item){
        return RiftContent.parcelSlot(item) >= 0 || groundItems.contains(item.name);
    }

    private void land(float x, float y, mindustry.type.Item item, int amount){
        drops.add(Arrays.asList(Math.round(x * 100f) / 100f, Math.round(y * 100f) / 100f, item.name, amount));
        dropsAt.merge(arc.math.geom.Point2.pack(Math.round(x), Math.round(y)), amount, Integer::sum);
        int slot = RiftContent.parcelSlot(item);
        if(slot >= 0) bridge.freeParcel(slot); // the thing itself comes out in SS14
    }

    /**
     * A player drops what their unit carries (Mindustry throws it away): on the planet map it lands on SS14's
     * ground where the unit is, as the SS14 thing it stands for. Runs before the drop is handled.
     */
    public void onDrop(Player player){
        if(!active || !bridge.connected() || player.dead() || Vars.world.width() != width) return;
        mindustry.gen.Unit unit = player.unit();
        if(unit == null || unit.stack.amount <= 0 || !landsOnGround(unit.stack.item)) return;
        float x = unit.x / Vars.tilesize, y = unit.y / Vars.tilesize;
        if(x < 0 || y < 0 || x >= width || y >= height) return;
        land(x, y, unit.stack.item, unit.stack.amount);
    }

    /** SS14 things lying within half a tile of a tile's centre. */
    private int lyingAt(int x, int y){
        int n = dropsAt.getOrDefault(arc.math.geom.Point2.pack(x, y), 0);
        if(loose == null) return n;
        for(Jval e : loose.asArray()){
            if(e.isArray() && e.asArray().size >= 3 && Math.round(e.asArray().get(1).asFloat()) == x && Math.round(e.asArray().get(2).asFloat()) == y) n++;
        }
        return n;
    }

    /**
     * Belts of ours ending at open SS14 ground put their front item down on it, one per belt each 0.1 s, until
     * a few lie there (then the belt stands blocked, as against a full building).
     */
    private void beltsOntoGround(){
        Vars.state.rules.defaultTeam.data().buildings.each(b -> {
            if(!(b instanceof mindustry.world.blocks.distribution.Conveyor.ConveyorBuild c) || c.len <= 0 || c.ys[c.len - 1] < 1f) return;
            Tile next = c.tile.nearby(c.rotation);
            if(next == null || next.build != null || next.solid() || next.x >= width || next.y >= height) return;
            mindustry.type.Item item = c.ids[c.len - 1];
            if(item == null || !landsOnGround(item) || lyingAt(next.x, next.y) >= PILE) return;
            c.remove(c.len - 1);
            c.items.remove(item, 1);
            c.noSleep();
            land(next.x, next.y, item, 1);
        });
    }

    /** Sends what landed: planet-drop {drops: [[x, y, item, amount]]}. */
    private void flushDrops(){
        if(drops.isEmpty()) return;
        bridge.send(Json.object("type", "planet-drop", "drops", new ArrayList<>(drops)));
        drops.clear();
        dropsAt.clear();
    }

    // ---- SS14 storages ----

    /** Number of the last put or take sent to an SS14 storage. */
    private long storeSeq;
    /** Puts and takes sent since: [seq, x, y, item, amount], amount below zero for a take. */
    private final ArrayDeque<Object[]> storeSent = new ArrayDeque<>();
    private final List<Object> storePuts = new ArrayList<>(), storeTakes = new ArrayList<>();

    void storePut(RiftContent.PlanetStorage.PlanetStorageBuild b, mindustry.type.Item item, int amount){
        storePuts.add(Arrays.asList((int)b.tile.x, (int)b.tile.y, item.name, amount));
        storeSent.add(new Object[]{storeSeq + 1, (int)b.tile.x, (int)b.tile.y, item, amount});
        int slot = RiftContent.parcelSlot(item);
        if(slot >= 0) bridge.freeParcel(slot); // the thing itself goes into the storage in SS14
    }

    void storeTake(RiftContent.PlanetStorage.PlanetStorageBuild b, mindustry.type.Item item, int amount){
        storeTakes.add(Arrays.asList((int)b.tile.x, (int)b.tile.y, item.name, amount));
        storeSent.add(new Object[]{storeSeq + 1, (int)b.tile.x, (int)b.tile.y, item, -amount});
    }

    /** Sends the puts and takes since the last flush as one numbered message: planet-store {seq, puts, takes}. */
    private void flushStore(){
        if(storePuts.isEmpty() && storeTakes.isEmpty()) return;
        storeSeq++;
        bridge.send(Json.object("type", "planet-store", "seq", storeSeq, "puts", new ArrayList<>(storePuts), "takes", new ArrayList<>(storeTakes)));
        storePuts.clear();
        storeTakes.clear();
    }

    /**
     * What SS14's storages on the planet hold now (planet-stores {seq, stores: [[x, y, free, {item: count}]]}),
     * after every put and take up to {@code seq}: each storage shows that, less what was taken and put since.
     */
    public void handleStores(Jval msg){
        if(!active || Vars.world.width() != width) return;
        long seq = msg.getLong("seq", 0);
        while(!storeSent.isEmpty() && (long)storeSent.peek()[0] <= seq) storeSent.poll();
        Jval list = msg.get("stores");
        if(list == null || !list.isArray()) return;
        for(Jval e : list.asArray()){
            if(!e.isArray() || e.asArray().size < 4) continue;
            Tile tile = Vars.world.tile(e.asArray().get(0).asInt(), e.asArray().get(1).asInt());
            if(tile == null || !(tile.build instanceof RiftContent.PlanetStorage.PlanetStorageBuild b)) continue;
            b.items.clear();
            b.free = e.asArray().get(2).asInt();
            Jval counts = e.asArray().get(3);
            if(counts != null && counts.isObject()){
                for(var c : counts.asObject()){
                    mindustry.type.Item item = Vars.content.item(c.key);
                    if(item != null) b.items.add(item, Math.max(0, c.value.asInt()));
                }
            }
            for(Object[] sent : storeSent){
                if((int)sent[1] != tile.x || (int)sent[2] != tile.y) continue;
                int amount = (int)sent[4];
                if(amount < 0) b.items.remove((mindustry.type.Item)sent[3], Math.min(-amount, b.items.get((mindustry.type.Item)sent[3])));
                else b.free -= amount;
            }
        }
    }

    // ---- SS14 things lying on the planet ----

    /** Loose SS14 things on the planet: [id, x, y, layers], x and y in tiles. */
    private Jval loose;

    /** SS14's loose things on the planet changed (planet-loose): kept for taps, sent on to clients to draw. */
    public void handleLoose(Jval msg){
        if(!active) return;
        Jval list = msg.get("items");
        loose = list != null && list.isArray() ? list : null;
        if(loose != null){
            for(Jval e : loose.asArray()) if(e.isArray() && e.asArray().size >= 4) requestLayers(e.asArray().get(3));
        }
        bridge.relay("hb-planet-loose", loose == null ? "[]" : loose.toString(Jval.Jformat.plain));
    }

    /** The loose SS14 thing lying nearest a tile, within 0.75 of a tile, or null. */
    public String looseAt(int x, int y){
        if(!active || loose == null) return null;
        String best = null;
        float bestDist = 0.75f;
        for(Jval e : loose.asArray()){
            if(!e.isArray() || e.asArray().size < 3) continue;
            float d = Math.max(Math.abs(e.asArray().get(1).asFloat() - x), Math.abs(e.asArray().get(2).asFloat() - y));
            if(d < bestDist){
                bestDist = d;
                best = e.asArray().get(0).asString();
            }
        }
        return best;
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
