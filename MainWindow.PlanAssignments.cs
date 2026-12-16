using VisualControlsBinder.Games;
using VisualControlsBinder.Hardware;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private sealed record DirectRow(GameAction Action, GameBinding Binding);
    private sealed record DirectInputState(string Token, Guid? Instance, DirectRow[] Rows);
    private Dictionary<ControlAddress, DirectInputState> _lastDirectBindings = [];

    // The journal identifies assignments owned by the plan. File reads can supply
    // the native removal token but must never add assignments on open.
    private Dictionary<GremlinOutput, RoutedBindingRead> PlannedOutputBindings(GameTarget game)
    {
        if (!SupportsRoutedGameBindings(game))
            return [];
        var pending = _plan.Edits.Where(e => e.Game == ScopeOf(game) && e.ViaVJoy).ToArray();
        return NativeSettings(game).GameBindings.Where(edit => edit.RemoveInput == null && edit.RoutedOutput != null &&
                !pending.Any(e => e.RoutedOutput == edit.RoutedOutput && SameAction(edit.Action, e.Action) &&
                    EditActivation(game, edit) == EditActivation(game, e)))
            .GroupBy(e => e.RoutedOutput!).ToDictionary(group => group.Key, group =>
                new RoutedBindingRead(group.Select(edit =>
                {
                    var actual = _lastGameBindings.GetValueOrDefault(group.Key)?.Bindings.FirstOrDefault(row =>
                        row.Map == edit.Action.Map && row.Action == edit.Action.Id && row.Activation == EditActivation(game, edit));
                    return actual ?? new GameBinding(edit.Action.Map, edit.Action.Id, ProfileSignal(group.Key)?.Token ?? "")
                        { Activation = EditActivation(game, edit), NativeActivation = edit.NativeActivation };
                }).Distinct().ToArray()));
    }

    private readonly Dictionary<Guid, IReadOnlyList<DcsSavedBinding>> _readDcsDefaults = [];

    private DcsSourceCommands? _watchedDcsSource;

    // DCS omits unchanged defaults on save. Compare effective bindings on both
    // sides of a save so an omitted default is not mistaken for an unbind.
    private IReadOnlyList<DcsSavedBinding> EffectiveDcsBindings(DcsModule module, JoystickDevice device,
        IReadOnlyList<DcsSavedBinding> saved)
    {
        if (!_readDcsDefaults.TryGetValue(device.Id, out var defaults))
        {
            _watchedDcsSource ??= new DcsSourceCommands(module.InstallDirectory);
            defaults = _readDcsDefaults[device.Id] = DcsDefaults(module, device, _watchedDcsSource);
        }
        return WithDcsDefaults(saved, defaults);
    }

    internal static IReadOnlyList<DcsSavedBinding> WithDcsDefaults(IReadOnlyList<DcsSavedBinding> saved,
        IReadOnlyList<DcsSavedBinding> defaults)
    {
        var touched = saved.Where(b => b.Reformers.Count == 0).Select(b => b.Key).ToHashSet();
        return [.. saved, .. defaults.Where(b => !touched.Contains(b.Key)).Select(b => b with { Change = "added" })];
    }

    private Dictionary<ControlAddress, DirectInputState> DirectSnapshot(GameTarget game)
    {
        var snapshot = new Dictionary<ControlAddress, DirectInputState>();
        var catalog = _actions.ToLookup(action => (action.Map, action.Id));
        foreach (var hardware in PlannedLayouts())
        {
            var instance = _plan.Devices.FirstOrDefault(d => d.Id == hardware.Id)?.InstanceId;
            ILookup<string?, NativeDiagramBinding>? dcs = null;
            if (game.Kind == GameKind.Dcs)
            {
                if (_aircraft is not { } module || DcsProfileFor(module, hardware) is not { Error: null } profile)
                    continue;
                if (!profile.Selected && ConnectedDevice(hardware) is { } paired)
                    profile = profile with { Bindings = EffectiveDcsBindings(module, paired, profile.Bindings) };
                if (profile.Path == null && profile.Bindings.Count == 0)
                    continue;
                dcs = DcsSavedRows(module, hardware, profile).ToLookup(row => row.Token);
            }
            else if (!CanReadDirectDevice(game, hardware))
                continue;

            var controls = HardwareLayers(hardware).SelectMany(layer => hardware.Controls.Select(control =>
                new ControlAddress(hardware.Id, control.Id, layer))).Where(address => !_plan.IsHardwareShift(address))
                .Select(address => (Address: address, Signal: KnownSignal(address, hardware)))
                .Where(pair => pair.Signal is { IsButtonOffPosition: false }).GroupBy(pair => pair.Signal!);
            foreach (var group in controls)
            {
                var signal = group.Key;
                var learned = group.Where(pair => _plan.GetSignal(pair.Address) != null).ToArray();
                var matched = learned.Length == 0 ? group.ToArray() : learned;
                if (matched.Select(pair => pair.Address.Control).Distinct().Count() != 1)
                    continue;
                if (_profiles.LearnedPhysical is { } physical && (instance is not { } id ||
                    !physical.TryGetValue(new(id, 0, signal.Kind, signal.Index), out var read) || read.Status != null))
                    continue;
                if (_profiles.Rewired != null && (ConnectedDevice(hardware) is not { } controller ||
                    TryRewiredPhysicalInput(controller, signal) == null))
                    continue;
                var rows = dcs != null
                    ? dcs[signal.Token].Select(row => new DirectRow(row.Action,
                        new GameBinding(row.Action.Map, row.Action.Id, signal.Token))).Distinct().ToArray()
                    : NativeAssignments(hardware, signal).Distinct().Select(binding =>
                        new DirectRow(catalog[(binding.Map, binding.Action)].FirstOrDefault() ??
                            new GameAction(binding.Map, binding.Action, "", "", binding.Action, signal.Kind == "axis"), binding)).ToArray();
                foreach (var pair in matched)
                    snapshot[pair.Address] = new DirectInputState(signal.Token, instance, rows);
            }
        }
        return snapshot;
    }

    private bool CanReadDirectDevice(GameTarget game, HardwareDefinition device)
    {
        if (_profiles.StarCitizen is { } star)
            return FindSlot(star, device) != null;
        if (_profiles.Il2Slots is { } slots)
            return FindIl2Slot(slots, device) != null;
        if (_profiles.SwgNative != null || game.ClassicEdition != null && _profiles.AllianceUpgrade == null)
            return _plan.NativeJoysticks.GetValueOrDefault(game.Id) == device.Id;
        if (_profiles.WarThunder is { } thunder)
        {
            var (vendor, product) = ControllerProductIds(device);
            return thunder.FindDevice(vendor, product) != null;
        }
        if (_profiles.Elite is { } elite)
            return ProductGuid(device) is { } productId && elite.Bindings.Any(b =>
                b.Device.Equals(EliteDeviceId(productId), StringComparison.OrdinalIgnoreCase));
        if (ConnectedDevice(device) is not { } controller)
            return false;
        if (game.IsMsfs)
            return VisibleMsfsProfiles(game, controller).Any();
        if (_profiles.Cliffs is { } cliffs)
            return GetCliffsSlot(cliffs, controller) != null;
        if (_profiles.AceCombat8 is { } aceCombat)
            return aceCombat.FindSection(controller) != null;
        if (_profiles.Squadrons is { } squadrons)
            return squadrons.FindDeviceSlot(controller.Name) != null;
        return _profiles.Rewired != null || _profiles.LearnedPhysical != null || _profiles.AllianceUpgrade != null;
    }

    private int ApplyDirectSnapshot(GameTarget game, Dictionary<ControlAddress, DirectInputState> snapshot, bool overwrite,
        Dictionary<ControlAddress, DirectInputState>? previous = null)
    {
        string scope = ScopeOf(game);
        int changed = 0;
        foreach (var (address, current) in snapshot)
        {
            bool Here(BindingEdit edit) => edit.Game == scope && !edit.ViaVJoy && edit.Address == address;
            bool Matches(BindingEdit edit, DirectRow row) => SameAction(edit.Action, row.Action) &&
                EditActivation(game, edit) == row.Binding.Activation;
            var rows = current.Rows;
            if (previous != null)
            {
                if (!previous.TryGetValue(address, out var old) || old.Instance != current.Instance || old.Token != current.Token)
                    continue;
                var removed = old.Rows.Except(rows).ToArray();
                rows = rows.Except(old.Rows).ToArray();
                if (removed.Length != 0)
                    changed += _plan.Edits.RemoveAll(edit => Here(edit) && removed.Any(row => Matches(edit, row)));
            }
            else if (overwrite)
                changed += _plan.Edits.RemoveAll(edit => Here(edit) && (edit.RemoveInput != null ||
                    !rows.Any(row => Matches(edit, row))));
            else if (_plan.Edits.Any(Here))
                continue;

            foreach (var row in rows)
            {
                if (_plan.Edits.Any(edit => Here(edit) && Matches(edit, row)))
                    continue;
                _plan.Edits.Add(new BindingEdit(scope, address, row.Action)
                {
                    Activation = row.Binding.Activation, NativeActivation = row.Binding.NativeActivation, OutputModeExplicit = true
                });
                changed++;
            }
        }
        return changed;
    }
}
