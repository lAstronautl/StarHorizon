using System.Globalization;
using System.Numerics;
using Content.Shared._Horizon.MindustryBridge;
using Robust.Client.Graphics;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Client._Horizon.MindustryBridge;

/// <summary>
/// Draws Mindustry's bullets and effects on the planet map the way Mindustry draws them. The bridge says what was
/// played (<see cref="MindustryPlanetFxEvent"/>); the drawing of each effect is Mindustry's own, repeated here with
/// the same shapes, colours and timing (<see cref="MindustryFx"/>). Bullets with sprites use Mindustry's sprites.
/// </summary>
public sealed class MindustryPlanetFxSystem : EntitySystem
{
    [Dependency] private readonly IOverlayManager _overlays = default!;
    [Dependency] private readonly IGameTiming _timing = default!;

    public readonly Dictionary<int, MindustryBulletType> Types = new();
    public List<MindustryBullet> Bullets = new();
    public TimeSpan BulletsAt;
    public readonly List<(MindustryEffect Effect, TimeSpan Start, float Lifetime, int Id)> Effects = new();
    public MapId Map = MapId.Nullspace;
    public Vector2 Origin;
    private int _nextId;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeNetworkEvent<MindustryPlanetFxEvent>(OnFx);
        _overlays.AddOverlay(new MindustryPlanetFxOverlay(this));
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _overlays.RemoveOverlay<MindustryPlanetFxOverlay>();
    }

    private void OnFx(MindustryPlanetFxEvent ev)
    {
        if (!TryGetEntity(ev.Map, out var map) || !TryComp(map, out MapComponent? mapComp))
            return;

        Map = mapComp.MapId;
        Origin = new Vector2(ev.Origin.X + 0.5f, ev.Origin.Y + 0.5f);
        foreach (var type in ev.Types)
            Types[type.Id] = type;
        Bullets = ev.Bullets;
        BulletsAt = _timing.RealTime;

        var now = _timing.RealTime;
        foreach (var effect in ev.Effects)
        {
            var lifetime = MindustryFx.Lifetime(effect);
            if (lifetime > 0f)
                Effects.Add((effect, now, lifetime, _nextId++));
        }

        if (Effects.Count > 1000)
            Effects.RemoveRange(0, Effects.Count - 1000);
    }
}

public sealed class MindustryPlanetFxOverlay : Overlay
{
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly IEntityManager _entities = default!;
    [Dependency] private readonly Robust.Shared.Prototypes.IPrototypeManager _proto = default!;

    private readonly MindustryPlanetFxSystem _system;
    private MindustrySpriteCacheSystem? _sprites;
    private readonly ShaderInstance _unshaded;

    // As SS14's own explosions: under the field of view, and lit by themselves (flashes and shots glow in the dark).
    public override OverlaySpace Space => OverlaySpace.WorldSpaceBelowFOV;

    private static readonly ProtoId<ShaderPrototype> UnshadedShader = "unshaded";

    public MindustryPlanetFxOverlay(MindustryPlanetFxSystem system)
    {
        IoCManager.InjectDependencies(this);
        _system = system;
        _unshaded = _proto.Index(UnshadedShader).Instance();
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        if (args.MapId != _system.Map || _system.Map == MapId.Nullspace)
            return;

        _sprites ??= _entities.System<MindustrySpriteCacheSystem>();
        var handle = args.WorldHandle;
        handle.UseShader(_unshaded);
        var paint = new MindustryPainter(handle, _system.Origin);
        var now = _timing.RealTime;

        // Bullets, moved on from where they were last reported.
        var since = (float) (now - _system.BulletsAt).TotalSeconds;
        if (since < 0.5f)
        {
            foreach (var bullet in _system.Bullets)
            {
                if (!_system.Types.TryGetValue(bullet.Type, out var type))
                    continue;
                var pos = (bullet.Position + bullet.Velocity * since * 60f) * 8f;
                var fin = Math.Clamp(bullet.Fin + since * 60f / Math.Max(1f, type.Lifetime), 0f, 1f);
                DrawBullet(paint, type, bullet, pos, fin);
            }
        }

        // Effects, each for its lifetime.
        _system.Effects.RemoveAll(e => (now - e.Start).TotalSeconds * 60f > e.Lifetime);
        foreach (var (effect, start, lifetime, id) in _system.Effects)
        {
            var time = (float) (now - start).TotalSeconds * 60f;
            var e = new FxState(id, time, lifetime, effect.Rotation, effect.Color, effect.Position.X * 8f, effect.Position.Y * 8f);
            MindustryFx.Render(paint, effect, e);
        }

        paint.Reset();
        handle.UseShader(null);
    }

    private void DrawBullet(MindustryPainter paint, MindustryBulletType type, MindustryBullet bullet, Vector2 pos, float fin)
    {
        switch (type.Kind)
        {
            case "basic":
            {
                var shrink = 1f - fin;
                var height = type.Height * (1f - type.ShrinkY + type.ShrinkY * shrink);
                var width = type.Width;
                if (_sprites!.TryGetTexture("md:region:" + type.Sprite + "-back", type.Sprite + "-back.png", out var back))
                    paint.Texture(back, pos.X, pos.Y, width, height, bullet.Rotation - 90f, type.Back);
                if (_sprites.TryGetTexture("md:region:" + type.Sprite, type.Sprite + ".png", out var front))
                    paint.Texture(front, pos.X, pos.Y, width, height, bullet.Rotation - 90f, type.Front);
                else
                {
                    paint.Color = type.Front;
                    paint.FillCircle(pos.X, pos.Y, width / 2f);
                }
                break;
            }
            case "laserbolt":
                paint.Color = type.Back;
                paint.Stroke = type.Width;
                paint.LineAngleCenter(pos.X, pos.Y, bullet.Rotation, type.Height);
                paint.Color = type.Front;
                paint.LineAngleCenter(pos.X, pos.Y, bullet.Rotation, type.Height / 2f);
                break;
            case "laser":
            {
                var length = bullet.Data * 8f * Math.Clamp(fin / 0.2f, 0f, 1f);
                var width = type.Width;
                foreach (var color in type.Colors)
                {
                    paint.Color = color;
                    width *= type.LengthFalloff;
                    paint.Stroke = width * (1f - fin);
                    paint.LineAngle(pos.X, pos.Y, bullet.Rotation, length);
                }
                break;
            }
        }
    }
}

/// <summary>
/// The moment of a playing effect, as Mindustry's EffectContainer gives it: time and lifetime in ticks.
/// </summary>
public readonly record struct FxState(int Id, float Time, float Lifetime, float Rotation, Color Color, float X, float Y)
{
    public float Fin => Lifetime <= 0f ? 1f : Math.Clamp(Time / Lifetime, 0f, 1f);
    public float Fout => 1f - Fin;
    public float Finpow => MindustryInterp.Apply("pow3Out", Fin);
    public float Fslope => (0.5f - MathF.Abs(Fin - 0.5f)) * 2f;
    public float FinOf(string interp) => MindustryInterp.Apply(interp, Fin);
    public float FoutOf(string interp) => MindustryInterp.Apply(interp, Fout);

    /// <summary>
    /// Runs <paramref name="draw"/> with time scaled to a shorter lifetime, while it lasts.
    /// </summary>
    public void Scaled(float lifetime, Action<FxState> draw)
    {
        if (Time <= lifetime)
            draw(this with { Lifetime = lifetime });
    }
}

/// <summary>
/// Mindustry's Draw/Lines/Fill calls on an SS14 draw handle: positions and sizes in Mindustry units (8 to a tile)
/// from the planet map's corner, angles in degrees anticlockwise from east.
/// </summary>
public sealed class MindustryPainter
{
    private readonly DrawingHandleWorld _handle;
    private readonly Vector2 _origin;
    public Color Color = Color.White;
    public float Stroke = 1f;

    // Reused vertex buffers (the client sandbox doesn't allow stackalloc).
    private readonly Vector2[] _quad = new Vector2[4];
    private readonly Vector2[] _tri = new Vector2[3];

    public MindustryPainter(DrawingHandleWorld handle, Vector2 origin)
    {
        _handle = handle;
        _origin = origin;
    }

    private Vector2 W(float x, float y) => _origin + new Vector2(x, y) / 8f;

    public void Reset()
    {
        Color = Color.White;
        Stroke = 1f;
    }

    public void Lerp(Color from, Color to, float t) => Color = Color.InterpolateBetween(from, to, Math.Clamp(t, 0f, 1f));

    public void Lerp(Color a, Color b, Color c, float t)
    {
        t = Math.Clamp(t, 0f, 1f) * 2f;
        Color = t < 1f ? Color.InterpolateBetween(a, b, t) : Color.InterpolateBetween(b, c, t - 1f);
    }

    public void Alpha(float a) => Color = Color.WithAlpha(Math.Clamp(a, 0f, 1f));

    public static Vector2 Trns(float angle, float length)
    {
        var r = angle * MathF.PI / 180f;
        return new Vector2(MathF.Cos(r), MathF.Sin(r)) * length;
    }

    public void Line(float x1, float y1, float x2, float y2)
    {
        if (Stroke <= 0f)
            return;
        var a = W(x1, y1);
        var b = W(x2, y2);
        var dir = b - a;
        if (dir.LengthSquared() < 1e-8f)
            return;
        var n = Vector2.Normalize(new Vector2(-dir.Y, dir.X)) * (Stroke / 16f);
        _quad[0] = a + n;
        _quad[1] = a - n;
        _quad[2] = b + n;
        _quad[3] = b - n;
        _handle.DrawPrimitives(DrawPrimitiveTopology.TriangleStrip, _quad, Color);
    }

    public void LineAngle(float x, float y, float angle, float length)
    {
        var d = Trns(angle, length);
        Line(x, y, x + d.X, y + d.Y);
    }

    public void LineAngleCenter(float x, float y, float angle, float length)
    {
        var d = Trns(angle, length / 2f);
        Line(x - d.X, y - d.Y, x + d.X, y + d.Y);
    }

    public void Poly(float x, float y, int sides, float radius, float rotation)
    {
        if (radius <= 0f)
            return;
        sides = Math.Max(3, sides);
        for (var i = 0; i < sides; i++)
        {
            var a = Trns(rotation + 360f * i / sides, radius);
            var b = Trns(rotation + 360f * (i + 1) / sides, radius);
            Line(x + a.X, y + a.Y, x + b.X, y + b.Y);
        }
    }

    public void Circle(float x, float y, float radius) => Poly(x, y, Math.Max(12, (int) (radius * 1.2f)), radius, 0f);

    public void FillCircle(float x, float y, float radius)
    {
        if (radius > 0f)
            _handle.DrawCircle(W(x, y), radius / 8f, Color);
    }

    public void FillSquare(float x, float y, float radius, float angle)
    {
        for (var i = 0; i < 4; i++)
        {
            var c = Trns(angle + 45f + 90f * i, radius * 1.41421356f);
            _quad[i] = W(x + c.X, y + c.Y);
        }

        _handle.DrawPrimitives(DrawPrimitiveTopology.TriangleFan, _quad, Color);
    }

    /// <summary>
    /// Drawf.tri: a triangle whose base (<paramref name="width"/> wide) sits on the point and whose tip is
    /// <paramref name="length"/> away towards <paramref name="rotation"/>.
    /// </summary>
    public void Tri(float x, float y, float width, float length, float rotation)
    {
        var side = Trns(rotation + 90f, width / 2f);
        var tip = Trns(rotation, length);
        _tri[0] = W(x + side.X, y + side.Y);
        _tri[1] = W(x - side.X, y - side.Y);
        _tri[2] = W(x + tip.X, y + tip.Y);
        _handle.DrawPrimitives(DrawPrimitiveTopology.TriangleList, _tri, Color);
    }

    public void Texture(Texture texture, float x, float y, float width, float height, float rotation, Color tint)
    {
        var center = W(x, y);
        var half = new Vector2(width, height) / 16f;
        var box = new Box2Rotated(new Box2(center - half, center + half), Angle.FromDegrees(rotation), center);
        _handle.DrawTextureRect(texture, box, tint);
    }
}

/// <summary>
/// The random spread of Mindustry's effects (Angles.randLenVectors): a seeded generator per effect, so its
/// particles keep their places through its life.
/// </summary>
public struct MindustryRand
{
    private ulong _state;

    public MindustryRand(long seed)
    {
        _state = (ulong) seed * 6364136223846793005UL + 1442695040888963407UL;
        Next();
    }

    private float Next()
    {
        _state ^= _state << 13;
        _state ^= _state >> 7;
        _state ^= _state << 17;
        return (_state >> 40) / (float) (1UL << 24);
    }

    public float Random(float max) => Next() * max;
    public float Random(float min, float max) => min + Next() * (max - min);
    public float Range(float range) => (Next() * 2f - 1f) * range;

    public static void LenVectors(long seed, int amount, float length, Action<float, float> each)
    {
        var rand = new MindustryRand(seed);
        for (var i = 0; i < amount; i++)
        {
            var v = MindustryPainter.Trns(rand.Random(360f), rand.Random(length));
            each(v.X, v.Y);
        }
    }

    public static void LenVectors(long seed, int amount, float length, float angle, float range, Action<float, float> each)
    {
        var rand = new MindustryRand(seed);
        for (var i = 0; i < amount; i++)
        {
            var v = MindustryPainter.Trns(angle + rand.Range(range), rand.Random(length));
            each(v.X, v.Y);
        }
    }

    /// <summary>
    /// Particles that each start at their own moment: (x, y, fin, fout) for each.
    /// </summary>
    public static void LenVectors(long seed, float fin, int amount, float length, Action<float, float, float, float> each)
    {
        var rand = new MindustryRand(seed);
        for (var i = 0; i < amount; i++)
        {
            var delay = rand.Random(0.5f);
            var f = Math.Clamp((fin - delay) / (1f - delay), 0f, 1f);
            var v = MindustryPainter.Trns(rand.Random(360f), f * length * rand.Random(0.5f, 1f));
            each(v.X, v.Y, f, 1f - f);
        }
    }
}

/// <summary>
/// Mindustry's Interp curves by name.
/// </summary>
public static class MindustryInterp
{
    public static float Apply(string? name, float a)
    {
        a = Math.Clamp(a, 0f, 1f);
        return name switch
        {
            "reverse" => 1f - a,
            "smooth" => a * a * (3f - 2f * a),
            "smoother" => a * a * a * (a * (a * 6f - 15f) + 10f),
            "slope" => 1f - MathF.Abs(a - 0.5f) * 2f,
            "pow2In" => a * a,
            "pow3In" => a * a * a,
            "pow4In" => a * a * a * a,
            "pow5In" => a * a * a * a * a,
            "pow2Out" => 1f - (1f - a) * (1f - a),
            "pow3Out" => 1f - MathF.Pow(1f - a, 3f),
            "pow4Out" => 1f - MathF.Pow(1f - a, 4f),
            "pow5Out" => 1f - MathF.Pow(1f - a, 5f),
            "pow10Out" => 1f - MathF.Pow(1f - a, 10f),
            "circleIn" => 1f - MathF.Sqrt(1f - a * a),
            "circleOut" => MathF.Sqrt(1f - (a - 1f) * (a - 1f)),
            "sineIn" => 1f - MathF.Cos(a * MathF.PI / 2f),
            "sineOut" => MathF.Sin(a * MathF.PI / 2f),
            "sine" => (1f - MathF.Cos(a * MathF.PI)) / 2f,
            "exp5Out" => 1f - MathF.Pow(2f, -5f * a * 2f),
            "exp10Out" => 1f - MathF.Pow(2f, -10f * a),
            "fade" => a * a * a * (a * (a * 6f - 15f) + 10f),
            _ => a,
        };
    }

    public static float Apply(string? name, float from, float to, float a) => from + (to - from) * Apply(name, a);
}

/// <summary>
/// Mindustry's effects, drawn as Mindustry's Fx draws them (content/Fx.java and entities/effect/*), by name.
/// </summary>
public static class MindustryFx
{
    private static readonly Color LightOrange = Color.FromHex("#f68021"), LighterOrange = Color.FromHex("#f6e096"),
        MissileYellow = Color.FromHex("#ffd2ae"), MissileYellowBack = Color.FromHex("#e58956"),
        BulletYellow = Color.FromHex("#fff8e8"), LightFlame = Color.FromHex("#ffdd55"), DarkFlame = Color.FromHex("#db401c"),
        LightPyraFlame = Color.FromHex("#ffb855"), DarkPyraFlame = Color.FromHex("#db661c"),
        Heal = Color.FromHex("#98ffa9"), LightGray = Color.FromHex("#bfbfbf"), Gray = Color.FromHex("#7f7f7f");

    private static readonly Dictionary<string, (float Lifetime, Action<MindustryPainter, FxState> Draw)> Named = new()
    {
        ["hitBulletSmall"] = (14, (p, e) => HitBullet(p, e, LightOrange, false)),
        ["hitBulletColor"] = (14, (p, e) => HitBullet(p, e, e.Color, false)),
        ["hitSquaresColor"] = (14, (p, e) => HitBullet(p, e, e.Color, true)),
        ["shootSmall"] = (8, (p, e) => Muzzle(p, e, LighterOrange, LightOrange, 1f, 5f, 15f, 3f)),
        ["shootBig"] = (9, (p, e) => Muzzle(p, e, LighterOrange, LightOrange, 1.2f, 7f, 25f, 4f)),
        ["shootSmallColor"] = (8, (p, e) => Muzzle(p, e, e.Color, Gray, 1f, 5f, 15f, 3f)),
        ["shootBigColor"] = (11, (p, e) => Muzzle(p, e, e.Color, Gray, 1.2f, 9f, 32f, 3f)),
        ["shootSmallSmoke"] = (20, (p, e) => Smoke(p, e, 5, 6f, 20f, 1.5f, 0f)),
        ["shootBigSmoke"] = (17, (p, e) => Smoke(p, e, 8, 19f, 10f, 2f, 0.2f)),
        ["shootSmallFlame"] = (32, (p, e) => Flame(p, e, LightFlame, DarkFlame, 12, 60f, 1.5f)),
        ["shootPyraFlame"] = (33, (p, e) => Flame(p, e, LightPyraFlame, DarkPyraFlame, 13, 70f, 1.6f)),
        ["shootLiquid"] = (15, (p, e) =>
        {
            p.Color = e.Color;
            MindustryRand.LenVectors(e.Id, 2, e.Finpow * 15f, e.Rotation, 11f, (x, y) => p.FillCircle(e.X + x, e.Y + y, 0.5f + e.Fout * 2.5f));
        }),
        ["hitFlameSmall"] = (14, (p, e) =>
        {
            p.Lerp(LightFlame, DarkFlame, e.Fin);
            p.Stroke = 0.5f + e.Fout;
            MindustryRand.LenVectors(e.Id, 2, 1f + e.Fin * 15f, e.Rotation, 50f,
                (x, y) => p.LineAngle(e.X + x, e.Y + y, Angle(x, y), e.Fout * 3f + 1f));
        }),
        ["blastExplosion"] = (22, (p, e) => Explosion(p, e, MissileYellow, Gray, MissileYellowBack, 6f, 3f, 15f, 3f, 1f, 23f, 3f, 4f, 0.5f, 23f, 5, 4)),
        ["flakExplosion"] = (20, (p, e) => Explosion(p, e, BulletYellow, Gray, LighterOrange, 6f, 3f, 10f, 3f, 1f, 23f, 3f, 3f, 0.5f, 23f, 5, 4)),
        ["massiveExplosion"] = (30, (p, e) => Explosion(p, e, MissileYellow, Gray, MissileYellowBack, 7f, 3f, 30f, 4f, 1f, 29f, 4f, 4f, 0.5f, 30f, 8, 6)),
        ["sparkShoot"] = (12, (p, e) =>
        {
            p.Lerp(Color.White, e.Color, e.Fin);
            p.Stroke = e.Fout * 1.2f + 0.6f;
            MindustryRand.LenVectors(e.Id, 7, 25f * e.Finpow, e.Rotation, 3f,
                (x, y) => p.LineAngle(e.X + x, e.Y + y, Angle(x, y), e.Fslope * 5f + 0.5f));
        }),
        ["hitLancer"] = (12, (p, e) =>
        {
            p.Color = Color.White;
            p.Stroke = e.Fout * 1.5f;
            MindustryRand.LenVectors(e.Id, 8, e.Finpow * 17f, (x, y) => p.LineAngle(e.X + x, e.Y + y, Angle(x, y), e.Fout * 4f + 1f));
        }),
        ["hitLaser"] = (8, (p, e) => Ring(p, e, Heal)),
        ["hitLaserColor"] = (8, (p, e) => Ring(p, e, e.Color)),
        ["smokeCloud"] = (70, (p, e) =>
        {
            MindustryRand.LenVectors(e.Id, e.Fin, 30, 30f, (x, y, fin, fout) =>
            {
                p.Color = Gray;
                p.Alpha((0.5f - MathF.Abs(fin - 0.5f)) * 2f);
                p.FillCircle(e.X + x, e.Y + y, 0.5f + fout * 4f);
            });
        }),
        ["dynamicExplosion"] = (30, DynamicExplosion),
    };

    private static float Angle(float x, float y) => MathF.Atan2(y, x) * 180f / MathF.PI;

    private static float P(MindustryEffect effect, string key, float fallback) =>
        effect.Params != null && effect.Params.TryGetValue(key, out var v)
        && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : fallback;

    private static string? S(MindustryEffect effect, string key) =>
        effect.Params != null && effect.Params.TryGetValue(key, out var v) ? v.Trim('"') : null;

    private static Color C(MindustryEffect effect, string key, Color fallback) =>
        S(effect, key) is { } hex && Color.TryFromHex("#" + hex) is { } c ? c : fallback;

    /// <summary>
    /// How long an effect plays, in ticks; 0 if it isn't one this side can draw.
    /// </summary>
    public static float Lifetime(MindustryEffect effect)
    {
        if (effect.Name.StartsWith("class:"))
            return P(effect, "lifetime", 0f);
        if (effect.Name == "dynamicExplosion")
            return 43f + effect.Rotation * 35f;
        return Named.TryGetValue(effect.Name, out var named) ? named.Lifetime : 0f;
    }

    public static void Render(MindustryPainter p, MindustryEffect effect, FxState e)
    {
        p.Reset();
        switch (effect.Name)
        {
            case "class:wave":
                Wave(p, effect, e);
                return;
            case "class:particle":
                Particle(p, effect, e);
                return;
            case "class:explosion":
                Explosion(p, e, C(effect, "waveColor", MissileYellow), C(effect, "smokeColor", Gray), C(effect, "sparkColor", MissileYellowBack),
                    P(effect, "waveLife", 6f), P(effect, "waveStroke", 3f), P(effect, "waveRad", 15f), P(effect, "sparkLen", 3f),
                    P(effect, "sparkStroke", 1f), P(effect, "sparkRad", 23f), P(effect, "sparkLen", 3f), P(effect, "smokeSize", 4f),
                    P(effect, "smokeSizeBase", 0.5f), P(effect, "smokeRad", 23f), (int) P(effect, "smokes", 5), (int) P(effect, "sparks", 4),
                    P(effect, "waveRadBase", 2f));
                return;
        }

        if (Named.TryGetValue(effect.Name, out var named))
            named.Draw(p, e);
    }

    // ---- shared shapes of Fx.java ----

    private static void HitBullet(MindustryPainter p, FxState e, Color to, bool squares)
    {
        p.Lerp(Color.White, to, e.Fin);
        e.Scaled(7f, s =>
        {
            p.Stroke = 0.5f + s.Fout;
            p.Circle(e.X, e.Y, s.Fin * 5f);
        });
        p.Stroke = 0.5f + e.Fout;
        MindustryRand.LenVectors(e.Id, 5, e.Fin * (squares ? 17f : 15f), (x, y) =>
        {
            if (squares)
                p.FillSquare(e.X + x, e.Y + y, e.Fout * 3.2f, Angle(x, y));
            else
                p.LineAngle(e.X + x, e.Y + y, Angle(x, y), e.Fout * 3f + 1f);
        });
    }

    private static void Muzzle(MindustryPainter p, FxState e, Color from, Color to, float baseWidth, float width, float front, float back)
    {
        p.Lerp(from, to, e.Fin);
        var w = baseWidth + width * e.Fout;
        p.Tri(e.X, e.Y, w, front * e.Fout, e.Rotation);
        p.Tri(e.X, e.Y, w, back * e.Fout, e.Rotation + 180f);
    }

    private static void Smoke(MindustryPainter p, FxState e, int amount, float length, float cone, float size, float baseSize)
    {
        p.Lerp(LighterOrange, LightGray, Gray, e.Fin);
        MindustryRand.LenVectors(e.Id, amount, e.Finpow * length, e.Rotation, cone,
            (x, y) => p.FillCircle(e.X + x, e.Y + y, e.Fout * size + baseSize));
    }

    private static void Flame(MindustryPainter p, FxState e, Color light, Color dark, int amount, float length, float size)
    {
        p.Lerp(light, dark, Gray, e.Fin);
        MindustryRand.LenVectors(e.Id, amount, e.Finpow * length, e.Rotation, 10f,
            (x, y) => p.FillCircle(e.X + x, e.Y + y, 0.65f + e.Fout * size));
    }

    private static void Ring(MindustryPainter p, FxState e, Color to)
    {
        p.Lerp(Color.White, to, e.Fin);
        p.Stroke = 0.5f + e.Fout;
        p.Circle(e.X, e.Y, e.Fin * 5f);
    }

    /// <summary>
    /// ExplosionEffect and the explosions of Fx that share its shape: a wave, smoke, sparks.
    /// </summary>
    private static void Explosion(MindustryPainter p, FxState e, Color wave, Color smoke, Color spark,
        float waveLife, float waveStroke, float waveRad, float sparkLen, float sparkStroke, float sparkRad, float sparkLength,
        float smokeSize, float smokeSizeBase, float smokeRad, int smokes, int sparks, float waveRadBase = 3f)
    {
        p.Color = wave;
        e.Scaled(waveLife, i =>
        {
            p.Stroke = waveStroke * i.Fout;
            p.Circle(e.X, e.Y, waveRadBase + i.Fin * waveRad);
        });

        p.Color = smoke;
        if (smokeSize > 0f)
            MindustryRand.LenVectors(e.Id, smokes, 2f + smokeRad * e.Finpow, (x, y) => p.FillCircle(e.X + x, e.Y + y, e.Fout * smokeSize + smokeSizeBase));

        p.Color = spark;
        p.Stroke = e.Fout * sparkStroke;
        MindustryRand.LenVectors(e.Id + 1, sparks, 1f + sparkRad * e.Finpow,
            (x, y) => p.LineAngle(e.X + x, e.Y + y, Angle(x, y), 1f + e.Fout * sparkLength));
    }

    private static void DynamicExplosion(MindustryPainter p, FxState b)
    {
        var intensity = Math.Max(0.5f, b.Rotation);
        var baseLifetime = 26f + intensity * 15f;
        b = b with { Lifetime = 43f + intensity * 35f };

        p.Color = Gray;
        p.Alpha(0.9f);
        for (var i = 0; i < 4; i++)
        {
            var rand = new MindustryRand(b.Id * 2 + i);
            var lenScl = rand.Random(0.4f, 1f);
            var fi = i;
            b.Scaled(b.Lifetime * lenScl, e =>
            {
                MindustryRand.LenVectors(e.Id + fi - 1, e.FinOf("pow10Out"), (int) (3f * intensity), 14f * intensity, (x, y, _, _) =>
                {
                    var fout = e.FoutOf("pow5Out") * 0.75f;
                    p.FillCircle(e.X + x, e.Y + y, fout * ((2f + intensity) * 1.8f));
                });
            });
        }

        b.Scaled(baseLifetime, e =>
        {
            e.Scaled(5f + intensity * 2.5f, i =>
            {
                p.Color = Color.White;
                p.Stroke = (3.1f + intensity / 5f) * i.Fout;
                p.Circle(e.X, e.Y, (3f + i.Fin * 14f) * intensity);
            });

            p.Lerp(LighterOrange, LightOrange, Gray, e.Fin);
            p.Stroke = 1.7f * e.Fout * (1f + (intensity - 1f) / 2f);
            MindustryRand.LenVectors(e.Id + 1, e.Finpow + 0.001f, (int) (9 * intensity), 40f * intensity,
                (x, y, _, outv) => p.LineAngle(e.X + x, e.Y + y, Angle(x, y), 1f + outv * 4f * (3f + intensity)));
        });
    }

    // ---- effect classes (entities/effect) ----

    private static void Wave(MindustryPainter p, MindustryEffect fx, FxState e)
    {
        var interp = S(fx, "interp");
        var fin = e.Fin;
        var offset = MindustryPainter.Trns(e.Rotation, P(fx, "offsetX", 0f)) + MindustryPainter.Trns(e.Rotation + 90f, P(fx, "offsetY", 0f));
        p.Lerp(C(fx, "colorFrom", Color.White), C(fx, "colorTo", Color.White), MindustryInterp.Apply(interp, fin));
        p.Stroke = MindustryInterp.Apply(interp, P(fx, "strokeFrom", 2f), P(fx, "strokeTo", 0f), fin);
        var rad = MindustryInterp.Apply(interp, P(fx, "sizeFrom", 0f), P(fx, "sizeTo", 100f), fin);
        var sides = (int) P(fx, "sides", -1f);
        p.Poly(e.X + offset.X, e.Y + offset.Y, sides <= 0 ? Math.Max(12, (int) (rad * 1.2f)) : sides, rad, P(fx, "rotation", 0f) + e.Rotation);
    }

    private static void Particle(MindustryPainter p, MindustryEffect fx, FxState e)
    {
        var interp = S(fx, "interp");
        var sizeInterp = S(fx, "sizeInterp") ?? interp;
        var colorInterp = S(fx, "colorInterp") ?? interp;
        var rotation = S(fx, "useRotation") == "false" ? 0f : e.Rotation;
        var rawfin = e.Fin;
        var fin = MindustryInterp.Apply(interp, rawfin);
        var particles = (int) P(fx, "particles", 6f);
        var cone = P(fx, "cone", 180f);
        var length = P(fx, "length", 20f);
        var baseLength = P(fx, "baseLength", 0f);
        var randLength = S(fx, "randLength") != "false";
        var offset = MindustryPainter.Trns(rotation, P(fx, "offsetX", 0f)) + MindustryPainter.Trns(rotation + 90f, P(fx, "offsetY", 0f));
        var ox = e.X + offset.X;
        var oy = e.Y + offset.Y;
        p.Lerp(C(fx, "colorFrom", Color.White), C(fx, "colorTo", Color.White), MindustryInterp.Apply(colorInterp, rawfin));

        var rand = new MindustryRand(e.Id);
        if (S(fx, "line") == "true")
        {
            p.Stroke = MindustryInterp.Apply(sizeInterp, P(fx, "strokeFrom", 2f), P(fx, "strokeTo", 0f), rawfin);
            var len = MindustryInterp.Apply(sizeInterp, P(fx, "lenFrom", 4f), P(fx, "lenTo", 2f), rawfin);
            for (var i = 0; i < particles; i++)
            {
                var l = length * fin + baseLength;
                var v = MindustryPainter.Trns(rotation + rand.Range(cone), randLength ? rand.Random(l) : l);
                p.LineAngle(ox + v.X, oy + v.Y, Angle(v.X, v.Y), len);
            }
        }
        else
        {
            var rad = MindustryInterp.Apply(sizeInterp, P(fx, "sizeFrom", 2f), P(fx, "sizeTo", 0f), rawfin);
            for (var i = 0; i < particles; i++)
            {
                var l = length * fin + baseLength;
                var v = MindustryPainter.Trns(rotation + rand.Range(cone), randLength ? rand.Random(l) : l);
                p.FillCircle(ox + v.X, oy + v.Y, rad);
            }
        }
    }
}
