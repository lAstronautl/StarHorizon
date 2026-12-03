package horizon.bridge;

import arc.graphics.Color;
import mindustry.content.StatusEffects;
import mindustry.entities.bullet.*;
import mindustry.game.Team;
import mindustry.gen.Building;
import mindustry.gen.Bullet;
import mindustry.type.Item;
import mindustry.type.Category;
import mindustry.type.ItemStack;
import mindustry.world.Block;
import mindustry.world.blocks.environment.Floor;
import mindustry.world.blocks.environment.Prop;
import mindustry.world.blocks.environment.StaticWall;
import mindustry.world.meta.BuildVisibility;

import static mindustry.content.Items.*;
import static mindustry.type.ItemStack.with;

/** Content for the SS14 rift: its anchor block and the stand-in for SS14 structures. */
public final class RiftContent{
    public static Block rift, structure;

    /**
     * SS14 things with no Mindustry counterpart (a crowbar, a mug...) travel in Mindustry as parcels. Mindustry items
     * have no identity of their own and can't be added while a game runs, so there are fixed slots: each slot is its
     * own item and holds one SS14 thing at a time. The thing itself waits on the SS14 server; clients draw the slot's
     * item with the thing's SS14 sprite (RiftClient), so a parcel looks like what is in it on conveyors, in a
     * drone's hands and in the core.
     */
    public static final int PARCEL_SLOTS = 64;
    public static final String PARCEL_PREFIX = "horizon-bridge-ss14-parcel-";
    public static final String PARCEL_ICON = "horizon-bridge-ss14-parcel";
    public static final Item[] parcels = new Item[PARCEL_SLOTS];

    /** The parcel slot of an item, or -1 if it isn't a parcel. */
    public static int parcelSlot(Item item){
        if(item == null || !item.name.startsWith(PARCEL_PREFIX)) return -1;
        try{
            int slot = Integer.parseInt(item.name.substring(PARCEL_PREFIX.length()));
            return slot >= 0 && slot < PARCEL_SLOTS && parcels[slot] == item ? slot : -1;
        }catch(NumberFormatException e){
            return -1;
        }
    }

    private RiftContent(){
    }

    /**
     * Stand-in for an SS14 structure. Solid, so Mindustry units bump into SS14 walls and machines; it draws nothing
     * itself, because the client draws the SS14 structure's own sprite on its tile (RiftClient).
     */
    public static class Ss14Structure extends Block{
        public Ss14Structure(String name){
            super(name);
            size = 1;
            solid = true;
            update = false;
            destructible = true;
            health = 1000;
            rebuildable = false;
            configurable = true; // a tap opens the SS14 machine's panel
            requirements(Category.defense, BuildVisibility.hidden, ItemStack.empty);
        }

        /**
         * The structure lives in SS14, so hits don't wear this stand-in down: the bridge passes them over there,
         * sorted by what kind of shot it was, and SS14 decides when the structure breaks.
         */
        public class StructureBuild extends Building{
            @Override
            public void draw(){
            }

            @Override
            public void damage(Bullet bullet, Team source, float amount){
                hit(damageKind(bullet.type), amount);
            }

            @Override
            public void damage(float amount){
                hit("blunt", amount);
            }

            private void hit(String kind, float amount){
                if(HorizonBridgeMod.bridge != null && amount > 0f) HorizonBridgeMod.bridge.structureHit(tile, kind, amount);
            }
        }
    }

    /**
     * What SS14 damage a Mindustry shot does: "heat" (lasers, flames, incendiary), "shock" (lightning, EMP),
     * "blast" (splash, artillery, missiles, bombs) or "pierce" (plain bullets).
     */
    public static String damageKind(BulletType t){
        if(t == null) return "blunt";
        if(t instanceof LaserBulletType || t instanceof ContinuousLaserBulletType || t instanceof LaserBoltBulletType
            || t instanceof FireBulletType || t instanceof ContinuousFlameBulletType || t.makeFire || t.incendAmount > 0
            || t.status == StatusEffects.burning || t.status == StatusEffects.melting) return "heat";
        if(t instanceof LightningBulletType || t instanceof EmpBulletType || t.status == StatusEffects.shocked) return "shock";
        if(t.splashDamage > 0f || t instanceof ArtilleryBulletType || t instanceof MissileBulletType || t instanceof BombBulletType) return "blast";
        return "pierce";
    }

    /**
     * The SS14 planet as a Mindustry map (PlanetLink): its ground and water, its rock (a static wall: nobody can
     * remove it, every unit goes around it) and everything else that stands on it, trees and SS14 buildings alike
     * (a prop: a player's drone breaks it, enemy units neither shoot it nor walk through it, they go around).
     * Clients draw all of it with SS14's own sprites; these blocks' plain sprites only show until those arrive.
     */
    public static Floor planetGround, planetWater;
    public static Block planetRock, planetTree, planetDeco, planetBuilding, planetDoor, planetStorage, planetPower, planetLiquid, planetMachine;

    /**
     * SS14 rock holding ore, by the Mindustry item it gives: rock as planetRock is, but its units mine it as Mindustry
     * mines ore in walls, until SS14's vein is spent (PlanetLink). The Serpulo core units and miners mine walls here.
     */
    public static final java.util.Map<Item, Block> planetOreRocks = new java.util.HashMap<>();

    /**
     * An SS14 mob on the planet map (crew of NanoTrasen on the Sharded team, Syndicate on the aggressors'): a unit
     * that stands where the mob is in SS14 and does nothing of its own, so turrets and units of the other side shoot
     * it. It doesn't fall here: the damage goes to the mob in SS14 (PlanetLink), and it goes when the mob does.
     * Clients draw the mob with its SS14 sprites.
     */
    public static mindustry.type.UnitType ss14Mob;

    /**
     * An SS14 building on the planet map: a building of the players' team (Sharded), so enemy waves path into it,
     * shoot it and break it. Its health lives in SS14: hits go there with their kind of damage, the SS14 building
     * takes them with its own armour, and when it breaks there it is taken off here. The player's drone may take it
     * down too, and then it is gone in SS14 as well.
     */
    public static class PlanetStructure extends Block{
        public PlanetStructure(String name, boolean passable){
            super(name);
            size = 1;
            solid = !passable;
            hasShadow = false; // the SS14 sprite is drawn over it, a Mindustry shadow would only darken it
            alwaysReplace = true; // the player's drone builds its own in its place (and it goes in SS14)
            update = false;
            destructible = true;
            health = 1000;
            rebuildable = false;
            requirements(Category.defense, BuildVisibility.hidden, ItemStack.empty);
        }

        public class PlanetStructureBuild extends Building{
            @Override
            public void draw(){
                // The client draws the SS14 building here; the plain sprite only until that is known.
                if(!RiftClient.planetDraws(tile.x, tile.y)) super.draw();
            }

            @Override
            public void damage(Bullet bullet, Team source, float amount){
                hit(damageKind(bullet.type), amount);
            }

            @Override
            public void damage(float amount){
                hit("blunt", amount);
            }

            // Tapped, it opens the SS14 machine's panel (RiftClient asks SS14 what to show).
            @Override
            public void buildConfiguration(arc.scene.ui.layout.Table table){
                RiftClient.openSs14Panel(this, table);
            }

            // Its health is SS14's: mending goes there, and the new health comes back.
            @Override
            public void heal(float amount){
                if(HorizonBridgeMod.bridge != null && amount > 0f && maxHealth > 0f) HorizonBridgeMod.bridge.planet.structureHeal(tile, amount / maxHealth);
            }

            @Override
            public void heal(){
                heal(maxHealth);
            }

            private void hit(String kind, float amount){
                if(HorizonBridgeMod.bridge != null && amount > 0f) HorizonBridgeMod.bridge.planet.structureHit(tile, kind, amount);
            }
        }
    }

    /**
     * An SS14 door on the planet map, working like Mindustry's doors: closed, it stops everyone, so enemy waves have to
     * shoot it down (the hits go to the SS14 door); its own side (Sharded, NanoTrasen) gets it opened when a ground unit
     * of theirs comes up to it, like a blast door, and a Sharded player opens or closes it with a tap, like a door.
     *
     * Whether it is open is up to SS14 alone: this side only asks (PlanetLink.askDoor), and SS14 opens or closes the real
     * door if it can (bolted, welded or unpowered, it won't). The answer comes back as the cell's kind (door or
     * door-open). SS14 crew opening it there open it here too; crew standing in for SS14 mobs here don't trigger it.
     */
    public static class PlanetDoor extends PlanetStructure{
        public final int timerCheck = timers++;
        public float checkInterval = 20f, triggerMargin = 12f;
        private static final arc.math.geom.Rect rect = new arc.math.geom.Rect();
        private static final arc.struct.Seq<mindustry.gen.Unit> units = new arc.struct.Seq<>();

        public PlanetDoor(String name){
            super(name, true);
            solid = false;
            solidifes = true;
            teamPassable = true; // its own side paths through it; it opens for them
            update = true;
            consumesTap = true;
            configurable = false; // a tap opens or shuts it, as a door

            // A player's tap (the client calls configure, as for a door): open or close it, if SS14 lets.
            config(Boolean.class, (PlanetDoorBuild door, Boolean open) -> door.wanted(open));
        }

        public class PlanetDoorBuild extends PlanetStructureBuild{
            /** As SS14 has it (on clients, RiftClient's copy). */
            public boolean open;
            /** A player opened it: stays open with nobody near. */
            boolean held;
            /** This side asked it open: it asks it closed again once nobody of ours is near. */
            boolean weOpened;
            float lastAsk = -1000f;

            public boolean isOpen(){
                return mindustry.Vars.net.client() ? RiftClient.planetDoorOpen(tile.x, tile.y) : open;
            }

            @Override
            public boolean checkSolid(){
                return !isOpen();
            }

            /** SS14 says how the door stands. */
            public void setOpen(boolean now){
                if(now == open) return;
                open = now;
                if(!now){
                    held = false;
                    weOpened = false;
                }
                mindustry.Vars.pathfinder.updateTile(tile);
            }

            private void ask(boolean want){
                if(arc.util.Time.time - lastAsk < 60f) return;
                lastAsk = arc.util.Time.time;
                if(want) weOpened = true;
                if(HorizonBridgeMod.bridge != null) HorizonBridgeMod.bridge.planet.askDoor(tile, want);
            }

            void wanted(boolean want){
                if(mindustry.Vars.net.client()) return;
                held = want;
                if(want && !open) ask(true);
                else if(!want && open && !mindustry.entities.Units.anyEntities(tile)){
                    lastAsk = -1000f;
                    ask(false);
                }
            }

            @Override
            public void updateTile(){
                if(mindustry.Vars.net.client() || !timer(timerCheck, checkInterval)) return;
                units.clear();
                team.data().tree().intersect(rect.setSize(size * mindustry.Vars.tilesize + triggerMargin * 2f).setCenter(x, y), units);
                boolean near = units.contains(u -> u.isGrounded() && !u.type.allowLegStep && u.type != ss14Mob);
                if((held || near) && !open) ask(true);
                else if(!held && !near && open && weOpened && !mindustry.entities.Units.anyEntities(tile)) ask(false);
            }

            @Override
            public void tapped(){
                configure(!isOpen());
            }

            @Override
            public Boolean config(){
                return isOpen();
            }
        }
    }

    /**
     * An SS14 locker, closet or crate standing on the planet map: a Sharded storage for Mindustry's logistics. It
     * shows what SS14 has inside it (things with a Mindustry item: copper, lead...), belts and players put into it
     * (as long as SS14 says there's room) and unloaders and drones take from it. What it holds lives in SS14 alone:
     * each put and take goes there (PlanetLink.storePut/storeTake) and comes back in SS14's next count.
     */
    /**
     * An SS14 power link on the planet map: a battery of the players' power grid (nodes and neighbours join it as any
     * battery). Its charge here is its own, and the bridge evens it out with the SS14 battery's (PlanetLink), so power
     * runs between the two grids.
     */
    public static class PlanetPower extends PlanetStructure{
        public PlanetPower(String name, float capacity){
            super(name, false);
            hasPower = true;
            outputsPower = true;
            consumesPower = true;
            canOverdrive = false;
            flags = arc.struct.EnumSet.of(mindustry.world.meta.BlockFlag.battery);
            consumePowerBuffered(capacity);
        }

        public class PlanetPowerBuild extends PlanetStructureBuild{
            public float stored(){
                return power.status * block.consPower.capacity;
            }

            /** Adds (or takes, if negative) up to this much; returns what didn't fit. */
            public float charge(float amount){
                float cap = block.consPower.capacity, now = stored();
                float next = Math.max(0f, Math.min(cap, now + amount));
                power.status = cap <= 0f ? 0f : next / cap;
                return amount - (next - now);
            }
        }
    }

    /**
     * An SS14 liquid link on the planet map: a liquid block of the players' team, one liquid at a time. Conduits pointing
     * into it fill it; it pours what it holds into the conduits and blocks around it, as a liquid router does. Only the
     * liquids SS14 has a reagent for go in. The bridge evens out how full it is with the SS14 tank (PlanetLink).
     */
    public static class PlanetLiquid extends PlanetStructure{
        public PlanetLiquid(String name, float capacity){
            super(name, false);
            hasLiquids = true;
            outputsLiquid = true;
            liquidCapacity = capacity;
            update = true;
        }

        public class PlanetLiquidBuild extends PlanetStructureBuild{
            @Override
            public boolean acceptLiquid(Building source, mindustry.type.Liquid liquid){
                PlanetLink planet = HorizonBridgeMod.bridge == null ? null : HorizonBridgeMod.bridge.planet;
                return (source == null || source.team == team) && planet != null && planet.knowsLiquid(liquid)
                    && (liquids.current() == liquid || liquids.currentAmount() < 0.2f)
                    && liquids.get(liquid) < block.liquidCapacity;
            }

            @Override
            public void updateTile(){
                if(liquids.currentAmount() > 0.01f) dumpLiquid(liquids.current(), 2f);
            }

            /** Adds (or takes, if negative) up to this much of a liquid; returns what didn't fit or wasn't there. */
            public float fill(mindustry.type.Liquid liquid, float amount){
                if(amount > 0f){
                    if(liquids.current() != liquid && liquids.currentAmount() > 0.2f) return amount;
                    if(liquids.current() != liquid) liquids.clear();
                    float add = Math.min(amount, block.liquidCapacity - liquids.get(liquid));
                    if(add > 0f) liquids.add(liquid, add);
                    return amount - Math.max(0f, add);
                }
                float take = Math.min(-amount, liquids.get(liquid));
                if(take > 0f) liquids.remove(liquid, take);
                return amount + Math.max(0f, take);
            }
        }
    }

    /**
     * An SS14 machine with a material store on the planet map (a lathe...): belts, unloaders and drones put into it
     * the items SS14 says it takes now, and they go into the machine there (PlanetLink.machineFeed).
     */
    public static class PlanetMachine extends PlanetStructure{
        public PlanetMachine(String name){
            super(name, false);
            hasItems = true;
            acceptsItems = true;
            itemCapacity = 0;
        }

        public class PlanetMachineBuild extends PlanetStructureBuild{
            private boolean takes(Item item){
                PlanetLink planet = HorizonBridgeMod.bridge == null ? null : HorizonBridgeMod.bridge.planet;
                return planet != null && planet.machineTakes(tile, item);
            }

            @Override
            public boolean acceptItem(Building source, Item item){
                return (source == null || source.team == team) && takes(item);
            }

            @Override
            public void handleItem(Building source, Item item){
                handleStack(item, 1, null);
            }

            @Override
            public int acceptStack(Item item, int amount, mindustry.gen.Teamc source){
                return takes(item) ? Math.min(amount, 100) : 0;
            }

            @Override
            public void handleStack(Item item, int amount, mindustry.gen.Teamc source){
                if(amount > 0 && HorizonBridgeMod.bridge != null) HorizonBridgeMod.bridge.planet.machineFeed(tile, item, amount);
            }
        }
    }

    public static class PlanetStorage extends PlanetStructure{
        public PlanetStorage(String name){
            super(name, false);
            hasItems = true;
            acceptsItems = true;
            unloadable = true;
            itemCapacity = 100000;
            update = false;
        }

        public class PlanetStorageBuild extends PlanetStructureBuild{
            /** Room SS14 last reported, less what was put in since. */
            public int free;

            private int room(Item item){
                PlanetLink planet = HorizonBridgeMod.bridge == null ? null : HorizonBridgeMod.bridge.planet;
                return planet == null || !planet.landsOnGround(item) ? 0 : Math.max(0, free);
            }

            @Override
            public boolean acceptItem(Building source, Item item){
                return (source == null || source.team == team) && room(item) > 0;
            }

            @Override
            public void handleItem(Building source, Item item){
                handleStack(item, 1, null);
            }

            @Override
            public int acceptStack(Item item, int amount, mindustry.gen.Teamc source){
                return Math.min(amount, room(item));
            }

            @Override
            public void handleStack(Item item, int amount, mindustry.gen.Teamc source){
                if(amount <= 0 || HorizonBridgeMod.bridge == null) return;
                free -= amount;
                HorizonBridgeMod.bridge.planet.storePut(this, item, amount);
            }

            @Override
            public int removeStack(Item item, int amount){
                int n = Math.min(items.get(item), amount);
                if(n <= 0 || HorizonBridgeMod.bridge == null) return 0;
                items.remove(item, n);
                HorizonBridgeMod.bridge.planet.storeTake(this, item, n);
                return n;
            }
        }
    }

    public static void load(){
        planetGround = new Floor("ss14-ground", 0);
        planetWater = new Floor("ss14-water", 0){{
            isLiquid = true;
            drownTime = 200f;
            speedMultiplier = 0.2f;
            liquidDrop = mindustry.content.Liquids.water;
            status = StatusEffects.wet;
            statusDuration = 120f;
        }};
        planetRock = new StaticWall("ss14-rock"){{
            variants = 0;
            fillsTile = false; // no Mindustry darkness inside SS14 rock
        }};
        planetPower = new PlanetPower("ss14-power", 4000f);
        planetLiquid = new PlanetLiquid("ss14-liquid", 1000f);
        planetMachine = new PlanetMachine("ss14-machine");
        for(Item ore : new Item[]{copper, lead, sand, coal, titanium, thorium, scrap}){
            planetOreRocks.put(ore, new StaticWall("ss14-rock-" + ore.name){{
                variants = 0;
                fillsTile = false;
                itemDrop = ore;
            }});
        }
        for(mindustry.type.UnitType miner : new mindustry.type.UnitType[]{
            mindustry.content.UnitTypes.alpha, mindustry.content.UnitTypes.beta, mindustry.content.UnitTypes.gamma,
            mindustry.content.UnitTypes.mono}){
            miner.mineWalls = true;
        }
        ss14Mob = new mindustry.type.UnitType("ss14-mob"){
            {
                constructor = mindustry.gen.UnitEntity::create;
                flying = false;
                // Damage must land (with killable off Mindustry ignores it), so a lot of health instead, filled up
                // again every 0.1 s after the loss is sent to SS14: the mob there decides when it falls.
                health = 1000000f;
                speed = 0f;
                hitSize = 8f;
                physics = false;
                canDrown = false;
                useUnitCap = false;
                createWreck = false;
                createScorch = false;
                playerControllable = false;
                logicControllable = false;
                isEnemy = false;
                hidden = true;
                drawShields = false;
                controller = u -> new mindustry.entities.units.AIController(){
                    @Override
                    public void updateMovement(){
                    }

                    @Override
                    public void updateTargeting(){
                    }

                    @Override
                    public void updateWeapons(){
                    }
                };
            }

            @Override
            public void draw(mindustry.gen.Unit unit){
                // RiftClient draws the SS14 mob here.
            }
        };

        planetBuilding = new PlanetStructure("ss14-building", false);
        planetDoor = new PlanetDoor("ss14-door");
        planetStorage = new PlanetStorage("ss14-storage");
        planetDeco = new Prop("ss14-deco"){
            {
                solid = false;             // lamps, chairs and the like: units walk through
                unitMoveBreakable = false;
                breakable = true;
                alwaysReplace = true;
            }

            @Override
            public void drawBase(mindustry.world.Tile tile){
                if(!RiftClient.planetDraws(tile.x, tile.y)) super.drawBase(tile);
            }
        };
        planetTree = new Prop("ss14-tree"){
            {
                solid = true;              // ground units path around it
                unitMoveBreakable = false; // and don't crush it walking
                breakable = true;          // the player's drone may clear it
                alwaysReplace = true;
            }

            @Override
            public void drawBase(mindustry.world.Tile tile){
                // The client draws the SS14 thing here; the plain sprite only until that is known.
                if(!RiftClient.planetDraws(tile.x, tile.y)) super.drawBase(tile);
            }
        };

        for(int i = 0; i < PARCEL_SLOTS; i++){
            parcels[i] = new Item("ss14-parcel-" + i, Color.valueOf("b496ff")){{
                cost = 1f;
                hidden = true;                 // not a resource: keep it out of the database and planet lists
                fullOverride = PARCEL_ICON;    // a plain box until the client knows what is inside
            }};
        }

        rift = new Block("ss14-rift"){{
            size = 1;
            solid = false;
            update = true;
            destructible = true;
            health = 400;
            requirements(Category.effect, BuildVisibility.shown, with(copper, 50, lead, 30));
        }};

        structure = new Ss14Structure("ss14-structure");
    }
}
