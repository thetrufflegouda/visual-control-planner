using System.Text;
using System.Windows;
using VisualControlsBinder.Games;
using VisualControlsBinder.Hardware;
using VisualControlsBinder.Planner;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private bool _autoMapInProgress;

    private static string[] HardwareLayers(HardwareDefinition? hardware) => hardware?.ModelId == "virpil-cm3"
        ? ["Mode 1", "Mode 2", "Mode 3", "Mode 4", "Mode 5"] : ["Normal", "Shift"];

    private string[] InputLayers(HardwareDefinition? hardware) => ActiveGremlinShift is { Behavior: not null }
        ? [.. HardwareLayers(hardware), GremlinShiftLayer] : HardwareLayers(hardware);

    private async void AutoMapInputs(object sender, RoutedEventArgs e)
    {
        if (_autoMapInProgress || _startingNative || _exportInProgress || IsGuidedLearning ||
            SelectedGame is not { } game || !UsesVirtualRoutes(game))
            return;
        var bindingPlan = _plan;
        string scope = ScopeOf(game);
        _autoMapInProgress = true;
        UpdateSetupGuide();
        try
        {
            await RefreshControllerInputsBeforeUse();
            if (_closed || !ReferenceEquals(bindingPlan, _plan) || SelectedGame is not { } current ||
                ScopeOf(current) != scope || !UsesVirtualRoutes(current) || _startingNative || _exportInProgress || IsGuidedLearning)
                return;
            game = current;

            var settings = NativeSettings(game);
            var inputs = AutoMapVJoyInputs(PlannedLayouts(), _plan).ToArray();
            if (inputs.Length == 0)
            {
                Notify("Add a controller from the device library before auto-mapping.");
                return;
            }
            int firstEnabled = Enumerable.Range(1, VJoyInputMap.DeviceLimit)
                .Except(settings.DisabledVirtualDevices).FirstOrDefault();
            if (settings.VJoyEnabled == false || firstEnabled == 0)
            {
                Notify("Enable vJoy and at least one device ID in vJoy Settings before auto-mapping.");
                return;
            }

            var installed = DriverVJoyConfiguration.Read().Devices;
            var devices = settings.VirtualDevices.Concat(installed).DistinctBy(device => device.Id)
                .Where(device => !settings.DisabledVirtualDevices.Contains(device.Id)).OrderBy(device => device.Id)
                .Select(device => new AutoMapStartingDevice(device.Id, Math.Min(GremlinButtonLimit(game), device.Buttons), device.Axes.Count))
                .ToArray();
            int selected = (VJoyDevicePicker.SelectedItem as VirtualDeviceChoice)?.Id ?? 0;
            if (devices.Length == 0)
                selected = firstEnabled;
            else if (devices.Length == 1)
                selected = devices[0].Id;
            else if (!devices.Any(device => device.Id == selected))
            {
                if (ReviewWindow.Pick(this, "Start auto-mapping at", devices) is not { } start)
                    return;
                selected = start.Id;
            }

            var registeredDevices = WarThunderRegisteredDevices(game, settings);
            var plan = VJoyInputMap.Plan(inputs, settings, installed, selected, GremlinButtonLimit(game), fixedDeviceIds: registeredDevices);
            var routes = plan.Routes;
            var unmapped = plan.Unmapped;
            var stagedLayouts = plan.VirtualDevices.Except(settings.VirtualDevices).ToArray();
            int pending = routes.Count(route => route.Input.Signal is null);
            string counts = $"{routes.Count - pending} mapped · {pending} reserved · {unmapped.Count} unmapped" +
                (plan.KeptRoutes > 0 ? $" · {plan.KeptRoutes} controls already assigned" : "");
            if (routes.Count == 0 && stagedLayouts.Length == 0)
            {
                Notify($"Auto-map · {counts}.");
                return;
            }
            var preview = new StringBuilder(counts).AppendLine();
            if (stagedLayouts.Length > 0)
            {
                preview.AppendLine();
                foreach (var layout in stagedLayouts)
                    preview.AppendLine($"vJoy {layout.Id} · {layout.Buttons} buttons · {layout.Axes.Count} axes · {layout.Hats} hats");
                preview.AppendLine("These layouts are saved in the plan and applied when you activate it.");
            }
            if (pending > 0)
                preview.AppendLine("Learn each reserved physical input to finish its route.");
            var usedDevices = settings.Profile.Routes.SelectMany(RuntimeStack.Outputs)
                .Where(output => output.Kind != RuntimeOutputKind.Keyboard).Select(output => output.DeviceId)
                .Concat(settings.ReservedOutputs.Select(reservation => reservation.Output.DeviceId))
                .Concat(routes.Select(route => route.Output.DeviceId)).ToHashSet();
            if (game.IsStarCitizen && usedDevices.Count > 1 && routes.Any(route => settings.StarCitizenVJoySlots?.ContainsKey(route.Output.DeviceId) != true))
                preview.AppendLine("To write Star Citizen bindings for additional vJoy devices, confirm their joystick slots in the game binding profile.");
            if (game.IsSwg && usedDevices.Count > 1)
                preview.AppendLine("The SWG keymap can write bindings for one vJoy device. Extra devices have remapping routes only.");
            preview.AppendLine();
            foreach (var route in routes)
                preview.AppendLine($"{route.Input.Label} · {route.Input.Signal?.ToString() ?? "awaiting input"} → {route.Output}");
            if (unmapped.Count > 0)
            {
                preview.AppendLine().AppendLine("The plan reached its available vJoy capacity for these inputs.");
                foreach (var input in unmapped)
                    preview.AppendLine($"{input.Label} · {input.Signal?.ToString() ?? "awaiting input"}");
            }
            if (!ReviewWindow.Confirm(this, "Auto-map inputs", preview.ToString(), "Apply to plan"))
                return;

            int target = routes.Count > 0 && !routes.Any(route => route.Output.DeviceId == selected) ? routes[0].Output.DeviceId : selected;
            settings = PreserveGameBindingTargetBeforeAutoMap(game, settings, target);
            ApplyNativeAutoMap(game, plan, settings);
            UpdateControl(revealAssignment: true);
            Notify($"Auto-map · {counts}.");
        }
        catch (Exception error) { Notify(error.Message); }
        finally
        {
            _autoMapInProgress = false;
            if (!_closed)
                UpdateSetupGuide();
        }
    }

    private IEnumerable<VJoyPhysicalInput> AutoMapVJoyInputs(IReadOnlyList<HardwareDefinition> layouts, BindingPlan plan,
        bool includeGremlinModifier = false)
    {
        for (int device = 0; device < layouts.Count; device++)
        {
            var layout = layouts[device];
            var layers = HardwareLayers(layout);
            for (int layer = 0; layer < layers.Length; layer++)
                foreach (var control in layout.Controls)
                {
                    var address = new ControlAddress(layout.Id, control.Id, layers[layer]);
                    if (plan.IsHardwareShift(address) || plan.GetPhysicalSignal(address)?.IsButtonOffPosition == true ||
                        !includeGremlinModifier && IsGremlinModifier(address))
                        continue;
                    var signal = plan.GetSignal(address);
                    if (signal is null && plan.UnlearnedSignal(address) is null)
                        signal = ReferenceSignal(address, layout);
                    string kind = control.Kind.ToLowerInvariant();
                    if (signal is { Kind: "button" or "axis" or "hat" } || signal is null && layer == 0 &&
                        kind is "axis" or "button" or "hat" or "switch" or "encoder")
                        yield return new VJoyPhysicalInput(address, signal, PhysicalLabel(layout, address), device, layer, kind == "axis");
                }
        }
    }

    private static int GremlinButtonLimit(GameTarget game) => game.IsSwg ? 32 : 128;

    private sealed record AutoMapStartingDevice(int Id, int ButtonCount, int AxisCount)
    {
        public override string ToString() => $"vJoy {Id} · {ButtonCount} buttons · {AxisCount} axes";
    }
}
