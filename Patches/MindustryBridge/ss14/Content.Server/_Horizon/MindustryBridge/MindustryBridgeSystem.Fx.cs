using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Content.Shared._Horizon.MindustryBridge;
using Content.Shared.Explosion;
using Content.Shared.Explosion.Components;
using Content.Shared.Item;
using Content.Shared.Projectiles;
using Robust.Shared.Map.Components;
using Robust.Shared.Spawners;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// What is flying and burning on the planet, for each game to draw the other's with the other's own graphics.
/// <list type="bullet">
/// <item>SS14 → Mindustry (<c>planet-fx</c>, every 0.1 s): projectiles and short-lived effect entities (sparks,
/// flashes, smoke) with their SS14 layers, and the fire of explosions tile by tile with its fire.rsi frame.</item>
/// <item>Mindustry → SS14 (<c>planet-mdfx</c>): bullets and the effects Mindustry plays, relayed to clients
/// (<see cref="MindustryPlanetFxEvent"/>), which draw them as Mindustry does.</item>
/// </list>
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly SharedAppearanceSystem _appearance = default!;

    private const float FxInterval = 0.1f;
    private const int MaxFxItems = 300, MaxFireTiles = 1500;
    private float _fxAccumulator;
    private bool _fxWasEmpty = true;

    private void UpdateFx(float frameTime)
    {
        _fxAccumulator += frameTime;
        if (_fxAccumulator < FxInterval)
            return;
        _fxAccumulator = 0f;

        if (!Connected || _conn == null || !_planetSynced || _planetMap is not { } map)
            return;

        var items = new JsonArray();
        void Add(EntityUid uid, TransformComponent xform)
        {
            if (items.Count >= MaxFxItems || xform.MapUid != map || _visuals.Layers(uid) is not { } layers)
                return;
            var world = _transform.GetWorldPosition(xform);
            var x = world.X - _planetOrigin.X - 0.5f;
            var y = world.Y - _planetOrigin.Y - 0.5f;
            if (x < -1 || y < -1 || x > _planetSize || y > _planetSize)
                return;
            var json = LayersJson(layers);
            if (json.Count == 0)
                return;
            var rotation = (float) _transform.GetWorldRotation(xform).Degrees;
            items.Add(new JsonArray(MathF.Round(x, 2), MathF.Round(y, 2), MathF.Round(rotation), json));
        }

        var projectiles = EntityQueryEnumerator<ProjectileComponent, TransformComponent>();
        while (projectiles.MoveNext(out var uid, out _, out var xform))
            Add(uid, xform);

        // Effects: things that only show for a moment (sparks, muzzle flashes, smoke), not items left lying.
        var effects = EntityQueryEnumerator<TimedDespawnComponent, TransformComponent>();
        while (effects.MoveNext(out var uid, out var despawn, out var xform))
        {
            if (despawn.Lifetime <= 10f && !HasComp<ItemComponent>(uid) && !HasComp<ProjectileComponent>(uid) && !xform.Anchored)
                Add(uid, xform);
        }

        var fire = ExplosionFire(map);
        if (items.Count == 0 && fire.Count == 0 && _fxWasEmpty)
            return;
        _fxWasEmpty = items.Count == 0 && fire.Count == 0;
        _conn.Send(new JsonObject { ["type"] = "planet-fx", ["items"] = items, ["fire"] = fire });
    }

    /// <summary>
    /// Burning tiles of explosions on the planet as SS14 draws them: <c>[x, y, key, state, color]</c>, the tiles of
    /// each step so far, each with the fire frame its step's intensity picks.
    /// </summary>
    private JsonArray ExplosionFire(EntityUid map)
    {
        var fire = new JsonArray();
        var query = EntityQueryEnumerator<ExplosionVisualsComponent>();
        while (query.MoveNext(out var uid, out var visuals))
        {
            if (visuals.Intensity.Count == 0 || !_proto.TryIndex<ExplosionPrototype>(visuals.ExplosionType, out var type))
                continue;
            if (!_appearance.TryGetData(uid, ExplosionAppearanceData.Progress, out int progress))
                progress = 1;
            progress = Math.Min(progress, visuals.Intensity.Count - 1);

            var rsi = type.TexturePath.ToString();
            if (rsi.StartsWith("/Textures/"))
                rsi = rsi["/Textures/".Length..];
            var key = "ss14:rsi:" + rsi;
            var states = _visuals.OrderedStates(rsi);
            if (states.Count == 0 || !EnsureSpriteSent(key))
                continue;
            var color = type.FireColor?.ToHex();

            void AddTiles(Dictionary<int, List<Vector2i>> steps, Func<Vector2i, Vector2> toWorld)
            {
                for (var step = 0; step <= progress; step++)
                {
                    if (!steps.TryGetValue(step, out var tiles))
                        continue;
                    var frame = (int) Math.Min(visuals.Intensity[step] / type.IntensityPerState, Math.Min(type.FireStates, states.Count) - 1);
                    var state = states[Math.Max(0, frame)];
                    foreach (var tile in tiles)
                    {
                        if (fire.Count >= MaxFireTiles)
                            return;
                        var world = toWorld(tile);
                        var x = (int) MathF.Floor(world.X) - _planetOrigin.X;
                        var y = (int) MathF.Floor(world.Y) - _planetOrigin.Y;
                        if (x < 0 || y < 0 || x >= _planetSize || y >= _planetSize)
                            continue;
                        fire.Add(new JsonArray(x, y, key, state, color));
                    }
                }
            }

            // Tiles off any grid (a planet tile nobody has walked to yet is not spawned): the explosion's own space grid.
            if (visuals.Epicenter.MapId == Comp<MapComponent>(map).MapId && visuals.SpaceTiles is { } space)
            {
                var size = Math.Max((ushort) 1, visuals.SpaceTileSize);
                AddTiles(space, t => Vector2.Transform((new Vector2(t.X, t.Y) + new Vector2(0.5f)) * size, visuals.SpaceMatrix));
            }

            foreach (var (gridUid, steps) in visuals.Tiles)
            {
                if (TerminatingOrDeleted(gridUid) || Transform(gridUid).MapUid != map || !TryComp(gridUid, out MapGridComponent? grid))
                    continue;
                var matrix = _transform.GetWorldMatrix(gridUid);
                AddTiles(steps, t => Vector2.Transform(_map.GridTileToLocal(gridUid, grid, t).Position, matrix));
            }
        }

        return fire;
    }

    /// <summary>
    /// Mindustry's bullets and effects on the planet, for SS14 clients to draw: sprite sets are fetched, the rest
    /// is passed on as it came.
    /// </summary>
    private void HandlePlanetMindustryFx(JsonObject message)
    {
        if (!_planetSynced || _planetMap is not { } map)
            return;

        static Color ColorOf(JsonNode? node) =>
            (string?) node is { } hex && Color.TryFromHex("#" + hex) is { } c ? c : Color.White;
        static float F(JsonNode? node) => node is JsonValue v && v.TryGetValue(out float f) && float.IsFinite(f) ? f : 0f;

        var ev = new MindustryPlanetFxEvent { Map = GetNetEntity(map), Origin = _planetOrigin };

        if (message["types"] is JsonObject types)
        {
            foreach (var (id, node) in types)
            {
                if (node is not JsonObject t || !int.TryParse(id, out var typeId))
                    continue;
                var type = new MindustryBulletType
                {
                    Id = typeId, Kind = (string?) t["kind"] ?? "", Sprite = (string?) t["sprite"] ?? "",
                    Width = F(t["width"]), Height = F(t["height"]), ShrinkY = F(t["shrinkY"]),
                    Lifetime = F(t["lifetime"]), LengthFalloff = F(t["lengthFalloff"]),
                    Front = ColorOf(t["front"]), Back = ColorOf(t["back"]),
                };
                if (t["colors"] is JsonArray colors)
                    type.Colors.AddRange(colors.Select(ColorOf));
                if (type.Sprite.Length > 0)
                {
                    RequestMindustrySprite("md:region:" + type.Sprite);
                    RequestMindustrySprite("md:region:" + type.Sprite + "-back");
                }
                ev.Types.Add(type);
            }
        }

        if (message["bullets"] is JsonArray bullets)
        {
            foreach (var node in bullets)
            {
                if (node is not JsonArray b || b.Count < 8 || ev.Bullets.Count >= 500)
                    continue;
                ev.Bullets.Add(new MindustryBullet
                {
                    Type = (int) F(b[0]), Position = new Vector2(F(b[1]), F(b[2])), Rotation = F(b[3]),
                    Velocity = new Vector2(F(b[4]), F(b[5])), Fin = F(b[6]), Data = F(b[7]),
                });
            }
        }

        if (message["effects"] is JsonArray effects)
        {
            foreach (var node in effects)
            {
                if (node is not JsonArray e || e.Count < 5 || ev.Effects.Count >= 400)
                    continue;
                var effect = new MindustryEffect
                {
                    Position = new Vector2(F(e[1]), F(e[2])), Rotation = F(e[3]), Color = ColorOf(e[4]),
                };
                if (e[0] is JsonObject p)
                {
                    effect.Name = "class:" + ((string?) p["class"] ?? "");
                    effect.Params = p.Where(kv => kv.Value is JsonValue)
                        .ToDictionary(kv => kv.Key, kv => kv.Value!.ToString());
                }
                else
                {
                    effect.Name = (string?) e[0] ?? "";
                }

                ev.Effects.Add(effect);
            }
        }

        RaiseNetworkEvent(ev);
    }
}
