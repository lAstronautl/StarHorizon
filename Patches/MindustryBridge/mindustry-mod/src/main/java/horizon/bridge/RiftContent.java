package horizon.bridge;

import arc.graphics.Color;
import mindustry.gen.Building;
import mindustry.type.Item;
import mindustry.type.Category;
import mindustry.type.ItemStack;
import mindustry.world.Block;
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
            requirements(Category.defense, BuildVisibility.hidden, ItemStack.empty);
        }

        public class StructureBuild extends Building{
            @Override
            public void draw(){
            }
        }
    }

    public static void load(){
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
