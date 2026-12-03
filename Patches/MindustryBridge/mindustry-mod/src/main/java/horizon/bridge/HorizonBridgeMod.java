package horizon.bridge;

import arc.Core;
import arc.util.CommandHandler;
import arc.util.Log;
import arc.util.Strings;
import arc.util.Timer;
import mindustry.Vars;
import mindustry.mod.Mod;

/**
 * Horizon bridge: links this Mindustry server with a StarHorizon (Space Station 14) server so items cross between them.
 * Configure with the environment variables HORIZON_BRIDGE_TOKEN and HORIZON_BRIDGE_PORT, or the server command
 * {@code horizonbridge token <secret>} / {@code horizonbridge port <port>} and a restart.
 */
public class HorizonBridgeMod extends Mod{
    public static BridgeServer bridge;
    public static Ss14Uplink uplink;

    @Override
    public void loadContent(){
        uplink = new Ss14Uplink("ss14-uplink");
        RiftContent.load();
    }

    @Override
    public void init(){
        if(!Vars.headless){
            RiftClient.init(); // clients only receive and draw what the server relays
            return;
        }

        String token = env("HORIZON_BRIDGE_TOKEN", Core.settings.getString("horizonbridge-token", ""));
        int port = Strings.parseInt(env("HORIZON_BRIDGE_PORT", ""), Core.settings.getInt("horizonbridge-port", 6570));
        if(token.isEmpty()){
            Log.warn("[horizon-bridge] No token set; the bridge is off. Use 'horizonbridge token <secret>' and restart.");
            return;
        }

        bridge = new BridgeServer(port, token);
        String spritesJar = env("HORIZON_BRIDGE_MINDUSTRY_JAR", Core.settings.getString("horizonbridge-mindustry-jar", ""));
        if(!spritesJar.isEmpty()){
            bridge.sprites = new MindustrySprites(new java.io.File(spritesJar));
            if(!bridge.sprites.available()) Log.warn("[horizon-bridge] Mindustry jar for sprites not found: @", spritesJar);
        }else{
            Log.warn("[horizon-bridge] No Mindustry client jar set (HORIZON_BRIDGE_MINDUSTRY_JAR); SS14 won't get Mindustry sprites.");
        }
        Vars.netServer.addPacketHandler("hb-req", (player, key) -> bridge.sendBundleToPlayer(player, key));
        Vars.netServer.addPacketHandler("hb-ss14-panel", (player, payload) -> bridge.planet.panelAsked(player, payload));
        Vars.netServer.addPacketHandler("hb-ss14-act", (player, payload) -> bridge.planet.panelAct(player, payload));
        arc.Events.on(mindustry.game.EventType.PlayerJoin.class, e -> bridge.announceTo(e.player));
        arc.Events.on(mindustry.game.EventType.PlayerChatEvent.class, e -> bridge.onPlayerChat(e.player, e.message));
        arc.Events.run(mindustry.game.EventType.Trigger.update, () -> bridge.planet.trackMining());
        // Counted after the wave spawns: the wave that just came is one less. Told two seconds on, once its units are
        // out and counted.
        arc.Events.on(mindustry.game.EventType.WaveEvent.class, e -> {
            int came = Vars.state.wave - 1;
            arc.util.Timer.schedule(() -> arc.Core.app.post(() -> bridge.planet.sendWave(came)), 2f);
        });
        arc.Events.on(mindustry.game.EventType.TapEvent.class, e -> bridge.onTap(e.player, e.tile));
        arc.Events.on(mindustry.game.EventType.WorldLoadEvent.class, e -> {
            bridge.resetParcels();
            bridge.resetProxies();
            bridge.planet.onWorldLoad();
        });
        arc.Events.on(mindustry.game.EventType.BlockBuildBeginEvent.class, e -> bridge.planet.onBuildBegin(e.tile, e.breaking));
        arc.Events.on(mindustry.game.EventType.BlockBuildEndEvent.class, e -> {
            bridge.onBuildEnd(e.tile, e.breaking);
            bridge.planet.onBuildEnd(e.tile, e.breaking);
        });
        // A player dropping what their unit carries: on the planet map it lands on SS14's ground. The packet is
        // handled as always afterwards (the load goes from the unit).
        Vars.net.handleServer(mindustry.gen.DropItemCallPacket.class, (con, packet) -> {
            if(con.player != null) bridge.planet.onDrop(con.player);
            packet.handleServer(con);
        });
        bridge.fx.init();
        bridge.start();
        Timer.schedule(() -> Core.app.post(bridge::tick), 0.5f, 0.5f);
        Timer.schedule(() -> Core.app.post(bridge::fastTick), 0.1f, 0.1f);
    }

    @Override
    public void registerServerCommands(CommandHandler handler){
        handler.register("horizonbridge", "[setting] [value]", "Show the SS14 bridge status; set 'token' or 'port' (restart to apply); 'send <item>:<amount>' ships items to SS14 for testing.", args -> {
            if(args.length == 0){
                Log.info("[horizon-bridge] @", bridge == null ? "off (no token)" : bridge.describe());
            }else if(args.length == 2 && args[0].equals("token")){
                Core.settings.put("horizonbridge-token", args[1]);
                Log.info("[horizon-bridge] Token saved. Restart the server to apply.");
            }else if(args.length == 2 && args[0].equals("send")){
                // Admin test: ship items to SS14 as if an uplink took them in. Format: <item> or <item>:<amount>.
                String[] parts = args[1].split(":");
                mindustry.type.Item item = Vars.content.item(parts[0]);
                int amount = parts.length > 1 ? Strings.parseInt(parts[1], 1) : 1;
                if(bridge == null || item == null || amount <= 0){
                    Log.err("[horizon-bridge] Bridge off or unknown item '@'", parts[0]);
                }else{
                    for(int i = 0; i < amount; i++) bridge.offer(item);
                    Log.info("[horizon-bridge] Queued @ @ for SS14", amount, item.name);
                }
            }else if(args.length == 2 && args[0].equals("mindustry-jar")){
                Core.settings.put("horizonbridge-mindustry-jar", args[1]);
                Log.info("[horizon-bridge] Mindustry jar for sprites saved. Restart the server to apply.");
            }else if(args.length == 2 && args[0].equals("request")){
                if(bridge == null) Log.err("[horizon-bridge] Bridge off");
                else{
                    bridge.requestSs14(args[1]);
                    Log.info("[horizon-bridge] Asked SS14 for @", args[1]);
                }
            }else if(args.length == 1 && args[0].equals("sprites")){
                Log.info("[horizon-bridge] SS14 sprite sets: @ @", bridge == null ? 0 : bridge.ss14SpriteCount(), bridge == null ? "" : bridge.ss14SpriteKeys());
            }else if(args.length == 2 && args[0].equals("port")){
                Core.settings.put("horizonbridge-port", Strings.parseInt(args[1], 6570));
                Log.info("[horizon-bridge] Port saved. Restart the server to apply.");
            }else{
                Log.err("Usage: horizonbridge [token|port] [value]");
            }
        });
    }

    private static String env(String name, String fallback){
        String v = System.getenv(name);
        return v == null || v.isEmpty() ? fallback : v;
    }
}
