using System.IO;
using System.Windows;
using System.Windows.Controls;
using VisualControlsBinder.Games;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private static readonly OutputChoice[] OutputChoices =
    [
        new(OutputMode.DirectToGame, "Physical controllers"),
        new(OutputMode.VcpNative, "Virtual joystick (vJoy)"),
        new(OutputMode.Xbox, "Xbox gamepad")
    ];
    private bool _settingOutput;
    private bool _settingVirtualRoute;

    private bool SupportsDirectBindings(GameTarget game) => game.SupportsNativeEditing || IsRewiredTarget(game) || IsLearnedBindingTarget(game);

    private OutputMode OutputFor(GameTarget game) => _plan.OutputModes.GetValueOrDefault(game.Id) == OutputMode.Xbox
        ? OutputMode.Xbox : SupportsDirectBindings(game) &&
        _plan.OutputModes.GetValueOrDefault(game.Id, game.DefaultOutput) == OutputMode.DirectToGame
            ? OutputMode.DirectToGame : OutputMode.VcpNative;

    private bool UsesVirtualRoutes(GameTarget game) => OutputFor(game) == OutputMode.VcpNative;

    private void SelectOutput(GameTarget game)
    {
        _settingOutput = true;
        RoutePicker.ItemsSource = SupportsDirectBindings(game) ? OutputChoices : OutputChoices[1..];
        RoutePicker.DisplayMemberPath = nameof(OutputChoice.Label);
        RoutePicker.SelectedItem = OutputChoices.FirstOrDefault(choice => choice.Mode == OutputFor(game)) ?? OutputChoices[0];
        RoutePicker.ToolTip = SupportsDirectBindings(game) ? null : game.Kind == GameKind.Discovered
            ? "Actions are read from the selected binding file. Choose a remapper to route your controls."
            : "Use a remapper and assign the virtual controls in the game.";
        _settingOutput = false;
    }

    private async void OutputChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingOutput || _startingNative || _exportInProgress || SelectedGame is not { } game || RoutePicker.SelectedItem is not OutputChoice choice ||
            OutputFor(game) == choice.Mode)
            return;
        if (_liveGameId == game.Id && !StopNativePlay())
        {
            SelectOutput(game);
            return;
        }
        _plan.OutputModes[game.Id] = choice.Mode;
        if (_inputMonitorUsers > 0)
            RefreshInputMonitor();
        await LoadGame();
    }

    private string StarProfilePath(GameTarget game) => _plan.SourceProfiles.GetValueOrDefault(game.Id)
        ?? StarCitizenGame.FindProfile(GameFolder(game)) ?? "";

    private string GremlinProfilePath(GameTarget game) => _plan.GremlinProfiles.GetValueOrDefault(game.Id,
        // Plans written before output selection used SourceProfiles for SWG's Gremlin template.
        game.IsSwg ? _plan.SourceProfiles.GetValueOrDefault(game.Id, "") : "");

    private string CurrentProfilePath(GameTarget game)
    {
        if (IsRewiredTarget(game))
            return _plan.GetRoutedProfile(ScopeOf(game), "") ?? _profiles.Rewired?.File.SourcePath ?? "";
        if (IsLearnedBindingTarget(game))
            return NativeSettings(game).CustomBindingFile ?? "";
        if (game.IsStarCitizen)
            return StarProfilePath(game);
        if (game.IsSwg)
            return _profiles.SwgCatalog?.SourceFiles.FirstOrDefault() ?? _plan.CharacterProfiles.GetValueOrDefault(game.Id, "");
        if (game.Kind == GameKind.Squadrons)
            return SquadronsProfile(game) ?? "";
        if (game.Kind == GameKind.CliffsOfDover)
            return CliffsProfilePath(game);
        if (game.Kind == GameKind.AceCombat8)
            return AceCombat8ProfilePath(game);
        if (game.IsMsfs)
        {
            var selected = _plan.SourceProfiles.GetValueOrDefault(MsfsBindingProfileKey(game));
            return _profiles.Msfs.FirstOrDefault(profile => profile.IsSelected(selected))?.Path ??
                (_hardware is { } hardware && ConnectedDevice(hardware) is { } controller
                    ? UniqueMsfsProfile(game, controller)?.Path : null) ?? "";
        }
        return FlightProfilePath(game) ?? "";
    }

    private void UpdateVirtualRouting(IReadOnlyList<GremlinRouteView> effective)
    {
        RefreshXboxLayout();
        QueuePatchBayRefresh();
        UpdateNativeJoystick();
        ControlPadVJoyRoute.Visibility = Visibility.Collapsed;
        if (SelectedGame is not { } game || !UsesVirtualRoutes(game))
        {
            VirtualRoutingPanel.Visibility = Visibility.Collapsed;
            return;
        }
        VirtualRoutingPanel.Visibility = Visibility.Visible;
        RefreshEditorModes(game);
        _settingVirtualRoute = true;
        try
        {
            var address = CurrentAddress;
            var planned = address is null ? null : VisualRouteSelection(game, address);
            var routed = effective.Select(row => row.Target.Output).OfType<GremlinOutput>().Distinct().ToArray();
            var route = planned ?? (address is not null && routed is [var output]
                ? new VirtualRoute(ScopeOf(game), address, output.DeviceId, output) : null);
            var signal = address is null ? null : KnownSignal(address, _hardware);
            bool reserved = IsGremlinModifier(address);
            if (address is not null && !reserved)
            {
                ControlPadVJoyRoute.Visibility = Visibility.Visible;
                var descriptions = game.ClassicEdition is not null &&
                    NativeSettings(game).Shortcuts.FirstOrDefault(item => item.Address == address) is { } shortcut
                    ? new[] { $"Keyboard · {shortcut.Shortcut}" } : effective.Select(DescribeRoute).Distinct().ToArray();
                if (MacroButton.Content as string == "Edit macro…") descriptions = [.. descriptions, "Keyboard macro"];
                VJoyRouteSummary.Text = descriptions.Length switch
                {
                    0 => "No output assigned.",
                    1 => descriptions[0],
                    _ => $"{descriptions[0]} (+{descriptions.Length - 1})"
                };
                VJoyRouteSummary.ToolTip = descriptions.Length == 0 ? null : string.Join(Environment.NewLine, descriptions);
            }
            string kind = planned?.Output?.Kind ?? signal?.Kind ??
                (_control?.Kind.Equals("axis", StringComparison.OrdinalIgnoreCase) == true ? "axis" : "button");
            if (OutputFor(game) == OutputMode.VcpNative && kind == "hat")
                kind = "button";
            var outputs = (VisibleVJoyOutputs(game)).Where(output => (output.Kind == kind || kind == "button" && output.Kind == "hat") &&
                (output.Kind != "button" || output.InputId <= GremlinButtonLimit(game))).ToArray();
            var devices = new[] { new VirtualDeviceChoice(0, "Automatic") }.Concat(outputs.Select(output => output.DeviceId)
                .Distinct().Order().Select(id => new VirtualDeviceChoice(id, $"vJoy {id}"))).ToList();
            if (route is { } saved && !devices.Any(choice => choice.Id == saved.DeviceId))
                devices.Add(new VirtualDeviceChoice(saved.DeviceId, $"vJoy {saved.DeviceId} (unavailable)"));
            VJoyDevicePicker.ItemsSource = devices;
            VJoyDevicePicker.SelectedItem = devices.First(choice => choice.Id == (route?.DeviceId ?? 0));
            var channels = outputs.Where(output => output.DeviceId == route?.DeviceId).ToList();
            if (route?.Output is { } selected && !channels.Contains(selected))
                channels.Add(selected);
            VJoyInputPicker.ItemsSource = channels;
            VJoyInputPicker.SelectedItem = route?.Output;
            VJoyDevicePicker.IsEnabled = address is not null && !reserved && (outputs.Length > 0 || route is not null);
            VJoyInputPicker.IsEnabled = address is not null && !reserved && route is not null && channels.Count > 0;
            VirtualRoutingHint.Text = address is null ? "Pick a physical control to choose its output."
                : reserved ? "Reserved for the software shift modifier."
                : effective.FirstOrDefault(row => row.PendingReason is not null)?.PendingReason is { } pending
                    ? $"Reserved output · {pending}."
                : kind == "hat" ? "Use vJoy Settings to map this POV input."
                : outputs.Length == 0 ? "Add a virtual device in vJoy Settings."
                : route is { Output: null } ? "Choose an output on this vJoy device."
                : routed.Length > 1 ? "This control has multiple outputs. Choose one destination for new assignments."
                : route is not null ? "This output applies to the selected control and layer."
                : "Choose a virtual output for this input.";
        }
        finally { _settingVirtualRoute = false; }

    }

    private static string DescribeRoute(GremlinRouteView row) =>
        (row.Target.Output?.ToString() ?? $"Keyboard · {row.Target.Keyboard}") +
        (row.PendingReason is { } pending ? $" · Reserved · {pending}" : "") +
        (row.Inherited ? " · Inherited from base" : "");

    private void UpdateNativeJoystick()
    {
        bool applies = SelectedGame is { } game && (game.IsSwg || game.ClassicEdition is not null && _profiles.AllianceUpgrade is null) &&
            OutputFor(game) == OutputMode.DirectToGame;
        NativeJoystickPanel.Visibility = applies ? Visibility.Visible : Visibility.Collapsed;
        if (!applies || SelectedGame is not { } selected)
            return;
        var id = _plan.NativeJoysticks.GetValueOrDefault(selected.Id);
        var mapped = id is null ? null : FindPlannedLayout(id);
        NativeJoystickHint.Text = mapped is null
            ? selected.IsSwg ? "Associate the joystick selected in the SWG launcher." : "Choose the joystick the game uses."
            : $"Game joystick · {mapped.Name}";
        ChooseNativeJoystickButton.IsEnabled = _hardware is not null && _hardware.Id != id;
    }

    private void ChooseNativeJoystick(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is not { } game || (!game.IsSwg && game.ClassicEdition is null) ||
            _hardware is null || OutputFor(game) != OutputMode.DirectToGame)
            return;
        _plan.NativeJoysticks[game.Id] = _hardware.Id;
        UpdateControl();
    }

    private void VJoyDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingVirtualRoute || SelectedGame is not { } game || CurrentAddress is not { } address ||
            VJoyDevicePicker.SelectedItem is not VirtualDeviceChoice choice)
            return;
        var existing = VisualRouteSelection(game, address);
        if (existing?.DeviceId != choice.Id)
            SetVirtualRouteForPhysicalInput(game, address, choice.Id, null);
        UpdateControl();
    }

    private void VJoyInputChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingVirtualRoute || SelectedGame is not { } game || CurrentAddress is not { } address ||
            VJoyInputPicker.SelectedItem is not GremlinOutput output)
            return;
        if (output.Kind == "axis" && game.ClassicEdition is { DosConfig: null } edition &&
            !ClassicStarWarsGame.UsesAllianceHook(edition, GameFolder(game)) &&
            ClassicStarWarsGame.FlightAxes(edition).FirstOrDefault(a => ClassicStarWarsGame.FixedAxis(a) == output.InputId) is { } action)
        {
            try { AssignClassicAxis(game, address, action); }
            catch (InvalidOperationException error) { Notify(error.Message); }
            UpdateControl();
            return;
        }
        SetVirtualRouteForPhysicalInput(game, address, output.DeviceId, output);
        UpdateControl();
        if (VisualRouteSelection(game, address)?.Output == output)
            Notify($"{_control?.Name} · {output}" + (_liveScope != ScopeOf(game) ? "" :
                _nativePlanDirty ? " · Reactivate to use this change." : " · Live"));
    }

    private void SetVirtualRouteForPhysicalInput(GameTarget game, ControlAddress address, int deviceId, GremlinOutput? output)
    {
        if (IsGremlinModifier(address))
            return;
        if (OutputFor(game) == OutputMode.VcpNative)
        {
            SetNativeVisualRoute(game, address, deviceId, output);
            return;
        }
        string scope = ScopeOf(game);
        var signal = KnownSignal(address);
        foreach (var alias in VJoyRouteAliases(address, signal))
            _plan.SetVirtualRoute(scope, alias, deviceId, output);
        QueueDiagramRefresh();
        QueuePatchBayRefresh();
    }

    private sealed record OutputChoice(OutputMode Mode, string Label);
    private sealed record VirtualDeviceChoice(int Id, string Label);
}
