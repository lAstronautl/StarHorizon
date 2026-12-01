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
}
