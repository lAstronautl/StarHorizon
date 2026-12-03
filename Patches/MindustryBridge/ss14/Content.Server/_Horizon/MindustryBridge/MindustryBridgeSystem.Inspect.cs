using System.Linq;
using System.Text.Json.Nodes;
using Content.Shared._Horizon.MindustryBridge;
using Robust.Server.GameObjects;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// SS14's panel for Mindustry buildings. Used (the use key) on a building's stand-in, it shows what the building is,
/// its health, power and what it holds, and lets the player set it up as Mindustry players do: the item of a sorter
/// or unloader, the liquid of a liquid source, a switch or door, a unit factory's plan, a message block's text.
/// While it is open, Mindustry is asked about the building each second (<c>inspect {id, x, y[, space]}</c> →
/// <c>inspected</c>); a choice goes there as <c>configure {x, y[, space], value}</c>.
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly UserInterfaceSystem _ui = default!;

    private const float InspectInterval = 1f;
    private const string IconKeyPrefix = "md:";

    private float _inspectAccumulator;
    private readonly HashSet<EntityUid> _inspected = new();
    private readonly Dictionary<long, EntityUid> _inspects = new();

    private void InitializeInspect()
    {
        Subs.BuiEvents<MindustryRiftProxyComponent>(MindustryProxyUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnPanelOpened);
            subs.Event<BoundUIClosedEvent>(OnPanelClosed);
            subs.Event<MindustryProxyConfigureMessage>(OnPanelConfigure);
        });
    }

    private void OnPanelOpened(Entity<MindustryRiftProxyComponent> ent, ref BoundUIOpenedEvent args)
    {
        _inspected.Add(ent.Owner);
        _ui.SetUiState(ent.Owner, MindustryProxyUiKey.Key, new MindustryProxyUiState());
        Inspect(ent.Owner);
    }

    private void OnPanelClosed(Entity<MindustryRiftProxyComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, MindustryProxyUiKey.Key))
            _inspected.Remove(ent.Owner);
    }

    private void OnPanelConfigure(Entity<MindustryRiftProxyComponent> ent, ref MindustryProxyConfigureMessage args)
    {
        if (ProxyMessage(ent.Owner, "configure") is not { } message)
            return;
        message["value"] = args.Value.Length > 220 ? args.Value[..220] : args.Value;
        _conn!.Send(message);
        Inspect(ent.Owner);
    }

    private void Inspect(EntityUid proxy)
    {
        if (ProxyMessage(proxy, "inspect") is not { } message)
            return;
        var id = _nextHandRequest++;
        message["id"] = id;
        _inspects[id] = proxy;
        _conn!.Send(message);
    }

    private void UpdateInspect(float frameTime)
    {
        _inspectAccumulator += frameTime;
        if (_inspectAccumulator < InspectInterval)
            return;
        _inspectAccumulator = 0f;

        // Answers that never came are forgotten.
        if (_inspects.Count > 200)
            _inspects.Clear();

        foreach (var proxy in _inspected.ToArray())
        {
            if (TerminatingOrDeleted(proxy) || !_ui.IsUiOpen(proxy, MindustryProxyUiKey.Key))
            {
                _inspected.Remove(proxy);
                continue;
            }
            Inspect(proxy);
        }
    }

    private MindustryUiEntry Entry(JsonArray a, int iconAt)
    {
        var entry = new MindustryUiEntry { Name = (string?) a[0] ?? "", Label = (string?) a[1] ?? "" };
        if (iconAt == 3 && a.Count > 2 && (float?) a[2] is { } amount)
            entry.Amount = amount;
        if (a.Count > iconAt && a[iconAt] is JsonArray icon && icon.Count >= 2 && (string?) icon[0] is { } key
            && key.StartsWith(IconKeyPrefix) && (string?) icon[1] is { } file)
        {
            entry.IconKey = key;
            entry.IconFile = file;
            RequestMindustrySprite(key);
        }
        return entry;
    }

    private List<MindustryUiEntry> Entries(JsonNode? node, int iconAt, int max) =>
        node is JsonArray list
            ? list.OfType<JsonArray>().Where(a => a.Count >= 2).Take(max).Select(a => Entry(a, iconAt)).ToList()
            : new();

    private void HandleInspected(JsonObject message)
    {
        if ((long?) message["id"] is not { } id || !_inspects.Remove(id, out var proxy)
            || TerminatingOrDeleted(proxy) || !_ui.IsUiOpen(proxy, MindustryProxyUiKey.Key))
            return;

        var state = new MindustryProxyUiState { Waiting = false };
        if ((bool?) message["gone"] == true)
        {
            state.Gone = true;
            _ui.SetUiState(proxy, MindustryProxyUiKey.Key, state);
            return;
        }

        state.Name = (string?) message["name"] ?? "";
        state.Block = (string?) message["block"] ?? "";
        state.Health = (float?) message["health"] ?? 0f;
        state.MaxHealth = (float?) message["maxHealth"] ?? 0f;
        state.Stored = (float?) message["stored"];
        state.Capacity = (float?) message["capacity"];
        state.Power = (float?) message["power"];
        state.Items = Entries(message["items"], 3, 40);
        state.Liquids = Entries(message["liquids"], 3, 10);
        if (message["config"] is JsonObject config)
        {
            state.ConfigKind = (string?) config["kind"] ?? "none";
            state.ConfigValue = (string?) config["value"] ?? "";
            state.Options = Entries(config["options"], 2, 100);
        }

        _ui.SetUiState(proxy, MindustryProxyUiKey.Key, state);
    }
}
