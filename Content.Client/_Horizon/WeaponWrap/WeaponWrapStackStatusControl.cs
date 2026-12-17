using Content.Client.Message;
using Content.Client.Stylesheets;
using Content.Shared._Horizon.WeaponWrap;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Timing;

namespace Content.Client._Horizon.WeaponWrap;

/// <summary>
/// Число рулонов в стопке под рукой, как у обычных стаков.
/// </summary>
public sealed class WeaponWrapStackStatusControl : Control
{
    private readonly WeaponWrapItemComponent _parent;
    private readonly RichTextLabel _label;
    private int _shown = -1;

    public WeaponWrapStackStatusControl(WeaponWrapItemComponent parent)
    {
        _parent = parent;
        _label = new RichTextLabel { StyleClasses = { StyleNano.StyleClassItemStatus } };
        AddChild(_label);
        Refresh();
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        Refresh();
    }

    private void Refresh()
    {
        if (_shown == _parent.Count)
            return;

        _shown = _parent.Count;
        _label.SetMarkup(Loc.GetString("weapon-wrap-stack-status", ("count", _shown)));
    }
}
