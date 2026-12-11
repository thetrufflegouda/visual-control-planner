using VisualControlsBinder.Games;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder.Planner;

internal sealed record VJoyPhysicalInput(ControlAddress Address, InputSignal? Signal, string Label, int DeviceOrder,
    int LayerOrder, bool ExpectsAxis = false)
{
    public string OutputKind => Signal?.Kind == "axis" || Signal is null && ExpectsAxis ? "axis" : "button";
}

internal sealed record VJoyInputRoute(VJoyPhysicalInput Input, GremlinOutput Output);

internal sealed record VJoyInputPlan(IReadOnlyList<VJoyInputRoute> Routes, IReadOnlyList<VJoyPhysicalInput> Unmapped,
    int KeptRoutes, IReadOnlyList<DriverVJoyDevice> VirtualDevices);

internal static class VJoyInputMap
{
    public const int DeviceLimit = 16;
    private const int AxisLimit = 8;
    private const int ButtonLimit = 128;

    public static VJoyInputPlan Plan(IEnumerable<VJoyPhysicalInput> source, NativePlanSettings settings,
        IReadOnlyList<DriverVJoyDevice> installed, int startingDevice, int buttonLimit, IReadOnlySet<int>? fixedDeviceIds = null)
    {
        buttonLimit = Math.Clamp(buttonLimit, 0, ButtonLimit);
        var assigned = settings.ReservedOutputs.Select(reservation => reservation.Address).ToHashSet();
        var assignedSources = settings.Profile.Routes.SelectMany(RuntimeStack.Sources)
            .Concat(settings.Profile.Shifts.Select(shift => shift.Source)).ToHashSet();
        var occupied = settings.Profile.Routes.SelectMany(RuntimeStack.Outputs)
            .Where(output => output.Kind != RuntimeOutputKind.Keyboard).Select(output =>
                new GremlinOutput(output.DeviceId, output.Kind switch
                {
                    RuntimeOutputKind.Axis => "axis",
                    RuntimeOutputKind.Button => "button",
                    _ => "hat"
                }, output.Index))
            .Concat(settings.ReservedOutputs.Select(item => item.Output))
            .Concat(settings.GameBindings.Where(edit => edit.RemoveInput is null).Select(edit => edit.RoutedOutput)
                .OfType<GremlinOutput>()).ToHashSet();
        var staged = settings.VirtualDevices.ToDictionary(device => device.Id);
        var devices = installed.ToDictionary(device => device.Id);
        foreach (var device in staged.Values)
            devices[device.Id] = device;
        var enabledIds = Enumerable.Range(1, DeviceLimit).Except(settings.DisabledVirtualDevices).ToHashSet();
        var orderedIds = enabledIds.OrderBy(id => id < startingDevice).ThenBy(id => id).ToArray();
        foreach (var output in occupied.Where(output => enabledIds.Contains(output.DeviceId) && ValidOutput(output) &&
            (fixedDeviceIds?.Contains(output.DeviceId) != true || HasOutput(devices.GetValueOrDefault(output.DeviceId), output))))
            StageOutput(output);

        var ordered = source.OrderBy(input => input.DeviceOrder).ThenBy(input => input.LayerOrder)
            .ThenBy(input => input.Signal?.Index ?? int.MaxValue)
            .GroupBy(input => (input.Address.Device, input.Signal?.Token, Pending: input.Signal is null ? input.Address : null));
        var routes = new List<VJoyInputRoute>();
        var unmapped = new List<VJoyPhysicalInput>();
        int keptRoutes = 0;
        foreach (var group in ordered)
        {
            var input = group.First();
            if (group.Any(item => assigned.Contains(item.Address)) || input.Signal is { } signal &&
                assignedSources.Contains(new RuntimeSource(input.Address.Device, signal.Token)))
            {
                keptRoutes++;
                continue;
            }

            var output = FindOutput(input, configuredOnly: true) ?? FindOutput(input, configuredOnly: false);
            if (output is null)
                unmapped.Add(input);
            else
            {
                routes.Add(new VJoyInputRoute(input, output));
                occupied.Add(output);
                StageOutput(output);
            }
        }
        return new VJoyInputPlan(routes, unmapped, keptRoutes, staged.Values.OrderBy(device => device.Id).ToArray());

        GremlinOutput? FindOutput(VJoyPhysicalInput input, bool configuredOnly)
        {
            bool axis = input.OutputKind == "axis";
            foreach (int id in orderedIds)
            {
                var device = devices.GetValueOrDefault(id);
                bool useConfigured = configuredOnly || fixedDeviceIds?.Contains(id) == true;
                if (useConfigured && device is null)
                    continue;
                IEnumerable<int> indices = axis
                    ? useConfigured ? device!.Axes : Enumerable.Range(1, AxisLimit)
                    : Enumerable.Range(1, useConfigured ? Math.Min(buttonLimit, device!.Buttons) : buttonLimit);
                if (axis && input.Signal is { } signal)
                    indices = indices.OrderBy(index => index != signal.Index).ThenBy(index => index);
                foreach (int index in indices)
                {
                    var output = new GremlinOutput(id, input.OutputKind, index);
                    if (!occupied.Contains(output))
                        return output;
                }
            }
            return null;
        }

        void StageOutput(GremlinOutput output)
        {
            var device = devices.GetValueOrDefault(output.DeviceId) ?? new DriverVJoyDevice(output.DeviceId, 0, [], 0, false);
            if (output.Kind == "axis" && !device.Axes.Contains(output.InputId))
                device = device with { Axes = device.Axes.Append(output.InputId).Order().ToArray() };
            if (output.Kind == "button" && device.Buttons < output.InputId)
                device = device with { Buttons = output.InputId };
            if (output.Kind == "hat" && device.Hats < output.InputId)
                device = device with { Hats = output.InputId };
            devices[device.Id] = staged[device.Id] = device;
        }
    }

    private static bool ValidOutput(GremlinOutput output) => (output.Kind, output.InputId) is
        ("axis", >= 1 and <= AxisLimit) or ("button", >= 1 and <= ButtonLimit) or ("hat", >= 1 and <= 4);

    private static bool HasOutput(DriverVJoyDevice? device, GremlinOutput output) => device is not null && output.Kind switch
    {
        "axis" => device.Axes.Contains(output.InputId),
        "button" => output.InputId <= device.Buttons,
        "hat" => output.InputId <= device.Hats,
        _ => false
    };

    internal static IOrderedEnumerable<GremlinOutput> OrderOutputs(IEnumerable<GremlinOutput> outputs, InputSignal signal) =>
        outputs.OrderBy(output => output.DeviceId)
            .ThenBy(output => signal.Kind == "axis" && output.InputId != signal.Index)
            .ThenBy(output => output.InputId);
}
