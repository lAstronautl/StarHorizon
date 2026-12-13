using Content.Server.Administration;
using Content.Server.EUI;
using Content.Shared.Administration;
using Robust.Shared.Console;

namespace Content.Server._Horizon.DungeonEditor;

/// <summary>
/// Opens the dungeon editor window (also on the Adminbus tab of the admin menu).
/// </summary>
[AdminCommand(AdminFlags.Mapping)]
public sealed class DungeonEditorCommand : LocalizedCommands
{
    [Dependency] private readonly EuiManager _eui = default!;

    public override string Command => "dungeoneditor";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (shell.Player is not { } player)
        {
            shell.WriteError(Loc.GetString("shell-cannot-run-command-from-server"));
            return;
        }

        _eui.OpenEui(new DungeonEditorEui(), player);
    }
}
