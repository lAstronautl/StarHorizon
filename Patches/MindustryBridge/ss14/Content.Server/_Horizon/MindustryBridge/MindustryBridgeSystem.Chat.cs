using System.Text.Json.Nodes;
using Content.Server._Horizon.MindustryBridge.Components;
using Content.Server.Radio;
using Content.Server.Radio.EntitySystems;
using Content.Shared.Chat;
using Robust.Shared.Map;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// One chat for both games: the Mindustry radio channel (<c>MindustryChat</c>; its key, made from a steel sheet and a
/// cable, goes into any headset). What is said on it goes to Mindustry's chat (<c>chat {name, text}</c>,
/// SS14 → Mindustry), and what Mindustry players write is heard on it under their names (<c>chat {name, text}</c>,
/// Mindustry → SS14), over the bridge's own radio (<c>MindustryRadioRelay</c>).
/// Handheld radios can't carry it: StarHorizon's radio checks a listener's frequency only on radio microphones, so a
/// handheld radio off the default frequency hears nobody.
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly RadioSystem _radio = default!;

    public const string ChatChannel = "MindustryChat";
    private const int MaxChatName = 32, MaxChatText = 300;

    private EntityUid? _radioRelay;

    private void InitializeChat()
    {
        SubscribeLocalEvent<MindustryRadioRelayComponent, RadioReceiveEvent>(OnRelayHeard);
    }

    /// <summary>
    /// The bridge's radio, made when first needed.
    /// </summary>
    public EntityUid RadioRelay
    {
        get
        {
            if (_radioRelay is { } relay && !TerminatingOrDeleted(relay))
                return relay;
            _radioRelay = Spawn("MindustryRadioRelay", MapCoordinates.Nullspace);
            return _radioRelay.Value;
        }
    }

    private void OnRelayHeard(EntityUid uid, MindustryRadioRelayComponent comp, ref RadioReceiveEvent args)
    {
        // Its own words, other channels, or nobody to tell.
        if (args.MessageSource == uid || args.RadioSource == uid || args.Channel.ID != ChatChannel || !Connected || _conn == null)
            return;

        var nameEv = new TransformSpeakerNameEvent(args.MessageSource, Name(args.MessageSource));
        RaiseLocalEvent(args.MessageSource, nameEv);
        _conn.Send(new JsonObject
        {
            ["type"] = "chat",
            ["name"] = Truncate(nameEv.VoiceName, MaxChatName),
            ["text"] = Truncate(args.Message, MaxChatText),
        });
    }

    /// <summary>
    /// A Mindustry player wrote in its chat: it comes out of the radios on the Mindustry frequency.
    /// </summary>
    private void HandleChat(JsonObject message)
    {
        if ((string?) message["name"] is not { } name || (string?) message["text"] is not { } text)
            return;
        name = Truncate(name.Trim(), MaxChatName);
        text = Truncate(text.Trim(), MaxChatText);
        if (name.Length == 0 || text.Length == 0)
            return;

        var relay = RadioRelay;
        _meta.SetEntityName(relay, Loc.GetString("mindustry-chat-name", ("name", name)));
        _radio.SendRadioMessage(relay, text, ChatChannel, relay);
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];
}
