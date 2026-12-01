package horizon.bridge;

import arc.func.Prov;
import mindustry.entities.units.AIController;
import mindustry.gen.UnitEntity;
import mindustry.type.Category;
import mindustry.type.ItemStack;
import mindustry.type.UnitType;
import mindustry.world.Block;
import mindustry.world.meta.BuildVisibility;

import static mindustry.content.Items.*;
import static mindustry.type.ItemStack.with;

/** Content for the SS14 rift: its anchor block, the stand-in for SS14 structures and the SS14 person hologram. */
public final class RiftContent{
    public static Block rift, structure;
    public static UnitType human;

    private RiftContent(){
    }

    /** An AI that does nothing: the bridge moves hologram units. */
    public static class MirrorAI extends AIController{
        @Override
        public void updateMovement(){
        }

        @Override
        public void updateTargeting(){
        }

        @Override
        public void updateWeapons(){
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

        structure = new Block("ss14-structure"){{
            size = 1;
            solid = true;
            update = false;
            destructible = true;
            health = 1000;
            rebuildable = false;
            requirements(Category.defense, BuildVisibility.hidden, ItemStack.empty);
        }};

        human = new UnitType("ss14-human"){{
            constructor = (Prov<UnitEntity>)UnitEntity::create;
            aiController = MirrorAI::new;
            controller = u -> new MirrorAI();
            flying = true;
            lowAltitude = true;
            speed = 0f;
            health = 1000000f;
            hittable = false;
            targetable = false;
            killable = false;
            physics = false;
            hidden = true;
            useUnitCap = false;
            playerControllable = false;
            logicControllable = false;
            allowedInPayloads = false;
            createWreck = false;
            createScorch = false;
            drawCell = false;
            canDrown = false;
            isEnemy = false;
            engineSize = 0f; // a hologram has no engine flame
        }};
    }
}
