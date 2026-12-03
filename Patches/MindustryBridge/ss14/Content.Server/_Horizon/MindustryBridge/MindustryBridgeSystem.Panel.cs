using System.Linq;
using System.Text.Json.Nodes;
using Content.Server.Lathe;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Shared.Lathe;
using Content.Shared.Materials;
using Content.Shared.Research.Prototypes;
using Content.Shared.Storage.Components;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// Mindustry's panel for SS14 machines on the planet. A Mindustry player taps an SS14 building there and its panel
/// opens; Mindustry asks what to show (<c>ss14-panel {id, x, y}</c>) and SS14 answers with lines and actions
/// (<c>ss14-panel {id, x, y, title, lines, actions: [[action, label]]}</c>). An action pressed there comes back
/// (<c>ss14-act {x, y, action}</c>) and is done here as the machine's own panel would do it:
/// <list type="bullet">
/// <item>a lathe: what it can make now with what it holds (<c>lathe:recipe</c> queues one), and what it holds;</item>
/// <item>an APC: its breaker (<c>apc-toggle</c>);</item>
/// <item>a battery: its charge; a locker or crate: what is in it; any building: its health.</item>
/// </list>
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly LatheSystem _lathe = default!;
    [Dependency] private readonly ApcSystem _apc = default!;
    [Dependency] private readonly SharedMaterialStorageSystem _materials = default!;

    private const int MaxPanelRecipes = 24, MaxPanelLines = 16;
    private const string LatheAction = "lathe:", ApcToggleAction = "apc-toggle";

    private EntityUid? PanelTarget(JsonObject message, out int x, out int y)
    {
        x = (int?) message["x"] ?? -1;
        y = (int?) message["y"] ?? -1;
        if (!_planetSynced || x < 0 || y < 0 || x >= _planetSize || y >= _planetSize)
            return null;
        // The machine on the tile, if there is one (an APC on its wall), else what stands there.
        var (_, _, real, all) = PlanetCell(_planetOrigin + new Vector2i(x, y));
        foreach (var (_, thing) in all)
        {
            if (thing is { } uid && (HasComp<LatheComponent>(uid) || HasComp<ApcComponent>(uid) || HasComp<BatteryComponent>(uid)
                                     || HasComp<EntityStorageComponent>(uid) || HasComp<MaterialStorageComponent>(uid)))
                return uid;
        }
        return real;
    }

    private void HandleSs14Panel(JsonObject message)
    {
        if (_conn == null)
            return;
        var target = PanelTarget(message, out var x, out var y);
        var reply = new JsonObject { ["type"] = "ss14-panel", ["id"] = message["id"]?.DeepClone(), ["x"] = x, ["y"] = y };
        if (target is not { } uid || TerminatingOrDeleted(uid))
        {
            reply["title"] = Loc.GetString("mindustry-ss14-panel-gone");
            reply["lines"] = new JsonArray();
            reply["actions"] = new JsonArray();
            _conn.Send(reply);
            return;
        }

        var lines = new List<string>
        {
            Loc.GetString("mindustry-ss14-panel-health", ("percent", (int) MathF.Round(HealthShare(uid) * 100f))),
        };
        var actions = new JsonArray();

        if (TryComp(uid, out BatteryComponent? battery))
            lines.Add(Loc.GetString("mindustry-ss14-panel-charge", ("charge", (int) (battery.CurrentCharge / 1000f)),
                ("max", (int) (battery.MaxCharge / 1000f))));

        if (TryComp(uid, out ApcComponent? apc))
        {
            lines.Add(Loc.GetString(apc.MainBreakerEnabled ? "mindustry-ss14-panel-apc-on" : "mindustry-ss14-panel-apc-off"));
            actions.Add(new JsonArray(ApcToggleAction,
                Loc.GetString(apc.MainBreakerEnabled ? "mindustry-ss14-panel-apc-turn-off" : "mindustry-ss14-panel-apc-turn-on")));
        }

        if (TryComp(uid, out EntityStorageComponent? storage))
        {
            var inside = storage.Contents.ContainedEntities
                .GroupBy(e => Name(e))
                .Select(g => (Name: g.Key, Count: g.Sum(e => TryComp(e, out Content.Shared.Stacks.StackComponent? s) ? s.Count : 1)))
                .OrderByDescending(g => g.Count).Take(MaxPanelLines).ToList();
            lines.Add(Loc.GetString(inside.Count == 0 ? "mindustry-ss14-panel-empty" : "mindustry-ss14-panel-inside"));
            lines.AddRange(inside.Select(g => $"  {g.Name} × {g.Count}"));
        }

        if (TryComp(uid, out MaterialStorageComponent? materialStorage))
        {
            foreach (var (material, amount) in _materials.GetStoredMaterials((uid, materialStorage)).Where(m => m.Value > 0).Take(MaxPanelLines))
            {
                var name = _proto.TryIndex(material, out var proto) ? Loc.GetString(proto.Name) : material.Id;
                lines.Add($"  {name}: {amount}");
            }
        }

        if (TryComp(uid, out LatheComponent? lathe))
        {
            lines.Add(Loc.GetString("mindustry-ss14-panel-queue", ("count", lathe.Queue.Sum(b => b.ItemsRequested - b.ItemsPrinted))));
            foreach (var recipe in _lathe.GetAvailableRecipes(uid, lathe).Where(r => _lathe.CanProduce(uid, r, 1, lathe)).Take(MaxPanelRecipes))
                actions.Add(new JsonArray(LatheAction + recipe.Id, _lathe.GetRecipeName(recipe)));
            if (actions.Count == 0)
                lines.Add(Loc.GetString("mindustry-ss14-panel-lathe-nothing"));
        }

        reply["title"] = Name(uid);
        reply["lines"] = new JsonArray(lines.Select(l => (JsonNode) l).ToArray());
        reply["actions"] = actions;
        _conn.Send(reply);
    }

    /// <summary>
    /// An action pressed on Mindustry's panel. Only what the panel offered for that machine is done.
    /// </summary>
    private void HandleSs14Act(JsonObject message)
    {
        if (PanelTarget(message, out _, out _) is not { } uid || TerminatingOrDeleted(uid) || (string?) message["action"] is not { } action)
            return;

        if (action == ApcToggleAction && TryComp(uid, out ApcComponent? apc))
        {
            _apc.ApcToggleBreaker(uid, apc);
            return;
        }

        if (action.StartsWith(LatheAction) && TryComp(uid, out LatheComponent? lathe))
        {
            var id = action[LatheAction.Length..];
            if (!_lathe.GetAvailableRecipes(uid, lathe).Any(r => r.Id == id) || !_proto.TryIndex<LatheRecipePrototype>(id, out var recipe))
                return;
            if (_lathe.TryAddToQueue(uid, recipe, 1, lathe))
                _lathe.TryStartProducing(uid, lathe);
        }
    }
}
