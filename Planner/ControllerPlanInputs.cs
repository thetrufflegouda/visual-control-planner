using VisualControlsBinder.Hardware;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder.Planner;

internal static class ControllerPlanInputs
{
    public static int PairAvailable(BindingPlan plan, IReadOnlyList<HardwareDefinition> layouts, IReadOnlyList<JoystickDevice> connected)
    {
        var known = layouts.ToDictionary(layout => layout.Id, StringComparer.Ordinal);
        var reserved = plan.Devices.Select(slot => slot.InstanceId).OfType<Guid>().ToHashSet();
        if (plan.NativeRuntime is { } runtime)
            reserved.UnionWith(runtime.Values.SelectMany(settings => settings.ExtraPairings.Values.Select(pair => pair.InstanceId)));

        var available = connected.Where(device => !reserved.Contains(device.Id)).ToArray();
        var candidates = new List<(int Index, JoystickDevice Device)>();
        for (int index = 0; index < plan.Devices.Count; index++)
        {
            var slot = plan.Devices[index];
            if (slot.KeepOffline || !known.TryGetValue(slot.Id, out var layout) ||
                connected.Any(device => device.Id == slot.InstanceId && device.Product == slot.ProductId))
                continue;
            foreach (var device in available)
                if (ControllerInputMap.Supports(layout, device))
                    candidates.Add((index, device));
        }

        var owners = candidates.ToLookup(candidate => candidate.Device.Id);
        int paired = 0;
        foreach (var slot in candidates.GroupBy(candidate => candidate.Index))
        {
            if (slot.ToArray() is not [var match] || owners[match.Device.Id].Count() != 1)
                continue;
            plan.Devices[match.Index] = plan.Devices[match.Index] with
            {
                InstanceId = match.Device.Id,
                ProductId = match.Device.Product
            };
            paired++;
        }
        return paired;
    }

    public static (int Verified, int Updated) Apply(BindingPlan plan, string slot, string primaryLayer,
        IReadOnlyDictionary<ControlAddress, InputSignal> previous, Dictionary<ControlAddress, InputSignal> discovered,
        out IReadOnlyDictionary<string, string> changedSources)
    {
        var sources = plan.NativeRuntime?.Values.SelectMany(settings =>
                settings.Profile.Routes.SelectMany(RuntimeStack.Sources).Concat(settings.Profile.Shifts.Select(shift => shift.Source)))
            .Where(source => source.DeviceSlot == slot).Select(source => source.Input).ToHashSet(StringComparer.Ordinal) ?? [];
        var addressedSources = (plan.NativeRuntime?.Values.SelectMany(settings => settings.ReservedOutputs.Select(item => item.Address)) ?? [])
            .Concat(plan.GremlinShifts?.Where(shift => shift.Behavior is not null).Select(shift => shift.Address) ?? []);
        foreach (var address in addressedSources.Where(address => address.Device == slot))
        {
            var physical = address.Layer == GremlinShiftSetting.Layer
                ? address with { Layer = primaryLayer } : address;
            if (previous.TryGetValue(physical, out var signal) && plan.UnlearnedSignal(physical) is null)
                sources.Add(signal.Token);
        }
        var owners = previous.Where(pair => sources.Contains(pair.Value.Token))
            .ToLookup(pair => pair.Value.Token, pair => pair.Key, StringComparer.Ordinal);
        Dictionary<string, string> replacements;
        while (true)
        {
            replacements = new(StringComparer.Ordinal);
            var conflicts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in owners)
            {
                string[] targets = group.Select(address => discovered.GetValueOrDefault(address)?.Token ?? group.Key)
                    .Distinct(StringComparer.Ordinal).ToArray();
                if (targets.Length > 1)
                    conflicts.Add(group.Key);
                else if (targets[0] != group.Key)
                    replacements.Add(group.Key, targets[0]);
            }
            foreach (var shared in replacements.ToLookup(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal))
                if (shared.Count() > 1 || sources.Contains(shared.Key) && !replacements.ContainsKey(shared.Key))
                    conflicts.UnionWith(shared);
            if (conflicts.Count == 0)
                break;
            foreach (string input in conflicts)
                foreach (var address in owners[input])
                    if (discovered.TryGetValue(address, out var signal) && signal.Token != input)
                        discovered.Remove(address);
        }

        if (plan.NativeRuntime is { } runtime && replacements.Count > 0)
            foreach (string scope in runtime.Keys.ToArray())
            {
                var settings = runtime[scope];
                var profile = settings.Profile;
                runtime[scope] = settings with { Profile = profile with
                {
                    Routes = profile.Routes.Select(RebindRoute).ToArray(),
                    Shifts = profile.Shifts.Select(shift => shift with { Source = RebindSource(shift.Source) }).ToArray()
                }};
            }

        int updated = 0;
        foreach (var (address, signal) in discovered)
        {
            if (plan.GetPhysicalSignal(address) == signal)
                continue;
            plan.Remember(address, signal);
            updated++;
        }
        changedSources = replacements;
        return (discovered.Count, updated);

        RuntimeSource RebindSource(RuntimeSource source) =>
            source.DeviceSlot == slot && replacements.TryGetValue(source.Input, out string? input)
                ? source with { Input = input } : source;

        RuntimeRoute RebindRoute(RuntimeRoute route) => route with
        {
            Source = RebindSource(route.Source),
            Secondary = route.Secondary is { } source ? RebindSource(source) : null,
            Stack = route.Stack.Count == 0 ? route.Stack : route.Stack.Select(RebindStep).ToArray()
        };

        RuntimeStackStep RebindStep(RuntimeStackStep step) => step with
        {
            Transform = RebindRoute(step.Transform),
            SecondaryBranch = step.SecondaryBranch.Count == 0 ? step.SecondaryBranch : step.SecondaryBranch.Select(RebindStep).ToArray()
        };
    }

    public static bool IsAwaitingInput(BindingPlan plan, RuntimeSource source) =>
        InputSignal.Parse(source.Input)?.IsButtonOffPosition == true ||
        (plan.UnlearnedControls?.Any(item => item.Address.Device == source.DeviceSlot && item.Token == source.Input) == true &&
         !plan.Learned.Any(item => item.Address.Device == source.DeviceSlot && item.Token == source.Input));
}
