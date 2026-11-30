using Content.Server._Horizon.Procedural;
using Content.Server.Administration;
using Content.Shared.Administration;
using Robust.Shared.Console;
using Robust.Shared.Map.Components;
using Robust.Shared.Random;

namespace Content.Server._Horizon.Administration.Commands;

/// <summary>
/// Decays a grid into an abandoned-looking wreck: punches a few random craters/gouges through the
/// hull (space in the core, rusting/damaged floor rings around it), rusts walls and thrusters,
/// breaks station maps/computers, randomly blows solar panels, cuts some cables, and scatters junk.
/// The work itself is done by <see cref="GridDecaySystem"/>, which the derelict station dungeons also use.
/// </summary>
[AdminCommand(AdminFlags.Mapping)]
public sealed class DecayGridCommand : IConsoleCommand
{
    [Dependency] private readonly IEntityManager _entManager = default!;
    [Dependency] private readonly IRobustRandom _sharedRandom = default!;

    public string Command => "decaygrid";
    public string Description => "Turns a grid into an abandoned-looking wreck: craters, rust, broken machines, cut cables, scattered junk.";
    public string Help => $"Usage: {Command} [<gridId>] [intensity] [seed] [epicenters]\n" +
                           "  intensity: multiplier on all chances/counts/radii (default 1.0, e.g. 0.5 = light wear, 2.0 = wrecked)\n" +
                           "  seed: integer seed for reproducible results (default: random)\n" +
                           "  epicenters: number of crater epicenters to punch (default: random 2-4; 0 disables craters entirely)";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length > 4)
        {
            shell.WriteLine(Help);
            return;
        }

        var player = shell.Player;
        EntityUid? gridId;
        var intensity = 1f;
        int? seed = null;
        int? epicenterCount = null;

        if (args.Length == 0)
        {
            if (player?.AttachedEntity is not { Valid: true } playerEntity)
            {
                shell.WriteError("Only a player can run this command without a grid ID.");
                return;
            }

            gridId = _entManager.GetComponent<TransformComponent>(playerEntity).GridUid;
        }
        else
        {
            if (!NetEntity.TryParse(args[0], out var idNet) || !_entManager.TryGetEntity(idNet, out var id))
            {
                shell.WriteError($"{args[0]} is not a valid entity.");
                return;
            }

            gridId = id;
        }

        if (args.Length >= 2)
        {
            if (!float.TryParse(args[1], out intensity) || intensity <= 0f)
            {
                shell.WriteError($"{args[1]} is not a valid intensity (must be a positive number).");
                return;
            }
        }

        if (args.Length >= 3)
        {
            if (!int.TryParse(args[2], out var parsedSeed))
            {
                shell.WriteError($"{args[2]} is not a valid seed (must be an integer).");
                return;
            }

            seed = parsedSeed;
        }

        if (args.Length >= 4)
        {
            if (!int.TryParse(args[3], out var parsedEpicenters) || parsedEpicenters < 0)
            {
                shell.WriteError($"{args[3]} is not a valid epicenter count (must be zero or a positive integer).");
                return;
            }

            epicenterCount = parsedEpicenters;
        }

        if (gridId is not { } grid || !_entManager.TryGetComponent(grid, out MapGridComponent? gridComp))
        {
            shell.WriteError($"No grid exists with id {gridId}");
            return;
        }

        // An explicit seed only drives this run's own rolls, never the server's shared random stream.
        IRobustRandom random = seed is { } s ? new GridDecayRandom(s) : _sharedRandom;
        var options = new GridDecayOptions
        {
            Intensity = intensity,
            Epicenters = epicenterCount,
        };

        var result = _entManager.System<GridDecaySystem>().Decay(grid, gridComp, options, random);

        shell.WriteLine($"Decayed grid {grid}: {result.TilesChanged} tiles, {result.EntitiesReplaced} entities replaced/cut, {result.LightsBroken} light bulbs broken, {result.WindowsCracked} windows cracked, {result.JunkSpawned} junk spawners placed, {result.DecalSpawners} dirt decal spawners placed, {result.OreSpawned} ore rocks placed, {result.TileItemsSpawned} loose floor tiles placed.");
    }
}
