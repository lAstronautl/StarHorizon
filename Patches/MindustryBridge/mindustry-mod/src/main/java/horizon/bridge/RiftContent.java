package horizon.bridge;

import mindustry.gen.Building;
import mindustry.type.Category;
import mindustry.type.ItemStack;
import mindustry.world.Block;
import mindustry.world.meta.BuildVisibility;

import static mindustry.content.Items.*;
import static mindustry.type.ItemStack.with;

/** Content for the SS14 rift: its anchor block and the stand-in for SS14 structures. */
public final class RiftContent{
    public static Block rift, structure;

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
