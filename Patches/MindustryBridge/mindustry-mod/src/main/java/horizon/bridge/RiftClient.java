package horizon.bridge;

import arc.Core;
import arc.files.Fi;
import arc.graphics.Pixmap;
import arc.graphics.Texture;
import arc.graphics.g2d.TextureRegion;
import arc.util.Log;
import mindustry.Vars;
import mindustry.gen.Call;

import java.util.*;

/**
 * Client side of the mod: receives the SS14 sprite sets the server relays, keeps them in a disk cache
 * (data folder / horizon-bridge-cache / &lt;hash&gt;) and turns each file into a texture. Nothing here runs on the
 * dedicated server.
 */
public final class RiftClient{
    private static final Map<String, String> readyHash = new HashMap<>();
    private static final Map<String, Map<String, TextureRegion>> textures = new HashMap<>();
    private static final Map<String, String> files = new HashMap<>(); // "key\nhash\nname" -> base64 being assembled
    private static final Map<String, String[]> fileChunks = new HashMap<>();
    private static final Map<String, Set<String>> received = new HashMap<>();
    private static final Set<String> requested = new HashSet<>();

    private RiftClient(){
    }

    public static void init(){
        Vars.netClient.addPacketHandler("hb-avail", RiftClient::onAvailable);
        Vars.netClient.addPacketHandler("hb-file", RiftClient::onFile);
    }

    private static Fi cacheDir(){
        return Core.settings.getDataDirectory().child("horizon-bridge-cache");
    }

    public static boolean ready(String key){
        return textures.containsKey(key);
    }

    /** A texture of a ready SS14 sprite set by file name (e.g. "full.png" or "meta.json" is not a texture). */
    public static TextureRegion region(String key, String file){
        Map<String, TextureRegion> set = textures.get(key);
        return set == null ? null : set.get(file);
    }

    public static String meta(String key){
        String hash = readyHash.get(key);
        if(hash == null) return null;
        Fi meta = cacheDir().child(hash).child("meta.json");
        return meta.exists() ? meta.readString() : null;
    }

    private static boolean safe(String s){
        return s != null && !s.isEmpty() && s.length() <= 128 && !s.contains("/") && !s.contains("\\") && !s.contains("..");
    }

    private static void onAvailable(String contents){
        String[] parts = contents.split("\n", 2);
        if(parts.length != 2 || !safe(parts[1])) return;
        String key = parts[0], hash = parts[1];
        if(hash.equals(readyHash.get(key))) return;

        Fi dir = cacheDir().child(hash);
        if(dir.child(".complete").exists()){
            load(key, hash, dir);
            return;
        }
        if(requested.add(key + "\n" + hash)) Call.serverPacketReliable("hb-req", key);
    }

    private static void onFile(String contents){
        // key, hash, name, fileIndex, fileCount, chunkIndex, chunkCount, data
        String[] p = contents.split("\n", 8);
        if(p.length != 8 || !safe(p[1]) || !safe(p[2])) return;
        String key = p[0], hash = p[1], name = p[2];
        int fileCount, chunkIndex, chunkCount;
        try{
            fileCount = Integer.parseInt(p[4]);
            chunkIndex = Integer.parseInt(p[5]);
            chunkCount = Integer.parseInt(p[6]);
        }catch(NumberFormatException e){
            return;
        }
        if(fileCount <= 0 || fileCount > 256 || chunkCount <= 0 || chunkCount > 512 || chunkIndex < 0 || chunkIndex >= chunkCount) return;

        String fileId = key + "\n" + hash + "\n" + name;
        String[] chunks = fileChunks.computeIfAbsent(fileId, k -> new String[chunkCount]);
        if(chunks.length != chunkCount) return;
        chunks[chunkIndex] = p[7];
        for(String c : chunks) if(c == null) return;

        StringBuilder whole = new StringBuilder();
        for(String c : chunks) whole.append(c);
        fileChunks.remove(fileId);

        Fi dir = cacheDir().child(hash);
        try{
            dir.child(name).writeBytes(Base64.getDecoder().decode(whole.toString()));
        }catch(IllegalArgumentException e){
            return;
        }

        Set<String> got = received.computeIfAbsent(key + "\n" + hash, k -> new HashSet<>());
        got.add(name);
        if(got.size() < fileCount) return;

        received.remove(key + "\n" + hash);
        dir.child(".complete").writeString("");
        load(key, hash, dir);
    }

    private static void load(String key, String hash, Fi dir){
        Map<String, TextureRegion> set = new HashMap<>();
        for(Fi f : dir.list()){
            if(!f.extEquals("png")) continue;
            try{
                set.put(f.name(), new TextureRegion(new Texture(new Pixmap(f.readBytes()))));
            }catch(Exception e){
                Log.err("[horizon-bridge] Bad SS14 sprite @/@: @", key, f.name(), e.getMessage());
            }
        }
        textures.put(key, set);
        readyHash.put(key, hash);
    }
}
