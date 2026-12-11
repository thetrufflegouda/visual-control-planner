using System.Windows;
using System.Windows.Controls;
using VisualControlsBinder.Games;
using VisualControlsBinder.Hardware;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private const string GremlinShiftLayer = GremlinShiftSetting.Layer;
    private bool _settingInputRole;
    private GremlinShiftSetting? _savedGremlinShift;
    private GremlinProfileShift? _savedGremlinModifier;

    private GremlinShiftSetting? ActiveGremlinShift => SelectedGame is { } game && UsesVirtualRoutes(game)
        ? _plan.GetGremlinShift(ScopeOf(game)) ?? _savedGremlinShift : null;

    private string? GremlinShiftDescription
    {
        get
        {
            if (ActiveGremlinShift is not { Behavior: { } behavior } shift)
                return null;
            string label = behavior == GremlinShiftBehavior.Toggle ? "SOFTWARE SHIFT TOGGLE" : "SOFTWARE SHIFT HOLD";
            if (FindPlannedLayout(shift.Address.Device) is { } layout &&
                layout.Controls.FirstOrDefault(control => control.Id == shift.Address.Control) is { } control)
                return $"{label} · {layout.Name} · {control.Name}";
            if (_savedGremlinModifier is { } source)
            {
                var device = _profiles.Gremlin?.Devices.FirstOrDefault(item => item.Id == source.Device)?.Name;
                return $"{label} · {device ?? "Controller"} · Button {source.Button}";
            }
            return label;
        }
    }

    private string? PreferredGremlinBase(GameTarget game, GremlinProfile profile)
    {
        var baseModes = profile.Modes.Except(profile.ShiftModes).ToArray();
        var preferred = _plan.GetGremlinShift(ScopeOf(game))?.BaseMode;
        if (preferred is not null && baseModes.Contains(preferred))
            return preferred;
        var active = profile.ActiveShifts.Select(shift => shift.BaseMode).Distinct().ToArray();
        return active is [var only] ? only : baseModes.Contains("Default") ? "Default" : baseModes.FirstOrDefault();
    }

    private void ReadSavedGremlinShift()
    {
        _savedGremlinShift = null;
        _savedGremlinModifier = null;
        if (SelectedGame is not { } game || _profiles.Gremlin is not { } profile || OutputFor(game) != OutputMode.JoystickGremlin ||
            PreferredGremlinBase(game, profile) is not { } mode ||
            profile.ActiveShifts.Where(shift => shift.BaseMode == mode).Take(2).ToArray() is not [var source])
            return;
        _savedGremlinModifier = source;
        var layouts = PlannedLayouts().Where(layout => DiagramGremlinDevice(layout) == source.Device).Take(2).ToArray();
        var address = new ControlAddress("", "", "Normal");
        if (layouts is [var device])
        {
            var layers = HardwareLayers(device);
            address = new ControlAddress(device.Id, "", layers[0]);
            var button = InputSignal.Button(source.Button);
            address = layers.SelectMany(layer => device.Controls.Select(control => new ControlAddress(device.Id, control.Id, layer)))
                .FirstOrDefault(candidate => KnownSignal(candidate, device) == button) ?? address;
        }
        _savedGremlinShift = new GremlinShiftSetting(ScopeOf(game), address, source.Behavior) { BaseMode = mode };
    }

    private static ControlAddress PhysicalAddress(ControlAddress address, HardwareDefinition? device) =>
        address.Layer == GremlinShiftLayer ? address with { Layer = HardwareLayers(device)[0] } : address;

    private InputSignal? KnownSignal(ControlAddress address, HardwareDefinition? device = null)
    {
        if (address.Layer == GremlinShiftLayer && device is null)
            device = FindPlannedLayout(address.Device);
        return _plan.GetSignal(PhysicalAddress(address, device)) ?? ReferenceSignal(address, device);
    }

    private bool IsGremlinModifier(ControlAddress? address)
    {
        if (address is null || ActiveGremlinShift is not { Behavior: not null } shift || address.Device != shift.Address.Device)
            return false;
        if (address.Control == shift.Address.Control && (address == shift.Address || address.Layer == GremlinShiftLayer))
            return true;
        if (shift == _savedGremlinShift && _savedGremlinModifier is { } saved)
            return KnownSignal(address) == InputSignal.Button(saved.Button);
        return KnownSignal(shift.Address) is { Kind: "button" } signal && KnownSignal(address) == signal;
    }

    private void RefreshGremlinLayer()
    {
        var layers = InputLayers(_hardware);
        if (!LayerPicker.Items.OfType<string>().SequenceEqual(layers))
        {
            string current = Layer;
            _updatingControls = true;
            LayerPicker.ItemsSource = layers;
            LayerPicker.SelectedItem = layers.Contains(current) ? current : layers[0];
            _updatingControls = false;
        }
        GremlinShiftLayerButton.Visibility = _hardware is not null && layers.Contains(GremlinShiftLayer)
            ? Visibility.Visible : Visibility.Collapsed;
        GremlinShiftLayerButton.IsEnabled = !IsGuidedLearning;
        MarkCurrent(GremlinShiftLayerButton, Layer == GremlinShiftLayer);
    }

    private void RefreshInputRole(ControlAddress? address, InputSignal? signal)
    {
        if (address is null || _control is null || _control.Kind.Equals("axis", StringComparison.OrdinalIgnoreCase))
        {
            InputRoleOptions.Visibility = Visibility.Collapsed;
            return;
        }
        InputRoleOptions.Visibility = Visibility.Visible;
        bool softwareShift = !IsGuidedLearning && SelectedGame is { } game && UsesVirtualRoutes(game) &&
            address.Layer != GremlinShiftLayer && signal?.Kind is null or "button";
        _settingInputRole = true;
        try
        {
            SoftwareShiftHoldRole.Visibility = softwareShift ? Visibility.Visible : Visibility.Collapsed;
            SoftwareShiftToggleRole.Visibility = SoftwareShiftHoldRole.Visibility;
            InputRolePicker.IsEnabled = !IsGuidedLearning || _guidedSweep?.Current is not null;
            InputRolePicker.SelectedIndex = _plan.IsHardwareShift(address) ? 3 :
                softwareShift && IsGremlinModifier(address) ? ActiveGremlinShift?.Behavior switch
            {
                GremlinShiftBehavior.Momentary => 1,
                GremlinShiftBehavior.Toggle => 2,
                _ => 0
            } : 0;
        }
        finally { _settingInputRole = false; }
    }

    private void InputRoleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingInputRole || CurrentAddress is not { } address || InputRolePicker.SelectedIndex < 0 ||
            InputRoleOptions.Visibility != Visibility.Visible)
            return;
        bool hardwareShift = InputRolePicker.SelectedIndex == 3;
        if (_guidedSweep is { Current: { } current } sweep)
        {
            if (hardwareShift && current.Id == address.Control)
            {
                _plan.SetHardwareShift(address, true);
                sweep.Advance(null, hardwareShift: true);
                ShowGuidedStep(discardPending: true);
            }
            return;
        }

        bool wasHardwareShift = _plan.IsHardwareShift(address);
        _plan.SetHardwareShift(address, hardwareShift);
        var behavior = InputRolePicker.SelectedIndex switch
        {
            1 => GremlinShiftBehavior.Momentary,
            2 => GremlinShiftBehavior.Toggle,
            _ => (GremlinShiftBehavior?)null
        };
        bool softwareChanged = SelectedGame is { } game && UsesVirtualRoutes(game) && address.Layer != GremlinShiftLayer &&
            (behavior is not null || IsGremlinModifier(address));
        if (softwareChanged && SelectedGame is { } selected)
        {
            var previous = ActiveGremlinShift;
            _plan.SetGremlinShift(ScopeOf(selected), behavior is null && previous is not null ? previous.Address : address,
                behavior, previous?.BaseMode);
        }
        if (!softwareChanged && hardwareShift == wasHardwareShift)
            return;
        UpdateControl(revealAssignment: true);
        Notify(hardwareShift ? "Marked as a hardware shift modifier."
            : softwareChanged ? "Software shift updated. Activate the plan to apply it." : "Hardware shift label removed.");
    }

    private void ShowGremlinShiftLayer(object sender, RoutedEventArgs e) =>
        LayerPicker.SelectedItem = Layer == GremlinShiftLayer ? HardwareLayers(_hardware)[0] : GremlinShiftLayer;
}
