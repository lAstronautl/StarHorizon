package horizon.bridge;

import arc.graphics.Color;
import arc.math.Interp;
import arc.util.Log;
import mindustry.Vars;
import mindustry.content.Fx;
import mindustry.ctype.Content;
import mindustry.ctype.ContentType;
import mindustry.entities.Effect;
import mindustry.entities.bullet.*;
import mindustry.entities.effect.*;
import mindustry.gen.Bullet;
import mindustry.gen.Groups;
import mindustry.type.UnitType;
import mindustry.type.Weapon;

import java.lang.reflect.Field;
import java.lang.reflect.Modifier;
import java.util.*;

/**
 * Mindustry's bullets and effects on the planet map, for SS14 clients to draw the way Mindustry does.
 *
 * A dedicated server never plays effects (Effect.create returns at once when headless), so every effect that
 * bullets, weapons, units and blocks hold in their fields is wrapped here: the wrapper reports what was played,
 * where, turned and coloured how, and plays the original (which does nothing here). Effects Mindustry calls
 * straight from Fx (final fields) can't be wrapped and don't cross.
 *
 * An effect crosses as its Fx name, or, for the effect classes built from parameters (wave, particle, explosion),
 * as its class and parameters. Bullets cross as their type (sprite, size, colours; laser bolts and lasers as
 * their stroke) and their position, rotation and velocity.
 */
public final class FxLink{
    private final BridgeServer bridge;
    private final Map<Effect, String> fxNames = new IdentityHashMap<>();
    private final Map<Effect, Map<String, Object>> generic = new IdentityHashMap<>();
    private final Map<Interp, String> interpNames = new IdentityHashMap<>();
    private final List<Object> played = new ArrayList<>();
    private final Set<Integer> typesSent = new HashSet<>();

    FxLink(BridgeServer bridge){
        this.bridge = bridge;
    }

    /** A wrapper that reports the original effect when played. */
    private final class Reported extends Effect{
        final Effect inner;

        Reported(Effect inner){
            this.inner = inner;
            this.lifetime = inner.lifetime;
            this.clip = inner.clip;
        }

        @Override
        public void create(float x, float y, float rotation, Color color, Object data){
            report(inner, x, y, rotation, color, data);
            inner.create(x, y, rotation, color, data);
        }
    }

    /** Wraps the effect fields of all content. Runs once on the server after content loads. */
    public void init(){
        for(Field f : Fx.class.getFields()){
            if(!Modifier.isStatic(f.getModifiers()) || !Effect.class.isAssignableFrom(f.getType())) continue;
            try{
                Effect e = (Effect)f.get(null);
                if(e != null) fxNames.put(e, f.getName());
            }catch(IllegalAccessException ignored){
            }
        }
        for(Field f : Interp.class.getFields()){
            if(!Modifier.isStatic(f.getModifiers()) || !Interp.class.isAssignableFrom(f.getType())) continue;
            try{
                Interp i = (Interp)f.get(null);
                if(i != null) interpNames.put(i, f.getName());
            }catch(IllegalAccessException ignored){
            }
        }

        int wrapped = 0;
        for(ContentType type : new ContentType[]{ContentType.bullet, ContentType.unit, ContentType.block}){
            for(Content c : Vars.content.getBy(type)){
                wrapped += wrapFields(c);
                if(c instanceof UnitType u){
                    for(Weapon w : u.weapons) wrapped += wrapFields(w);
                }
            }
        }
        Log.info("[horizon-bridge] Reporting @ content effects to SS14", wrapped);
    }

    private int wrapFields(Object o){
        int n = 0;
        for(Class<?> c = o.getClass(); c != null && c != Object.class; c = c.getSuperclass()){
            for(Field f : c.getDeclaredFields()){
                int mod = f.getModifiers();
                if(Modifier.isStatic(mod) || Modifier.isFinal(mod) || !Effect.class.isAssignableFrom(f.getType())) continue;
                try{
                    f.setAccessible(true);
                    Effect e = (Effect)f.get(o);
                    if(e == null || e == Fx.none || e instanceof Reported) continue;
                    f.set(o, new Reported(e));
                    n++;
                }catch(Exception ignored){
                }
            }
        }
        return n;
    }

    // ---- played effects ----

    private void report(Effect e, float x, float y, float rotation, Color color, Object data){
        PlanetLink planet = bridge.planet;
        if(!planet.active() || !bridge.connected() || played.size() >= 400) return;
        float tx = x / Vars.tilesize, ty = y / Vars.tilesize;
        if(tx < -2 || ty < -2 || tx > Vars.world.width() + 2 || ty > Vars.world.height() + 2) return;

        // Composite effects are played by their parts.
        if(e instanceof MultiEffect m){
            for(Effect part : m.effects) report(part, x, y, rotation, color, data);
            return;
        }
        if(e instanceof WrapEffect w){
            report(w.effect, x, y, w.rotation, w.color, data);
            return;
        }
        if(e instanceof Reported r){
            report(r.inner, x, y, rotation, color, data);
            return;
        }

        Object what = fxNames.get(e);
        if(what == null) what = genericOf(e);
        if(what == null) return;
        played.add(Arrays.asList(what, round(tx), round(ty), round(rotation), color.toString()));
    }

    private static float round(float v){
        return Math.round(v * 100f) / 100f;
    }

    /** Parameters of an effect built from a class (wave, particle, explosion), or null for any other. */
    private Map<String, Object> genericOf(Effect e){
        if(generic.containsKey(e)) return generic.get(e);
        Map<String, Object> out = null;
        String kind = e instanceof WaveEffect ? "wave" : e instanceof ParticleEffect ? "particle" : e instanceof ExplosionEffect ? "explosion" : null;
        if(kind != null){
            out = new LinkedHashMap<>();
            out.put("class", kind);
            out.put("lifetime", e.lifetime);
            for(Field f : e.getClass().getFields()){
                if(Modifier.isStatic(f.getModifiers()) || f.getDeclaringClass() == Effect.class) continue;
                try{
                    Object v = f.get(e);
                    if(v instanceof Float || v instanceof Integer || v instanceof Boolean || v instanceof String) out.put(f.getName(), v);
                    else if(v instanceof Color c) out.put(f.getName(), c.toString());
                    else if(v instanceof Interp i && interpNames.containsKey(i)) out.put(f.getName(), interpNames.get(i));
                }catch(IllegalAccessException ignored){
                }
            }
        }
        generic.put(e, out);
        return out;
    }

    // ---- bullets ----

    private Map<String, Object> typeOf(BulletType t){
        Map<String, Object> out = new LinkedHashMap<>();
        if(t instanceof BasicBulletType b && b.sprite != null){
            out.put("kind", "basic");
            out.put("sprite", b.sprite);
            out.put("width", b.width);
            out.put("height", b.height);
            out.put("front", b.frontColor.toString());
            out.put("back", b.backColor.toString());
            out.put("shrinkY", b.shrinkY);
        }else if(t instanceof LaserBoltBulletType b){
            out.put("kind", "laserbolt");
            out.put("width", b.width);
            out.put("height", b.height);
            out.put("front", b.frontColor.toString());
            out.put("back", b.backColor.toString());
        }else if(t instanceof LaserBulletType b){
            out.put("kind", "laser");
            out.put("width", b.width);
            out.put("lengthFalloff", b.lengthFalloff);
            List<String> colors = new ArrayList<>();
            for(Color c : b.colors) colors.add(c.toString());
            out.put("colors", colors);
        }else{
            return null;
        }
        out.put("lifetime", t.lifetime);
        return out;
    }

    /** Runs every 0.1 s: sends what was played since, and the bullets flying on the planet. */
    public void fastTick(){
        PlanetLink planet = bridge.planet;
        if(!planet.active() || !bridge.connected()){
            played.clear();
            return;
        }

        List<Object> bullets = new ArrayList<>();
        Map<String, Object> types = new LinkedHashMap<>();
        Groups.bullet.each(b -> {
            if(bullets.size() >= 500) return;
            BulletType t = b.type;
            if(!typesSent.contains((int)t.id)){
                Map<String, Object> desc = typeOf(t);
                typesSent.add((int)t.id);
                if(desc != null) types.put(String.valueOf(t.id), desc);
            }
            bullets.add(Arrays.asList(t.id, round(b.x / Vars.tilesize), round(b.y / Vars.tilesize), round(b.rotation()),
                round(b.vel.x / Vars.tilesize), round(b.vel.y / Vars.tilesize), round(b.fin()), round(b.fdata / Vars.tilesize)));
        });

        if(played.isEmpty() && bullets.isEmpty() && types.isEmpty() && lastEmpty) return;
        lastEmpty = played.isEmpty() && bullets.isEmpty();
        bridge.send(Json.object("type", "planet-mdfx", "effects", new ArrayList<>(played), "bullets", bullets, "types", types));
        played.clear();
    }

    private boolean lastEmpty = true;

    /** SS14 reconnected: it needs the bullet types again. */
    public void reset(){
        typesSent.clear();
        played.clear();
    }

    /** Types SS14 knows, for a bullet type map sent in full (called when SS14 connects). */
    public void forgetTypes(){
        typesSent.clear();
    }
}
