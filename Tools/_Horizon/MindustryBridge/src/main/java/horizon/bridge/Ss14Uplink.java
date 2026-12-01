package horizon.bridge;

import mindustry.gen.Building;
import mindustry.type.Category;
import mindustry.type.Item;
import mindustry.world.Block;
import mindustry.world.meta.BuildVisibility;

import static mindustry.type.ItemStack.with;
import static mindustry.content.Items.*;

/** A block that takes items from conveyors and sends them to the linked SS14 server's receivers. */
public class Ss14Uplink extends Block{
    /** The uplink refuses items while this many units wait to be confirmed by SS14. */
    public int maxPending = 200;

    public Ss14Uplink(String name){
        super(name);
        size = 1;
        solid = true;
        update = false;
        hasItems = true;
        itemCapacity = 0;
        requirements(Category.distribution, BuildVisibility.shown, with(copper, 30, silicon, 20));
    }

    public class UplinkBuild extends Building{
        @Override
        public boolean acceptItem(Building source, Item item){
            BridgeServer bridge = HorizonBridgeMod.bridge;
            return bridge != null && bridge.connected() && bridge.pendingUnits() < maxPending;
        }

        @Override
        public void handleItem(Building source, Item item){
            HorizonBridgeMod.bridge.offer(item);
        }
    }
}
