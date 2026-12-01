package horizon.bridge;

import arc.Core;
import arc.files.Fi;
import arc.graphics.g2d.TextureAtlas;
import arc.graphics.g2d.TextureAtlas.AtlasRegion;
import arc.graphics.g2d.TextureAtlas.TextureAtlasData;
import arc.graphics.g2d.TextureRegion;
import arc.util.Log;
import mindustry.world.Block;

import javax.imageio.ImageIO;
import java.awt.image.BufferedImage;
import java.io.*;
import java.nio.file.*;
import java.util.*;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;

/**
 * Mindustry's own sprites for the SS14 side of the rift, read from the game's sprite atlas.
 * The dedicated server ships without sprites, so this reads them from a Mindustry client jar on the same machine
 * (HORIZON_BRIDGE_MINDUSTRY_JAR, or the setting horizonbridge-mindustry-jar). Pure Java: no graphics context needed.
 *
 * Keys: md:block:&lt;name&gt;, md:unit:&lt;name&gt;, md:floor:&lt;name&gt;, md:region:&lt;name&gt;. A set is every region named
 * &lt;name&gt;, &lt;name&gt;-* or &lt;name&gt;&lt;digits&gt; (variants), so all of a block's parts and animation frames come along.
 */
public class MindustrySprites{
    public static final int MAX_BUNDLE_BYTES = 2 * 1024 * 1024;

    private final File jar;
    private List<TextureAtlasData.Region> regions;
    private final Map<String, BufferedImage> pages = new HashMap<>();
    private final Map<String, Map<String, byte[]>> cache = new HashMap<>();
    private Path extracted;

    public MindustrySprites(File jar){
        this.jar = jar;
    }

    public boolean available(){
        return jar != null && jar.isFile();
    }

    private synchronized void load() throws IOException{
        if(regions != null) return;
        extracted = Files.createTempDirectory("horizon-bridge-atlas");
        try(ZipFile zip = new ZipFile(jar)){
            Enumeration<? extends ZipEntry> entries = zip.entries();
            while(entries.hasMoreElements()){
                ZipEntry e = entries.nextElement();
                String n = e.getName();
                if(!n.startsWith("sprites/") || n.indexOf('/', "sprites/".length()) != -1) continue;
                if(!n.endsWith(".aatls") && !(n.endsWith(".png") && n.startsWith("sprites/sprites"))) continue;
                try(InputStream in = zip.getInputStream(e)){
                    Files.copy(in, extracted.resolve(n.substring("sprites/".length())), StandardCopyOption.REPLACE_EXISTING);
                }
            }
        }
        Fi pack = new Fi(extracted.resolve("sprites.aatls").toFile());
        if(!pack.exists()) throw new IOException("no sprites/sprites.aatls in " + jar);
        TextureAtlasData data = new TextureAtlasData(pack, new Fi(extracted.toFile()), false);
        regions = new ArrayList<>();
        for(TextureAtlasData.Region r : data.getRegions()) regions.add(r);
        Log.info("[horizon-bridge] Read @ sprite regions from @", regions.size(), jar.getName());
    }

    private BufferedImage page(TextureAtlasData.Region r) throws IOException{
        String file = r.page.textureFile.name();
        BufferedImage img = pages.get(file);
        if(img == null){
            img = ImageIO.read(extracted.resolve(file).toFile());
            pages.put(file, img);
        }
        return img;
    }

    private Set<String> names;

    /** The first of these region names that exists in the atlas, or null. */
    public synchronized String firstExisting(String... candidates){
        try{
            if(!available()) return null;
            load();
            if(names == null){
                names = new HashSet<>();
                for(TextureAtlasData.Region r : regions) names.add(r.name);
            }
            for(String c : candidates) if(names.contains(c)) return c;
        }catch(IOException e){
            Log.err("[horizon-bridge] @", e.getMessage());
        }
        return null;
    }

    private TextureAtlas namesAtlas;
    private final Map<Block, List<String>> icons = new HashMap<>();

    /**
     * The regions Mindustry draws a block's icon from, bottom first (base, rotating parts, top, team colour...), as
     * Block.icons() gives them on a client. The dedicated server never loads sprites, so the block is loaded once
     * against an atlas of region names only (no pixels), and the names are read back. Empty if that fails.
     * Must run on the game thread.
     */
    public synchronized List<String> iconLayers(Block block){
        List<String> cached = icons.get(block);
        if(cached != null) return cached;

        List<String> result = new ArrayList<>();
        TextureAtlas previous = Core.atlas;
        try{
            if(available()){
                load();
                if(namesAtlas == null){
                    namesAtlas = new TextureAtlas();
                    for(TextureAtlasData.Region r : regions){
                        AtlasRegion a = new AtlasRegion();
                        a.name = r.name;
                        a.width = r.width;
                        a.height = r.height;
                        namesAtlas.getRegionMap().put(r.name, a);
                        namesAtlas.getRegions().add(a);
                    }
                    namesAtlas.setErrorRegion("error");
                }
                Core.atlas = namesAtlas;
                block.loadIcon();
                block.load();
                block.resetGeneratedIcons();
                for(TextureRegion r : block.getGeneratedIcons()){
                    if(r instanceof AtlasRegion a && a.name != null && !a.name.equals("error") && !result.contains(a.name)) result.add(a.name);
                }
            }
        }catch(Throwable e){
            Log.debug("[horizon-bridge] No icon layers for @: @", block.name, e.toString());
            result.clear();
        }finally{
            block.resetGeneratedIcons();
            Core.atlas = previous;
        }
        icons.put(block, result);
        return result;
    }

    /** All regions of a set as PNG files ("&lt;region&gt;.png"), or null if the set is empty or unknown. */
    public synchronized Map<String, byte[]> bundle(String key){
        if(cache.containsKey(key)) return cache.get(key);
        Map<String, byte[]> files = null;
        try{
            String name = key.substring(key.lastIndexOf(':') + 1);
            if(available() && key.startsWith("md:") && !name.isEmpty()){
                load();
                boolean exact = key.startsWith("md:region:");
                files = new LinkedHashMap<>();
                int total = 0;
                for(TextureAtlasData.Region r : regions){
                    if(!(r.name.equals(name) || (!exact && (r.name.startsWith(name + "-") || isVariant(r.name, name))))) continue;
                    BufferedImage src = page(r);
                    BufferedImage sub = src.getSubimage(r.left, r.top, r.rotate ? r.height : r.width, r.rotate ? r.width : r.height);
                    ByteArrayOutputStream out = new ByteArrayOutputStream();
                    ImageIO.write(sub, "png", out);
                    byte[] bytes = out.toByteArray();
                    total += bytes.length;
                    if(total > MAX_BUNDLE_BYTES) break;
                    files.put(r.name + ".png", bytes);
                }
                if(files.isEmpty()) files = null;
            }
        }catch(IOException | RuntimeException e){
            Log.err("[horizon-bridge] Could not read sprites for @: @", key, e.getMessage());
            files = null;
        }
        cache.put(key, files);
        return files;
    }

    private static boolean isVariant(String region, String name){
        if(!region.startsWith(name) || region.length() == name.length()) return false;
        for(int i = name.length(); i < region.length(); i++){
            if(!Character.isDigit(region.charAt(i))) return false;
        }
        return true;
    }
}
