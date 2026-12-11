using System.IO;
using SharpGen.Runtime;
using VisualControlsBinder.Games;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder;

public partial class MainWindow
{
    internal sealed record ProfileControllerInput(JoystickDevice Device, InputSignal Signal, BindingEdit Edit)
    {
        public GameAction Action => Edit.Action;
        public bool Remove => Edit.RemoveInput is not null;
    }

    private static bool UsesDeviceProfileWriter(GameTarget game) => game.Kind is GameKind.ClassicStarWars or GameKind.Dcs or
        GameKind.CliffsOfDover or GameKind.Elite or GameKind.Il2 or GameKind.Msfs2020 or GameKind.Msfs2024 or GameKind.Squadrons;

    private static InputSignal? ProfileSignal(GremlinOutput output) => output switch
    {
        { Kind: "axis", InputId: >= 1 and <= 8 } => InputSignal.Axis(output.InputId),
        { Kind: "button", InputId: >= 1 and <= 128 } => InputSignal.Button(output.InputId),
        _ => null
    };

    internal IReadOnlyList<ProfileControllerInput> VirtualProfileInputs(GameTarget game, IReadOnlyList<BindingEdit> edits,
        IReadOnlyList<JoystickDevice> visible)
    {
        var reader = _input ??= new DirectInputReader();
        var windows = visible.Where(IsVJoy).Select(device => (Device: device, Instance: RawIdentity(device)))
            .Where(item => item.Instance != Guid.Empty).ToLookup(item => item.Instance, item => item.Device);
        var configured = RewiredVJoyDevices.Read().ToLookup(device => device.Id);
        var changes = new List<ProfileControllerInput>();
        foreach (var edit in edits)
        {
            var output = RequireRoutedOutput(game, edit);
            if (ProfileSignal(output) is not { } signal || edit.Action.IsAxis != (signal.Kind == "axis"))
                throw new InvalidOperationException($"Choose a compatible vJoy input for {edit.Action.Name}.");
            if (configured[output.DeviceId].Take(2).ToArray() is not [var virtualDevice] ||
                windows[virtualDevice.Instance].Take(2).ToArray() is not [var device])
                throw new InvalidOperationException($"Windows could not identify vJoy {output.DeviceId}. Enable it in vJoy Settings before writing the game bindings.");
            if (edit.RemoveInput is null && !(signal.Kind == "axis" ? virtualDevice.Axes.Contains(signal.Index) : signal.Index <= virtualDevice.Buttons))
                throw new InvalidOperationException($"{output} is missing from the enabled vJoy layout.");
            changes.Add(new(device, signal, edit));
        }
        return changes;

        Guid RawIdentity(JoystickDevice device)
        {
            try { return reader.RawInputInstance(device); }
            catch (SharpGenException) { return Guid.Empty; }
        }
    }

    private GremlinOutput RequireRoutedOutput(GameTarget game, BindingEdit edit)
    {
        var output = edit.RoutedOutput ?? throw new InvalidOperationException("Choose a vJoy output for each game binding.");
        if (edit.RemoveInput is null && !ControlRoutes(game, edit.Address).Any(row => row.Target.Output == output))
            throw new InvalidOperationException($"The route for {edit.Action.Name} changed. Reassign the action to its current vJoy output.");
        return output;
    }

    private async Task WriteRoutedGameBindings(GameTarget game)
    {
        string scope = ScopeOf(game);
        var settings = NativeSettings(game);
        var edits = NativeGameEdits(game, settings);
        if (!ShouldSaveNativeGameBindings(game, settings, edits))
        {
            ShowNativeMessage("Assign a game action to a vJoy input before writing bindings.");
            return;
        }
        _exportInProgress = true;
        UpdateNativePlayButton();
        try
        {
            if (IsNativeGameRunning(game.Kind, settings.GameExecutable))
                throw new InvalidOperationException($"Close {game.Name} before writing its active bindings.");
            var export = PrepareRoutedGameExport(game, edits);
            await CommitNativeGameExport(scope, export, edits, settings);
            if (!_closed && SelectedGame == game)
                await LoadGame();
            ShowNativeMessage(export.Writes.Count == 0 ? "The game bindings already match the plan."
                : export.SuccessStatus ?? "Updated the game's vJoy bindings.");
        }
        catch (Exception error) { ShowNativeMessage(error.Message); }
        finally
        {
            _exportInProgress = false;
            UpdateNativePlayButton();
        }
    }

    private RoutedGameExport PrepareDeviceProfileExport(GameTarget game, IReadOnlyList<BindingEdit> edits)
    {
        string folder = GameFolder(game);
        if (game.ClassicEdition is { DosConfig: null } edition && !ClassicStarWarsGame.UsesAllianceHook(edition, folder))
        {
            // These Windows config files contain joystick slots, with no controller identity field.
            var settings = NativeSettings(game);
            var changes = edits.Select(edit =>
            {
                var output = RequireRoutedOutput(game, edit);
                var signal = ProfileSignal(output) ?? throw new InvalidOperationException($"Choose a compatible vJoy input for {edit.Action.Name}.");
                if (edit.RemoveInput is null && (settings.DisabledVirtualDevices.Contains(output.DeviceId) ||
                    settings.VirtualDevices.FirstOrDefault(device => device.Id == output.DeviceId) is { } layout &&
                    !(signal.Kind == "axis" ? layout.Axes.Contains(signal.Index) : signal.Index <= layout.Buttons)))
                    throw new InvalidOperationException($"{output} is unavailable in the plan's vJoy layout.");
                return (Output: output, Signal: signal, Edit: edit);
            }).ToArray();
            if (changes.Where(change => change.Edit.RemoveInput is null).Select(change => change.Output.DeviceId).Distinct().Skip(1).Any())
                throw new InvalidOperationException("This edition's bindings use a single joystick. Route its game assignments to one vJoy device.");
            string path = ClassicStarWarsGame.BindingPath(edition, folder) ??
                throw new InvalidOperationException("Choose the installed game folder.");
            var write = PrepareClassicJoystickSlots(edition, folder, path, changes.Select(change => (change.Signal, change.Edit)).ToArray());
            return DeviceProfileExport([write], () => EnsureNativeGameClosed(edition.Executable + ".exe"));
        }
        var visible = (_input ??= new DirectInputReader()).Enumerate();
        return PrepareDeviceProfileExport(game, VirtualProfileInputs(game, edits, visible), visible);
    }

    internal RoutedGameExport PrepareDeviceProfileExport(GameTarget game, IReadOnlyList<ProfileControllerInput> inputs, IReadOnlyList<JoystickDevice> visible)
    {
        string folder = GameFolder(game);
        switch (game.Kind)
        {
            case GameKind.ClassicStarWars:
                var edition = game.ClassicEdition!;
                string classicPath = ClassicStarWarsGame.BindingPath(edition, folder) ??
                    throw new InvalidOperationException("Choose the installed game folder.");
                bool upgrade = ClassicStarWarsGame.UsesAllianceHook(edition, folder);
                var players = edition.DosConfig is not null || upgrade ? GameVisibleControllers(game, visible) : visible;
                var (write, exe) = PrepareClassicBindings(edition, folder, classicPath, inputs, upgrade, players);
                return DeviceProfileExport([write], () => EnsureNativeGameClosed(exe));

            case GameKind.Dcs:
                var module = _aircraft ?? throw new InvalidOperationException("Choose a DCS aircraft or input module first.");
                var commands = DcsNativeCommands.Read(module);
                var dcsWrites = new List<NativeBindingWrite>();
                foreach (var group in inputs.GroupBy(input => input.Device))
                {
                    var profile = DcsDiffProfile.Open(DcsDeviceProfilePath(module, group.Key));
                    var saved = profile.Bindings;
                    bool changed = false;
                    foreach (var input in group)
                        changed |= ApplyDcsBinding(profile, commands, saved, input.Edit, input.Signal);
                    if (changed)
                        dcsWrites.Add(profile.ToWrite());
                }
                return DeviceProfileExport(dcsWrites, DcsDiffProfile.EnsureDcsClosed);

            case GameKind.Il2:
                return PrepareIl2DeviceProfile(game, inputs, folder);

            case GameKind.CliffsOfDover:
                string cliffsPath = CliffsProfilePath(game);
                string template = File.Exists(cliffsPath) || _plan.SourceProfiles.ContainsKey(game.Id)
                    ? cliffsPath : Path.Combine(folder, "confUser.ini");
                var cliffs = CliffsBindingProfile.Load(template);
                foreach (var group in inputs.GroupBy(input => input.Device))
                {
                    string slot = cliffs.FindDevice(group.Key) ?? throw new InvalidOperationException($"Cliffs of Dover's device ID for {group.Key.Name} is unavailable.");
                    foreach (var input in group)
                    {
                        string key = CliffsBindingProfile.EncodeInput(slot, input.Signal) ??
                            throw new InvalidOperationException($"{input.Signal} cannot be represented in Cliffs of Dover.");
                        cliffs.Apply(input.Action, key, input.Remove);
                    }
                }
                return DeviceProfileExport([cliffs.ToWrite(cliffsPath.Equals(cliffs.Path, StringComparison.OrdinalIgnoreCase) ? null : cliffsPath)],
                    () => CliffsBindingProfile.EnsureGameClosed(folder));

            case GameKind.Elite:
                if (inputs.Select(input => input.Device.Id).Distinct().Skip(1).Any() ||
                    GameVisibleControllers(game, visible).Count(IsVJoy) > 1)
                    throw new InvalidOperationException("Elite Dangerous stores the vJoy product ID. Use one vJoy device for its game assignments.");
                return PrepareEliteDeviceProfile(game, inputs.Select(input => (input.Action, input.Device.Product, input.Signal, input.Remove)).ToArray());

            case GameKind.Squadrons:
                var squadrons = Games.SquadronsProfile.Load(SquadronsProfile(game) ??
                    throw new InvalidOperationException("Save controls in Squadrons to create its settings file."));
                var squadSlots = new HashSet<int>();
                if (inputs.Select(input => input.Device.Id).Distinct().Skip(1).Any())
                    throw new InvalidOperationException("Squadrons identifies these vJoy devices by their shared product name. Use one vJoy for its game assignments.");
                foreach (var group in inputs.GroupBy(input => input.Device))
                {
                    int slot = squadrons.FindDeviceSlot(group.Key.Name) ?? squadrons.RegisterDevice(group.Key.Name);
                    if (!squadSlots.Add(slot))
                        throw new InvalidOperationException("Squadrons uses the same product name for these vJoy devices. Use one vJoy for the game assignments.");
                    foreach (var input in group)
                        squadrons.Apply(input.Action, slot, input.Signal.Token, input.Remove);
                }
                return DeviceProfileExport(squadrons.ToWrite() is { } squadWrite ? [squadWrite] : [], Games.SquadronsProfile.EnsureGameClosed);

            case GameKind.Msfs2020 or GameKind.Msfs2024:
                return PrepareMsfsDeviceProfile(game, inputs, folder);

            default:
                throw new InvalidOperationException($"No device profile writer is configured for {game.Name}.");
        }
    }

    private RoutedGameExport PrepareIl2DeviceProfile(GameTarget game, IReadOnlyList<ProfileControllerInput> inputs, string folder)
    {
        if (Il2NativeRestriction(game) is { } restriction)
            throw new InvalidOperationException(restriction);
        var plane = _il2Aircraft;
        string path = (plane.IsGlobal ? FlightProfilePath(game) : plane.ProfilePath) ??
            throw new InvalidOperationException("Choose an IL-2 action profile first.");
        var slots = Il2JoystickSlots.Load(folder);
        var reserved = Il2Game.LoadBindings(path).Select(binding => Il2JoystickSlots.Decode(binding.Input)?.Slot)
            .OfType<int>().ToHashSet();
        var changes = inputs.Select(input =>
        {
            int slot = input.Remove ? slots.FindSlot(input.Device.Id, input.Device.Name) ?? throw new InvalidOperationException(
                $"IL-2 has no unique slot for {input.Device.Name}.") : slots.Register(input.Device, reserved);
            string token = Il2JoystickSlots.Encode(slot, input.Signal) ?? throw new InvalidOperationException($"{input.Signal} cannot be represented in IL-2.");
            return (Input: input, Token: token, Slot: slot);
        }).ToArray();
        if (changes.GroupBy(change => change.Slot).Any(group => group.Select(change => change.Input.Device.Id).Distinct().Skip(1).Any()))
            throw new InvalidOperationException("Two vJoy devices resolve to the same IL-2 joystick slot. Register those devices in the game's controls.");
        IReadOnlyList<NativeBindingWrite> deviceWrite = slots.ToWrite() is { } roster ? [roster] : [];
        if (plane.IsGlobal)
        {
            RequireIl2GlobalDestination(folder, path);
            // Modern Great Battles builds regenerate current.map from global.actions when they start.
            // It can contain different device numbers from a previous session.
            if (Path.GetFileName(path).Equals("global.actions", StringComparison.OrdinalIgnoreCase))
            {
                var global = new Il2AircraftProfile(path);
                bool globalChanged = false;
                foreach (var change in changes)
                    globalChanged |= global.Apply(change.Input.Action, change.Token, change.Input.Remove);
                return DeviceProfileExport(globalChanged ? [.. deviceWrite, global.ToWrite()] : deviceWrite,
                    () => Il2Profile.EnsureClosed(path));
            }
            var profile = Il2Profile.Load(path);
            foreach (var change in changes)
                profile.Apply(change.Input.Action, change.Token, change.Input.Remove);
            return DeviceProfileExport([.. deviceWrite, .. profile.ToWrites()], () => Il2Profile.EnsureClosed(path));
        }
        var aircraft = new Il2AircraftProfile(path);
        bool changed = false;
        foreach (var change in changes)
            changed |= aircraft.Apply(change.Input.Action, change.Token, change.Input.Remove);
        IReadOnlyList<NativeBindingWrite> writes = changed ? [.. deviceWrite, aircraft.ToWrite()] : deviceWrite;
        return DeviceProfileExport(writes, () =>
        {
            Il2Profile.EnsureClosed(path);
            if (!string.Equals(Il2AircraftCatalog.AssignedProfilePath(folder, plane.Id), path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The aircraft's assigned IL-2 profile changed. Reload the aircraft and try again.");
        });
    }

    private RoutedGameExport PrepareMsfsDeviceProfile(GameTarget game, IReadOnlyList<ProfileControllerInput> inputs, string folder)
    {
        bool is2024 = game.Kind == GameKind.Msfs2024;
        if (inputs.Select(input => input.Device).Distinct().GroupBy(device => (device.Product, device.Name.ToUpperInvariant()))
            .Any(group => group.Skip(1).Any()))
            throw new InvalidOperationException("Flight Simulator identifies these vJoy devices as the same model. Use one vJoy for its game assignments.");
        var writes = new List<NativeBindingWrite>();
        bool? cloud = null;
        string? community = is2024 ? new MsfsCatalogSources(folder, is2024).Community2024Folder() : null;
        string? packageStatus = null;
        var selected = _plan.SourceProfiles.GetValueOrDefault(MsfsBindingProfileKey(game));
        var profiles = new[] { selected }.OfType<string>().Concat(MsfsGame.FindProfiles(folder, is2024)).Distinct(StringComparer.OrdinalIgnoreCase).Select(path =>
        {
            try { return MsfsBindingProfile.Load(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
        }).OfType<MsfsBindingProfile>().ToArray();
        foreach (var group in inputs.GroupBy(input => input.Device))
        {
            var matches = profiles.Where(profile => profile.Matches(group.Key)).ToArray();
            var chosen = matches.FirstOrDefault(candidate => string.Equals(candidate.Path, selected, StringComparison.OrdinalIgnoreCase));
            if (is2024 && IsVJoy(group.Key) && chosen is null &&
                (matches.Length == 0 || community is not null && Msfs2024DevicePackage.Exists(community)))
            {
                if (community is null)
                    throw new InvalidOperationException("Start Flight Simulator 2024 once so VCP can find its Community packages folder.");
                var packageWrites = Msfs2024DevicePackage.Prepare(community, group.Key,
                    group.Where(input => !input.Remove).Select(input => (input.Action, input.Signal)).ToArray());
                if (packageWrites.Count > 0)
                {
                    if (cloud == true)
                        throw new InvalidOperationException("Write Flight Simulator packages and Xbox cloud profiles separately.");
                    cloud = false;
                    writes.AddRange(packageWrites);
                    packageStatus = "Updated the VCP vJoy presets. Start Flight Simulator 2024 to use them.";
                }
                continue;
            }
            var profile = chosen ??
                (matches is [var only] ? only : null) ?? throw new InvalidOperationException(matches.Length == 0
                    ? $"Save a controls preset for {group.Key.Name} in Flight Simulator so VCP can identify the game's device profile."
                    : $"Choose which saved Flight Simulator device preset to update for {group.Key.Name}.");
            if (writes.Any(write => string.Equals(write.Path, profile.Path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Flight Simulator identifies these vJoy devices as the same model. Use one vJoy for its game assignments.");
            bool changed = false;
            foreach (var input in group)
                changed |= profile.Apply(input.Action, input.Signal, input.Remove);
            if (!changed)
                continue;
            if (cloud.HasValue && cloud.Value != profile.IsCloudSave)
                throw new InvalidOperationException("Write local profiles and Xbox cloud profiles separately.");
            cloud = profile.IsCloudSave;
            writes.Add(profile.IsCloudSave ? profile.ToCloudWrite() : profile.ToWrite());
        }
        if (cloud == true && MsfsCloudBindingWrites.TryGetUnavailableReason(is2024) is { } issue)
            throw new InvalidOperationException(issue);
        return DeviceProfileExport(writes, MsfsBindingProfile.EnsureGameClosed) with
        {
            MsfsCloudVersion = cloud == true ? is2024 : null,
            SuccessStatus = packageStatus
        };
    }

    private void StageLegacyProfileBindings(GameTarget game)
    {
        if (!UsesDeviceProfileWriter(game) || !UsesVirtualRoutes(game))
            return;
        string scope = ScopeOf(game);
        var pending = _plan.Edits.Where(edit => edit.Game == scope && !edit.ViaVJoy && !edit.OutputModeExplicit && edit.RemoveInput is null).ToArray();
        foreach (var edit in pending)
        {
            var routes = ControlRoutes(game, edit.Address).Select(route => route.Target.Output).OfType<GremlinOutput>()
                .Where(output => output.Kind == (edit.Action.IsAxis ? "axis" : "button")).Distinct().Take(2).ToArray();
            if (routes is not [var output])
                continue;
            _plan.Edits.Remove(edit);
            _plan.Edits.Add(edit with { ViaVJoy = true, OutputModeExplicit = true, RoutedOutput = output, RoutedProfile = null });
        }
    }

    private static RoutedGameExport DeviceProfileExport(IReadOnlyList<NativeBindingWrite> writes, Action ensureClosed) =>
        new(null, writes.Where(write => write.Original is null || !write.Original.AsSpan().SequenceEqual(write.Content)).ToArray(), ensureClosed,
            "Updated the game's controller settings.");

    private IReadOnlyList<JoystickDevice> GameVisibleControllers(GameTarget game, IReadOnlyList<JoystickDevice> controllers)
    {
        var state = DriverHidHide.Read();
        if (!state.Active || state.Inverse || state.Applications.Any(app =>
            string.Equals(Path.GetFileName(app), Path.GetFileName(NativeGameExecutable(game, NativeSettings(game))), StringComparison.OrdinalIgnoreCase)))
            return controllers;
        var hidden = DriverHidHide.ReadDevices().Where(device => state.HiddenDevices.Contains(device.InstanceId, StringComparer.OrdinalIgnoreCase))
            .Select(device => device.DirectInputId).ToHashSet();
        return controllers.Where(device => !hidden.Contains(device.Id)).ToArray();
    }
}
