using System.Linq;
using System.Numerics;
using Content.Shared._Horizon.MindustryBridge;
using JetBrains.Annotations;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;

namespace Content.Client._Horizon.MindustryBridge;

/// <summary>
/// The panel of a Mindustry building, opened on its stand-in: what it is and holds, and its setting.
/// </summary>
[UsedImplicitly]
public sealed class MindustryProxyBoundUserInterface : BoundUserInterface
{
    private MindustryProxyWindow? _window;

    public MindustryProxyBoundUserInterface(EntityUid owner, Enum uiKey) : base(owner, uiKey)
    {
    }

    protected override void Open()
    {
        base.Open();
        _window = this.CreateWindow<MindustryProxyWindow>();
        _window.OnConfigure += value => SendMessage(new MindustryProxyConfigureMessage(value));
    }

    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);
        if (state is MindustryProxyUiState s)
            _window?.Update(s, EntMan.System<MindustrySpriteCacheSystem>());
    }
}

/// <summary>
/// Built in code: a header, the building's state, what it holds, and the control for its kind of setting.
/// </summary>
public sealed class MindustryProxyWindow : DefaultWindow
{
    public event Action<string>? OnConfigure;

    private readonly BoxContainer _body;
    private string _shown = "";

    public MindustryProxyWindow()
    {
        Title = Loc.GetString("mindustry-panel-title");
        MinSize = new Vector2(360, 200);
        SetSize = new Vector2(420, 460);
        _body = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Vertical, SeparationOverride = 6 };
        Contents.AddChild(new ScrollContainer { HScrollEnabled = false, VerticalExpand = true, Children = { _body } });
        _body.AddChild(new Label { Text = Loc.GetString("mindustry-panel-waiting") });
    }

    public void Update(MindustryProxyUiState state, MindustrySpriteCacheSystem sprites)
    {
        // Rebuilt only when something shown changed, so a text being typed isn't lost each second.
        var key = $"{state.Waiting}|{state.Gone}|{state.Name}|{state.Health}|{state.Stored}|{state.Power}|{state.ConfigKind}|{state.ConfigValue}|"
                  + string.Join(",", state.Items.Select(i => $"{i.Name}:{i.Amount}:{sprites.IsReady(i.IconKey)}"))
                  + string.Join(",", state.Liquids.Select(i => $"{i.Name}:{i.Amount}"))
                  + string.Join(",", state.Options.Select(o => $"{o.Name}:{sprites.IsReady(o.IconKey)}"));
        if (key == _shown)
            return;
        _shown = key;

        _body.RemoveAllChildren();
        if (state.Waiting || state.Gone)
        {
            _body.AddChild(new Label { Text = Loc.GetString(state.Gone ? "mindustry-panel-gone" : "mindustry-panel-waiting") });
            return;
        }

        Title = state.Name;
        _body.AddChild(new Label { Text = Loc.GetString("mindustry-panel-health", ("health", (int) state.Health), ("max", (int) state.MaxHealth)) });
        if (state.Stored is { } stored && state.Capacity is { } capacity)
            _body.AddChild(new Label { Text = Loc.GetString("mindustry-panel-stored", ("stored", (int) stored), ("capacity", (int) capacity)) });
        else if (state.Power is { } power)
            _body.AddChild(new Label { Text = Loc.GetString("mindustry-panel-power", ("percent", (int) MathF.Round(power * 100f))) });

        if (state.Items.Count > 0 || state.Liquids.Count > 0)
        {
            _body.AddChild(new Label { Text = Loc.GetString("mindustry-panel-holds"), StyleClasses = { "LabelSubText" } });
            var grid = new GridContainer { Columns = 2 };
            foreach (var entry in state.Items.Concat(state.Liquids))
                grid.AddChild(Line(entry, sprites, $"{entry.Label}: {entry.Amount:0.#}"));
            _body.AddChild(grid);
        }

        switch (state.ConfigKind)
        {
            case "item":
            case "liquid":
            case "plan":
                _body.AddChild(new Label { Text = Loc.GetString("mindustry-panel-setting-" + state.ConfigKind), StyleClasses = { "LabelSubText" } });
                var choices = new GridContainer { Columns = 6 };
                foreach (var option in state.Options)
                {
                    var button = new Button { ToolTip = option.Label, ToggleMode = true, Pressed = option.Name == state.ConfigValue, MinSize = new Vector2(48, 48) };
                    if (sprites.TryGetTexture(option.IconKey, option.IconFile, out var texture))
                        button.AddChild(new TextureRect { Texture = texture, Stretch = TextureRect.StretchMode.KeepAspectCentered, TextureScale = new Vector2(1.5f, 1.5f) });
                    else
                        button.Text = option.Label.Length > 6 ? option.Label[..6] : option.Label;
                    var name = option.Name;
                    button.OnPressed += _ => OnConfigure?.Invoke(name);
                    choices.AddChild(button);
                }
                _body.AddChild(choices);
                if (state.ConfigKind != "plan")
                {
                    var clear = new Button { Text = Loc.GetString("mindustry-panel-clear") };
                    clear.OnPressed += _ => OnConfigure?.Invoke("");
                    _body.AddChild(clear);
                }
                break;
            case "toggle":
                var on = state.ConfigValue == "true";
                var toggle = new Button { Text = Loc.GetString(on ? "mindustry-panel-turn-off" : "mindustry-panel-turn-on") };
                toggle.OnPressed += _ => OnConfigure?.Invoke(on ? "false" : "true");
                _body.AddChild(toggle);
                break;
            case "text":
                var edit = new LineEdit { Text = state.ConfigValue, HorizontalExpand = true };
                var write = new Button { Text = Loc.GetString("mindustry-panel-write") };
                write.OnPressed += _ => OnConfigure?.Invoke(edit.Text);
                _body.AddChild(new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Horizontal, Children = { edit, write } });
                break;
        }
    }

    private static Control Line(MindustryUiEntry entry, MindustrySpriteCacheSystem sprites, string text)
    {
        var line = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Horizontal, SeparationOverride = 4 };
        if (sprites.TryGetTexture(entry.IconKey, entry.IconFile, out var texture))
            line.AddChild(new TextureRect { Texture = texture, Stretch = TextureRect.StretchMode.KeepAspectCentered, MinSize = new Vector2(24, 24) });
        line.AddChild(new Label { Text = text });
        return line;
    }
}
