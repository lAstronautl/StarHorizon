using Robust.Shared;
using Robust.Shared.Configuration;

namespace Content.Shared._Horizon.MindustryBridge;

/// <summary>
/// Settings of the Mindustry bridge. Kept in their own class so the patch adds files instead of editing the game's CVars.
/// </summary>
[CVarDefs]
public sealed class MindustryBridgeCVars : CVars
{
    /// <summary>
    /// Whether the bridge to a Mindustry server is on.
    /// </summary>
    public static readonly CVarDef<bool> Enabled =
        CVarDef.Create("mindustrybridge.enabled", false, CVar.SERVERONLY);

    /// <summary>
    /// host:port of the horizon-bridge mod on the Mindustry server.
    /// </summary>
    public static readonly CVarDef<string> Address =
        CVarDef.Create("mindustrybridge.address", "127.0.0.1:6570", CVar.SERVERONLY);

    /// <summary>
    /// Shared secret with the horizon-bridge mod. With an empty token the bridge doesn't connect.
    /// </summary>
    public static readonly CVarDef<string> Token =
        CVarDef.Create("mindustrybridge.token", "", CVar.SERVERONLY | CVar.CONFIDENTIAL);

    /// <summary>
    /// Multiplier for damage crossing the rift both ways: Mindustry shots on SS14 structures and SS14 shots on
    /// Mindustry buildings. At 1 a Mindustry copper wall (320 health) and an SS14 solid wall (breaks at 400) last
    /// about as long against the same gun.
    /// </summary>
    public static readonly CVarDef<float> DamageScale =
        CVarDef.Create("mindustrybridge.damage_scale", 1f, CVar.SERVERONLY);

    /// <summary>
    /// Whether the SS14 planet becomes the Mindustry map (the bridge sends a square of it around its outpost).
    /// </summary>
    public static readonly CVarDef<bool> PlanetLink =
        CVarDef.Create("mindustrybridge.planet_link", true, CVar.SERVERONLY);

    /// <summary>
    /// Which planet (a Horizon planet prototype spawned at round start) is the Mindustry map.
    /// </summary>
    public static readonly CVarDef<string> Planet =
        CVarDef.Create("mindustrybridge.planet", "Grasslands", CVar.SERVERONLY);

    /// <summary>
    /// Side of the planet square in tiles (Mindustry allows up to 500).
    /// </summary>
    public static readonly CVarDef<int> PlanetSize =
        CVarDef.Create("mindustrybridge.planet_size", 200, CVar.SERVERONLY);
}
