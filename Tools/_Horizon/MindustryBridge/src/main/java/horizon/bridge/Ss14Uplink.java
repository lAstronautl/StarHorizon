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
        // Without update or destructible Mindustry creates no Building for the tile, so nothing could accept items.
        update = true;
        destructible = true;
        hasItems = true;
        itemCapacity = 0;
        requirements(Category.distribution, BuildVisibility.shown, with(copper, 30, silicon, 20));
    }

    public class UplinkBuild extends Building{
        @Override
        public boolean acceptItem(Building source, Item item){
            // Clients simulate conveyors too but have no bridge; the server decides and syncs, so don't show a jam.
            if(mindustry.Vars.net.client()) return true;
            BridgeServer bridge = HorizonBridgeMod.bridge;
            return bridge != null && bridge.connected() && bridge.pendingUnits() < maxPending;
        }

        @Override
        public void handleItem(Building source, Item item){
            HorizonBridgeMod.bridge.offer(item);
        }
    }
}
