using System.Linq;
using System.Text.Json.Nodes;
using Content.Server._Horizon.MindustryBridge.Components;
using Content.Shared._Horizon.MindustryBridge;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Piping.Unary.Components;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.FixedPoint;
using Robust.Shared.Prototypes;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// Liquid links on the planet (<see cref="MindustryLiquidLinkComponent"/>): an SS14 tank that stands in Mindustry as a
/// liquid block its conduits fill and draw from (<c>liquid</c> cells). SS14 has no pipes for liquids; the tank is filled
/// and emptied here as any tank is. The bridge evens out how full the two sides are, the same way as for power:
/// <list type="number">
/// <item><c>planet-liquids {links: [[x, y, liquid, amount, capacity]]}</c> from Mindustry twice a second: what it holds
/// there (one liquid at a time, <c>""</c> for none).</item>
/// <item>SS14 moves a liquid of the table (<see cref="MindustryBridgeItemsPrototype.Liquids"/>) to the emptier side,
/// no more than <see cref="LiquidLinkMaxPerSecond"/>, and says so:
/// <c>planet-liquid-move {moves: [[x, y, liquid, units]]}</c>, to Mindustry if positive.</item>
/// <item>What Mindustry can't take or give comes back: <c>planet-liquid-back {backs: [[x, y, liquid, units]]}</c>.</item>
/// </list>
/// Mindustry holds one liquid at a time, so while it holds one, only that one moves. Other reagents in the tank stay.
/// Gas links (<see cref="MindustryGasLinkComponent"/>) work the same, with a canister's gas in place of a tank's
/// reagents (<see cref="MindustryBridgeItemsPrototype.Gases"/>, a unit a mole, <see cref="GasLinkFullMoles"/> counting as
/// full); one stands in Mindustry only while wrenched down, on a connector port, so it shares its gas with the pipes.
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly SharedSolutionContainerSystem _solutions = default!;

    private const string LiquidKind = "liquid";
    private const string LiquidLinkSolution = "tank";
    public const float LiquidLinkMaxPerSecond = 100f;

    public const float GasLinkFullMoles = 2000f;

    private Dictionary<string, ProtoId<ReagentPrototype>> _toReagent = new();
    private Dictionary<string, Gas> _toGas = new();

    private void LoadLiquidTable(MindustryBridgeItemsPrototype table)
    {
        _toReagent = new Dictionary<string, ProtoId<ReagentPrototype>>(table.Liquids);
        _toGas = new Dictionary<string, Gas>(table.Gases);
    }

    /// <summary>
    /// The Mindustry liquids a link may take: liquids for tanks, gases for canisters.
    /// </summary>
    private IEnumerable<string> LinkLiquids => _toReagent.Keys.Concat(_toGas.Keys);

    /// <summary>
    /// What a liquid or gas link holds, as the bridge sees it: how much of each Mindustry liquid, how full it is in all,
    /// how much makes it full, and how to put in or take out some of one.
    /// </summary>
    private sealed record LinkStore(
        Func<string, float> AmountOf,
        float Total,
        float Max,
        IEnumerable<string> Liquids,
        Action<string, float> Add);

    private LinkStore? LiquidLinkAt(int x, int y)
    {
        if (x < 0 || y < 0 || x >= _planetSize || y >= _planetSize || _planetKinds.Length != _planetSize * _planetSize
            || _planetKinds[y * _planetSize + x] != LiquidKind)
            return null;

        var (_, _, real, _) = PlanetCell(_planetOrigin + new Vector2i(x, y));
        if (real is not { } uid)
            return null;

        if (HasComp<MindustryLiquidLinkComponent>(uid)
            && _solutions.TryGetSolution(uid, LiquidLinkSolution, out var soln, out var solution))
        {
            var tank = soln.Value;
            return new LinkStore(
                l => _toReagent.TryGetValue(l, out var r) ? solution.GetTotalPrototypeQuantity(r.Id).Float() : 0f,
                solution.Volume.Float(),
                solution.MaxVolume.Float(),
                _toReagent.Keys,
                (l, units) =>
                {
                    if (!_toReagent.TryGetValue(l, out var r))
                        return;
                    if (units > 0f)
                        _solutions.TryAddReagent(tank, r.Id, FixedPoint2.New(units), out _);
                    else
                        _solutions.RemoveReagent(tank, r.Id, FixedPoint2.New(-units));
                });
        }

        if (HasComp<MindustryGasLinkComponent>(uid) && TryComp(uid, out GasCanisterComponent? canister))
        {
            var air = canister.Air;
            return new LinkStore(
                l => _toGas.TryGetValue(l, out var g) ? air.GetMoles(g) : 0f,
                air.TotalMoles,
                GasLinkFullMoles,
                _toGas.Keys,
                (l, units) =>
                {
                    if (!_toGas.TryGetValue(l, out var g))
                        return;
                    if (air.TotalMoles <= 0.01f)
                        air.Temperature = Atmospherics.T20C;
                    air.AdjustMoles(g, Math.Max(units, -air.GetMoles(g)));
                });
        }

        return null;
    }

    private void HandlePlanetLiquids(JsonObject message)
    {
        if (!_planetSynced || _conn == null || message["links"] is not JsonArray links)
            return;

        var moves = new JsonArray();
        foreach (var node in links)
        {
            if (node is not JsonArray l || l.Count < 5 || (int?) l[0] is not { } x || (int?) l[1] is not { } y
                || (string?) l[2] is not { } held || (float?) l[3] is not { } amount || (float?) l[4] is not { } capacity
                || !float.IsFinite(amount) || !float.IsFinite(capacity) || capacity <= 0f || capacity > 1e7f
                || amount < 0f || amount > capacity || LiquidLinkAt(x, y) is not { } link)
                continue;

            // The liquid that moves: what Mindustry holds, or, if it holds nothing, the one of ours we have most of.
            string? liquid;
            if (held != "" && amount > 0.01f)
                liquid = link.Liquids.Contains(held) ? held : null;
            else
                liquid = link.Liquids.Where(l => link.AmountOf(l) > 0.01f).OrderByDescending(link.AmountOf).FirstOrDefault();
            if (liquid == null)
                continue;
            if (held == "" || amount <= 0.01f)
                amount = 0f;

            var mine = link.AmountOf(liquid);
            var total = link.Total;
            var max = link.Max;
            if (max <= 0f)
                continue;

            // Both equally full after the move: (total - t) / max = (amount + t) / capacity.
            var t = (total * capacity - amount * max) / (max + capacity);
            var limit = LiquidLinkMaxPerSecond * PowerInterval;
            t = Math.Clamp(t, -limit, limit);
            t = Math.Clamp(t, -(max - total), mine);         // what we can give or hold
            t = Math.Clamp(t, -amount, capacity - amount);   // what they can, as last reported
            t = MathF.Round(t, 2);
            if (MathF.Abs(t) < 1f)
                continue;

            link.Add(liquid, -t);
            moves.Add(new JsonArray(x, y, liquid, t));
        }

        if (moves.Count > 0)
            _conn.Send(new JsonObject { ["type"] = "planet-liquid-move", ["moves"] = moves });
    }

    private void HandlePlanetLiquidBack(JsonObject message)
    {
        if (!_planetSynced || message["backs"] is not JsonArray backs)
            return;

        foreach (var node in backs)
        {
            if (node is not JsonArray b || b.Count < 4 || (int?) b[0] is not { } x || (int?) b[1] is not { } y
                || (string?) b[2] is not { } liquid || (float?) b[3] is not { } units || !float.IsFinite(units)
                || MathF.Abs(units) > 1e6f || LiquidLinkAt(x, y) is not { } link || !link.Liquids.Contains(liquid))
                continue;

            link.Add(liquid, units);
        }
    }
}
