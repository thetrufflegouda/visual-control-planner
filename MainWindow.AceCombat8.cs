using System.IO;
using Microsoft.Win32;
using VisualControlsBinder.Games;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private const string AceCombat8SingleFile = "ACE COMBAT 8 keeps all flight stick bindings in one FlightStick.ini.";
    private const string AceCombat8Filter = "ACE COMBAT 8 flight stick settings (FlightStick.ini)|FlightStick.ini|INI files (*.ini)|*.ini";

    private string AceCombat8ProfilePath(GameTarget game) =>
        _plan.SourceProfiles.GetValueOrDefault(game.Id) ?? AceCombat8Game.DefaultProfilePath;

    private IEnumerable<GameBinding> AceCombat8Bindings(AceCombat8Profile profile, JoystickDevice device, InputSignal signal) =>
        profile.Bindings(device).Where(binding => binding.Input == signal.Token);

    private string? ExportAceCombat8(GameTarget game, IReadOnlyList<BindingEdit> edits)
    {
        string target = AceCombat8ProfilePath(game);
        if (!File.Exists(target))
            throw new InvalidOperationException("Start ACE COMBAT 8 once with your controllers connected so it creates FlightStick.ini.");
        var profile = AceCombat8Profile.Load(target);
        var devices = new Dictionary<string, Guid>();
        var sections = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in edits.GroupBy(edit => edit.Address.Device))
        {
            var hardware = GetLayout(group.Key);
            var device = ConnectedDevice(hardware) ?? throw new InvalidOperationException($"Connect {hardware.Name} first.");
            var section = profile.FindSection(device) ?? throw new InvalidOperationException(
                $"FlightStick.ini has no section for {device.Name}. Start ACE COMBAT 8 once with it connected, then close the game and write again.");
            if (!sections.Add(section.Name))
                throw new InvalidOperationException($"Two controllers use the same ACE COMBAT 8 section, [{section.Name.Trim()}].");
            devices.Add(group.Key, device.Id);
            foreach (var edit in group)
            {
                var signal = edit.RemoveInput is { } token
                    ? InputSignal.Parse(token) ?? throw new InvalidDataException("The ACE COMBAT 8 binding to remove has an invalid input.")
                    : RequireInput(hardware, edit.Address).Signal;
                profile.Apply(section, edit.Action, signal, edit.RemoveInput is not null);
            }
            profile.ClearUnusedThrottle(section);
        }
        RequireLivePlanDevices(edits, game);
        if (devices.Any(entry => ConnectedDevice(GetLayout(entry.Key))?.Id != entry.Value))
            throw new InvalidOperationException("A controller changed. Write the ACE COMBAT 8 bindings again.");
        AceCombat8Game.Commit(profile.ToWrite());
        _plan.SourceProfiles[game.Id] = target;
        return $"Saved {Path.GetFileName(target)}. It stays read-only so ACE COMBAT 8 keeps these bindings.";
    }

    private async Task ChooseAceCombat8Profile(GameTarget game)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open ACE COMBAT 8's FlightStick.ini",
            Filter = AceCombat8Filter,
            InitialDirectory = NativeProfileDirectory(game, AceCombat8ProfilePath(game))
        };
        if (dialog.ShowDialog(this) != true)
            return;
        _plan.SourceProfiles[game.Id] = dialog.FileName;
        await LoadGame();
    }
}
