using System.IO;
using System.Windows;
using VisualControlsBinder.Games;
using VisualControlsBinder.Hardware;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private bool _exportInProgress;

    private async void WriteDirectBindings(object sender, RoutedEventArgs e)
    {
        if (_exportInProgress || _startingNative || SelectedGame is not { } game ||
            OutputFor(game) != OutputMode.DirectToGame)
            return;
        if (game.IsKerbal && !IsLearnedBindingTarget(game))
        {
            Notify("Use Game Files to choose the Kerbal Space Program settings.cfg before writing bindings.");
            return;
        }
        if (IsLearnedBindingTarget(game) && !CanWriteConfigNodeBindings(game, NativeSettings(game)))
        {
            await LearnCustomGameBindings(this, game);
            return;
        }
        var plan = _plan;
        var scope = ScopeOf(game);
        WriteBindingsButton.IsEnabled = false;
        await RefreshControllerInputsBeforeUse();
        WriteBindingsButton.IsEnabled = true;
        if (_closed || !ReferenceEquals(plan, _plan) || SelectedGame is not { } selected || ScopeOf(selected) != scope ||
            _exportInProgress || _startingNative || OutputFor(game) != OutputMode.DirectToGame)
            return;
        StopLearning();
        var edits = _plan.Edits.Where(edit => edit.Game == scope && EditForOutput(game, edit))
            .OrderBy(edit => edit.RemoveInput is null).ToArray();
        if (edits.Length == 0 && WarThunderAxisEdits(game, viaVJoy: false).Length == 0)
        {
            Notify("Assign or unassign an action before writing bindings.");
            return;
        }

        _exportInProgress = true;
        WriteBindingsButton.IsEnabled = false;
        try
        {
            if (Il2NativeRestriction(game) is { } restriction)
                throw new InvalidOperationException(restriction);
            RequireLivePlanDevices(edits, game);
            var changed = game.Kind switch
            {
                GameKind.StarCitizen => ExportStarCitizen(game, edits),
                GameKind.Swg => ExportSwgNative(game, edits),
                GameKind.Msfs2020 or GameKind.Msfs2024 => await ExportMsfs(game, edits),
                _ when IsLearnedBindingTarget(game) => await ExportLearnedGameBindings(game, routed: false, edits),
                GameKind.CustomVJoy => await ExportRewiredPhysical(game, edits),
                _ => ExportFlightProfile(game, edits)
            };
            if (changed is null)
                return;
            if (!IsLearnedBindingTarget(game))
                plan.Edits.RemoveAll(edit => edits.Contains(edit));
            if (ReferenceEquals(plan, _plan) && SelectedGame?.Id == game.Id)
                await LoadGame();
            Notify(changed);
        }
        catch (Exception error) { Notify(error.Message); }
        finally
        {
            _exportInProgress = false;
            WriteBindingsButton.IsEnabled = true;
            UpdateNativePlayButton();
        }
    }

    private void RequireLivePlanDevices(IReadOnlyList<BindingEdit> edits, GameTarget game, bool throughVJoy = false)
    {
        if (edits.Count == 0)
            return;
        RefreshConnectedDevices();
        var devices = edits.Select(edit => edit.Address.Device).Distinct(StringComparer.Ordinal)
            .Select(GetLayout).Select(layout => (Layout: layout, Controller: ConnectedDevice(layout))).ToArray();
        var offline = devices.Where(item => item.Controller is null).Select(item => item.Layout.Name).ToArray();
        if (offline.Length > 0)
        {
            RenderDeviceList();
            throw new InvalidOperationException($"Offline planning · {string.Join(", ", offline)}. Use Connect on the device card before writing game bindings.");
        }
        if (!throughVJoy && game.Kind is GameKind.StarCitizen or GameKind.WarThunder or GameKind.Elite)
        {
            var ambiguous = devices.FirstOrDefault(item =>
                _connected.Count(controller => controller.Product == item.Controller?.Product) > 1);
            if (ambiguous.Layout is { } layout)
                throw new InvalidOperationException($"{game.Name}'s profile identifies {layout.Name} by product ID. Two connected controllers share that ID. Choose vJoy output to route them separately.");
        }
    }

    private string ExportStarCitizen(GameTarget game, IReadOnlyList<BindingEdit> edits)
    {
        var path = StarProfilePath(game);
        string install = GameFolder(game);
        if (string.IsNullOrEmpty(path))
            throw new InvalidOperationException("Choose the Star Citizen install folder in Game Files.");
        var profile = StarCitizenGame.OpenForWrite(install, path);
        var used = new Dictionary<int, string>();
        foreach (var edit in edits)
        {
            var device = GetLayout(edit.Address.Device);
            if (edit.RemoveInput is { } removal)
                profile.RemoveActivationForDevice(edit.Action.Map, edit.Action.Id, removal, ProductGuid(device), edit.NativeActivation);
            else
            {
                var (input, _) = GetStarInput(profile, device, edit.Address, used);
                profile.ApplyActivation(edit.Action.Map, edit.Action.Id, input, edit.Activation);
            }
        }
        RequireLivePlanDevices(edits, game);
        if (profile.ToWrite() is { } write)
            NativeBindingWrites.Commit([write], () => EnsureNativeGameClosed(NativeGameExecutable(game, NativeSettings(game)) ?? "StarCitizen.exe"),
                createBackups: profile.IsActiveProfile);
        return profile.IsActiveProfile ? "Updated the active Star Citizen controls." : $"Updated {Path.GetFileName(profile.SourcePath)}.";
    }

    private string ExportSwgNative(GameTarget game, IReadOnlyList<BindingEdit> edits)
    {
        var catalog = _profiles.SwgCatalog;
        if (catalog is not { SourceFiles.Count: > 0 })
            throw new InvalidOperationException("Choose a saved SWG character keymap in Game Files.");
        if (edits.Select(edit => edit.Address.Device).Distinct().Take(2).Count() > 1)
            throw new InvalidOperationException("SWG's native keymap targets one joystick. Choose vJoy output to combine multiple controllers.");
        if (_plan.NativeJoysticks.GetValueOrDefault(game.Id) != edits[0].Address.Device)
            throw new InvalidOperationException("Choose Use this device for the joystick selected in the SWG launcher before applying the bindings.");
        var profile = SwgNativeProfile.Load(catalog.SourceFiles);
        var targets = new HashSet<(string Map, string Kind, int Index)>();
        foreach (var edit in edits)
        {
            var device = GetLayout(edit.Address.Device);
            var signal = edit.RemoveInput is { } input && InputSignal.Parse(input) is { } saved
                ? saved : RequireInput(device, edit.Address).Signal;
            if (edit.RemoveInput is null && !targets.Add((edit.Action.Map, signal.Kind, signal.Index)))
                throw new InvalidOperationException($"{signal} has competing assignments in the same SWG context. Keep one of them in the plan.");
            profile.Apply(edit.Action, signal.Kind, signal.Index, edit.RemoveInput is not null);
        }
        RequireLivePlanDevices(edits, game);
        profile.SaveChanges();
        return $"Updated the selected {game.Name} character keymap.";
    }

    private (string Input, bool Reference) GetStarInput(StarCitizenProfile profile, HardwareDefinition device,
        ControlAddress address, Dictionary<int, string> used)
    {
        var (signal, reference) = RequireInput(device, address);
        var product = ProductGuid(device) ??
            throw new InvalidOperationException($"{device.Name}: pair this layout with a Windows controller first.");
        int? slot = FindSlot(profile, device);
        if (slot is null)
        {
            var productMatches = profile.Devices.Where(item => item.ProductGuid == product).ToArray();
            if (productMatches.Length > 1)
                throw new InvalidOperationException($"{device.Name}: multiple source profile slots match this device.");
            int free = profile.FreeJoystickSlot();
            if (free == 0)
                throw new InvalidOperationException("There are no free joystick slots in this profile.");
            var connected = ConnectedDevice(device);
            string productName = $"{connected?.Name ?? device.Name}  {{{product.ToString().ToUpperInvariant()}}}";
            profile.RegisterDevice(free, productName);
            slot = free;
        }
        if (used.TryGetValue(slot.Value, out var previous) && previous != device.Id)
            throw new InvalidOperationException($"Two layouts target joystick slot {slot}. Pair the distinct devices before exporting.");
        used[slot.Value] = device.Id;
        return (StarInput(slot.Value, signal), reference);
    }

    private (InputSignal Signal, bool Reference) RequireInput(HardwareDefinition device, ControlAddress address)
    {
        var learned = _plan.GetSignal(PhysicalAddress(address, device));
        if (learned is not null)
            return (learned, false);
        if (ReferenceSignal(address, device) is { } signal)
            return (signal, true);
        throw new InvalidOperationException($"{PhysicalLabel(device, address)}: learn the input or set it manually before writing bindings.");
    }

    private static string PhysicalLabel(HardwareDefinition device, ControlAddress address) =>
        $"{device.Name} / {device.Controls.FirstOrDefault(control => control.Id == address.Control)?.Name ?? address.Control} / {address.Layer}";
}
