using System.IO;
using VisualControlsBinder.Games;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private static GameProfiles ReadClassicStarWarsProfiles(GameProfiles profiles, ClassicStarWarsEdition edition,
        string folder, string? path, IReadOnlyList<GameAction> actions)
    {
        if (path is null)
            return profiles;
        if (ClassicStarWarsGame.UsesAllianceHook(edition, folder))
            return profiles with { AllianceUpgrade = ClassicAllianceBindings.Load(path) };
        if (edition.DosConfig is not null)
            return profiles with { ClassicStarWarsBindings = ClassicDosBoxBindings.Load(path).Bindings(actions) };
        if (!File.Exists(path))
            return profiles;
        return profiles with
        {
            ClassicStarWarsBindings = edition.BinaryConfig is { } layout ?
                ClassicBinaryJoystickBindings.Load(path, layout).Bindings(actions) :
                ClassicWindowsBindings.Load(path).Bindings(actions)
        };
    }

    private string ExportClassicStarWars(GameTarget game, IReadOnlyList<BindingEdit> edits)
    {
        var edition = game.ClassicEdition ?? throw new InvalidOperationException("Choose the installed game edition.");
        string folder = GameFolder(game);
        var path = ClassicStarWarsGame.BindingPath(edition, folder) ??
            throw new InvalidOperationException("Choose the Steam game installation in Game Files.");
        bool upgrade = ClassicStarWarsGame.UsesAllianceHook(edition, folder);
        var slots = edits.Select(edit => edit.Address.Device).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (!upgrade && slots.Length != 1)
            throw new InvalidOperationException("This game config represents one joystick. Use one controller for this edition.");
        if (!upgrade && _plan.NativeJoysticks.GetValueOrDefault(game.Id) != slots[0])
            throw new InvalidOperationException("Choose Use this device on the controller the game uses.");

        var changes = edits.Select(edit =>
        {
            if (edit.Address.Layer == GremlinShiftLayer)
                throw new InvalidOperationException("The game file has no software shift layer. Choose vJoy to use a shift.");
            var layout = GetLayout(edit.Address.Device);
            var signal = edit.RemoveInput is { } removed ? InputSignal.Parse(removed) :
                KnownSignal(edit.Address, layout);
            if (signal is null)
                throw new InvalidOperationException("Learn each controller input before writing its binding.");
            return new ProfileControllerInput(ConnectedDevice(layout) ?? throw new InvalidOperationException($"Connect {layout.Name} first."), signal, edit);
        }).ToArray();
        var (write, executable) = PrepareClassicBindings(edition, folder, path, changes, upgrade, gameVisible: null);
        NativeBindingWrites.Commit([write], () => EnsureNativeGameClosed(executable));
        return $"Updated {Path.GetFileName(path)} for {edition.Name}.";
    }

    private (NativeBindingWrite Write, string Executable) PrepareClassicBindings(ClassicStarWarsEdition edition, string folder,
        string path, IReadOnlyList<ProfileControllerInput> inputs, bool upgrade, IReadOnlyList<JoystickDevice>? gameVisible)
    {
        if (!upgrade && inputs.Select(change => change.Device.Id).Distinct().Skip(1).Any())
            throw new InvalidOperationException("This edition's bindings use a single joystick. Route its game assignments to one vJoy device.");
        if (!upgrade && edition.DosConfig is null)
            return (PrepareClassicJoystickSlots(edition, folder, path, inputs.Select(input => (input.Signal, input.Edit)).ToArray()),
                edition.Executable + ".exe");

        var applicable = ClassicBindingActions(edition, folder, inputs.Select(input => input.Action));
        var assignments = inputs.Where(change => !change.Remove).ToArray();
        if (assignments.Select(change => (change.Device.Id, change.Signal.Token)).Distinct().Count() != assignments.Length ||
            assignments.Where(change => change.Action.IsAxis).GroupBy(change => change.Action.Id).Any(group => group.Skip(1).Any()))
            throw new InvalidOperationException("The game file accepts one assignment for each controller input and each flight axis.");

        if (upgrade)
        {
            var config = ClassicAllianceBindings.Load(path);
            var visible = gameVisible ?? (_input ??= new DirectInputReader()).Enumerate();
            foreach (var change in inputs)
            {
                uint hardware = BitConverter.ToUInt32(change.Device.Product.ToByteArray());
                int vendor = (int)(hardware & 0xffff), product = (int)(hardware >> 16);
                if (visible.Count(item => item.Matches(vendor, product)) != 1)
                    throw new InvalidOperationException($"XWA Upgrade identifies {change.Device.Name} by product ID. Expose one controller with that product ID to the game.");
                config.Apply(ClassicAllianceBindings.ControllerId(vendor, product), change.Signal, applicable[change.Action.Id], change.Remove,
                    visible.Count == 1);
            }
            return (config.Write(), "xwingalliance.exe");
        }
        var players = gameVisible ?? _connected;
        if (players.Count != 1 || inputs.Any(change => change.Device.Id != players[0].Id))
            throw new InvalidOperationException("DOSBox numbers joysticks by connection order. Use HidHide or disconnect the other controllers so DOSBox sees only the joystick used by this plan.");
        var mapper = ClassicDosBoxBindings.Load(path);
        foreach (var change in inputs)
            mapper.Apply(change.Signal, applicable[change.Action.Id], change.Remove);
        return (mapper.Write(), "DOSBox.exe");
    }

    private static NativeBindingWrite PrepareClassicJoystickSlots(ClassicStarWarsEdition edition, string folder,
        string path, IReadOnlyList<(InputSignal Signal, BindingEdit Edit)> inputs)
    {
        var applicable = ClassicBindingActions(edition, folder, inputs.Select(input => input.Edit.Action));
        var assignments = inputs.Where(change => change.Edit.RemoveInput is null).ToArray();
        if (assignments.Select(change => change.Signal.Token).Distinct().Count() != assignments.Length)
            throw new InvalidOperationException("The game file accepts one assignment for each controller input.");
        if (edition.BinaryConfig is { } layout)
        {
            var config = ClassicBinaryJoystickBindings.Load(path, layout);
            foreach (var change in inputs)
                config.Apply(change.Signal, applicable[change.Edit.Action.Id], change.Edit.RemoveInput is not null);
            return config.Write();
        }
        var settings = ClassicWindowsBindings.Load(path);
        foreach (var change in inputs)
            settings.Apply(change.Signal, applicable[change.Edit.Action.Id], change.Edit.RemoveInput is not null);
        return settings.Write();
    }

    private static Dictionary<string, GameAction> ClassicBindingActions(ClassicStarWarsEdition edition, string folder, IEnumerable<GameAction> actions)
    {
        var applicable = ClassicStarWarsGame.ReadActions(edition, folder).ToDictionary(action => action.Id, StringComparer.Ordinal);
        if (actions.Any(action => !applicable.TryGetValue(action.Id, out var found) || !SameAction(found, action)))
            throw new InvalidOperationException("Choose an action from this edition's game action list.");
        return applicable;
    }
}
