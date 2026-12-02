using System.Text.Json.Nodes;
using Content.Server._Horizon.MindustryBridge.Components;
using Content.Server.Chat.Systems;
using Content.Shared.Examine;
using Robust.Shared.Player;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// Mindustry's enemy waves told on the planet. Mindustry says each second which wave is next, how long until it and
/// how many enemies are about (<c>planet-wave {wave, countdown, enemies[, started]}</c>, <c>started</c> the wave that
/// has just come). The planet hears it as announcements: a minute before, ten seconds before, when it comes and when
/// it is beaten. The bridge's machines show the countdown when examined.
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly ChatSystem _chat = default!;

    private static readonly int[] WaveWarnings = { 60, 10 };

    private int _nextWave;
    private float _waveCountdown = -1f;
    private int _waveEnemies;
    private int _waveFought;

    private void InitializeWaves()
    {
        SubscribeLocalEvent<MindustryPowerLinkComponent, ExaminedEvent>((_, _, args) => OnLinkExamined(args));
        SubscribeLocalEvent<MindustryLiquidLinkComponent, ExaminedEvent>((_, _, args) => OnLinkExamined(args));
        SubscribeLocalEvent<MindustryGasLinkComponent, ExaminedEvent>((_, _, args) => OnLinkExamined(args));
    }

    /// <summary>
    /// The next wave and how long until it, as Mindustry last said; null if it hasn't.
    /// </summary>
    public (int Wave, float Countdown, int Enemies)? NextWave =>
        Connected && _nextWave > 0 && _waveCountdown >= 0f ? (_nextWave, _waveCountdown, _waveEnemies) : null;

    private void HandlePlanetWave(JsonObject message)
    {
        if ((int?) message["wave"] is not { } wave || (float?) message["countdown"] is not { } countdown
            || !float.IsFinite(countdown) || wave < 0 || wave > 1_000_000)
            return;
        var enemies = (int?) message["enemies"] ?? 0;

        if ((int?) message["started"] is { } started && started > 0)
        {
            _waveFought = started;
            AnnounceWave(Loc.GetString("mindustry-wave-started", ("wave", started), ("enemies", enemies)));
        }
        else if (wave == _nextWave && _waveCountdown >= 0f)
        {
            foreach (var warning in WaveWarnings)
            {
                if (_waveCountdown > warning && countdown <= warning)
                    AnnounceWave(Loc.GetString("mindustry-wave-soon", ("wave", wave), ("seconds", warning)));
            }
        }

        // Every enemy of the last wave down.
        if (_waveFought > 0 && _waveEnemies > 0 && enemies == 0 && message["started"] == null)
        {
            AnnounceWave(Loc.GetString("mindustry-wave-beaten", ("wave", _waveFought)));
            _waveFought = 0;
        }

        _nextWave = wave;
        _waveCountdown = countdown;
        _waveEnemies = enemies;
    }

    private readonly List<string> _waveAnnouncements = new();

    /// <summary>
    /// The last wave announcements made, newest last.
    /// </summary>
    public IReadOnlyList<string> WaveAnnouncements => _waveAnnouncements;

    private void AnnounceWave(string text)
    {
        if (PlanetLink is not { } link)
            return;
        _waveAnnouncements.Add(text);
        if (_waveAnnouncements.Count > 20)
            _waveAnnouncements.RemoveAt(0);
        _chat.DispatchFilteredAnnouncement(Filter.BroadcastMap(Transform(link.Map).MapID), text,
            sender: Loc.GetString("mindustry-wave-sender"), colorOverride: Color.Orange);
    }

    private void PushWaveLine(ExaminedEvent args)
    {
        if (NextWave is { } next)
            args.PushMarkup(Loc.GetString("mindustry-bridge-wave", ("wave", next.Wave), ("seconds", (int) MathF.Ceiling(next.Countdown)),
                ("enemies", next.Enemies)));
    }

    private void OnLinkExamined(ExaminedEvent args)
    {
        if (!args.IsInDetailsRange)
            return;
        using (args.PushGroup(nameof(MindustryPowerLinkComponent)))
        {
            PushConnectionLine(args);
        }
    }
}
