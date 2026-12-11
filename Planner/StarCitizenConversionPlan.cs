using System.IO;
using VisualControlsBinder.Games;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder.Planner;

internal sealed record StarCitizenConversionPlan(BindingPlan Plan,
    IReadOnlyDictionary<(int Slot, string Token), GremlinOutput> Outputs, IReadOnlyDictionary<int, int> GameSlots)
{
    public static StarCitizenConversionPlan Create(BindingPlan original, GameTarget game, StarCitizenVJoyConversion source,
        IReadOnlyDictionary<int, string> physicalSlots, IReadOnlyDictionary<string, NativeDevicePair> newPairings,
        IReadOnlyDictionary<string, string> newDeviceNames, IReadOnlyList<DriverVJoyDevice> installed,
        RuntimeProfile? effectiveProfile = null)
    {
        var settings = original.NativeSettings(game.Id);
        settings = settings with { Profile = effectiveProfile ?? settings.Profile };
        var retained = ExistingRoutes(source, settings);
        var routes = retained.Routes.ToList();
        var outputs = retained.Outputs;
        var baseProfile = routes.Count == 0 ? new RuntimeProfile() : settings.Profile;
        var existingOutputs = routes.SelectMany(RuntimeStack.Outputs)
            .Where(output => output.Kind != RuntimeOutputKind.Keyboard).ToArray();
        var devices = existingOutputs.GroupBy(output => output.DeviceId).Select(group =>
        {
            var configured = settings.VirtualDevices.FirstOrDefault(device => device.Id == group.Key) ??
                installed.FirstOrDefault(device => device.Id == group.Key);
            return DeviceFor(group.Key, group, configured);
        }).ToList();

        var configuredDevices = installed.Concat(settings.VirtualDevices).DistinctBy(device => device.Id).ToDictionary(device => device.Id);
        var retainedIds = devices.Select(device => device.Id).ToHashSet();
        var freeIds = new Queue<int>(Enumerable.Range(1, 16).Where(id => !retainedIds.Contains(id))
            .OrderBy(configuredDevices.ContainsKey).ThenBy(id => id));
        // Star Citizen stores axis calibration by product GUID, which is shared by all vJoy devices.
        var occupiedAxes = existingOutputs.Where(output => output.Kind == RuntimeOutputKind.Axis)
            .Select(output => output.Index).ToHashSet();
        foreach (var joystick in source.PhysicalBindings.GroupBy(binding => binding.Slot).OrderBy(group => group.Key))
        {
            string controller = physicalSlots[joystick.Key];
            var inputs = joystick.Select(binding => binding.Signal).Distinct().ToArray();
            int id = TakeDevice();
            var deviceOutputs = new List<RuntimeOutput>();
            var freeButtons = new Queue<int>(Enumerable.Range(1, 128)
                .Except(inputs.Where(input => input.Kind == "button").Select(input => input.Index)));
            var freeAxes = Enumerable.Range(1, 8).ToHashSet();

            foreach (var signal in inputs.OrderBy(input => input.Kind == "hat"))
            {
                if (signal.Kind == "hat" && freeButtons.Count == 0)
                {
                    devices.Add(DeviceFor(id, deviceOutputs, configuredDevices.GetValueOrDefault(id)));
                    id = TakeDevice();
                    deviceOutputs.Clear();
                    freeButtons = new Queue<int>(Enumerable.Range(1, 128));
                }
                var kind = signal.Kind == "axis" ? RuntimeOutputKind.Axis : RuntimeOutputKind.Button;
                int index = signal.Kind switch
                {
                    "axis" => freeAxes.OrderBy(axis => occupiedAxes.Contains(axis))
                        .ThenBy(axis => axis != signal.Index).ThenBy(axis => axis).First(),
                    "hat" => freeButtons.Dequeue(),
                    _ => signal.Index
                };
                if (kind == RuntimeOutputKind.Axis)
                {
                    freeAxes.Remove(index);
                    occupiedAxes.Add(index);
                }
                var output = new RuntimeOutput(id, kind, index);
                deviceOutputs.Add(output);
                outputs.Add((joystick.Key, signal.Token), new GremlinOutput(id, kind == RuntimeOutputKind.Axis ? "axis" : "button", index));
                routes.Add(new RuntimeRoute(new RuntimeSource(controller, signal.Token), RuntimeRouteKind.PassThrough, output));
            }
            devices.Add(DeviceFor(id, deviceOutputs, configuredDevices.GetValueOrDefault(id)));
        }

        var profile = baseProfile with { Routes = routes };
        _ = new RuntimeEvaluator(profile);
        var usedSlots = routes.SelectMany(RuntimeStack.Sources).Select(input => input.DeviceSlot)
            .Concat(profile.Shifts.Select(shift => shift.Source.DeviceSlot)).ToHashSet(StringComparer.Ordinal);
        var layouts = original.Devices.Select(device => newPairings.TryGetValue(device.Id, out var pair)
            ? device with { InstanceId = pair.InstanceId, ProductId = pair.ProductId } : device).ToList();
        var layoutIds = layouts.Select(device => device.Id).ToHashSet(StringComparer.Ordinal);
        var gameSlots = devices.OrderBy(device => device.Id).Select((device, index) => (device.Id, Slot: index + 1))
            .ToDictionary(pair => pair.Id, pair => pair.Slot);
        var plan = new BindingPlan
        {
            Devices = layouts,
            Learned = [.. original.Learned],
            CustomActions = [.. original.CustomActions],
            GameFolders = new(original.GameFolders, StringComparer.Ordinal),
            OutputModes = new(StringComparer.Ordinal) { [game.Id] = OutputMode.VcpNative }
        };
        plan.SetNativeSettings(game.Id, new NativePlanSettings
        {
            Profile = profile,
            VirtualDevices = devices.OrderBy(device => device.Id).ToArray(),
            VJoyEnabled = true,
            StarCitizenVJoySlots = gameSlots,
            ExtraDevices = usedSlots.Where(slot => !layoutIds.Contains(slot)).ToDictionary(slot => slot,
                slot => newDeviceNames.GetValueOrDefault(slot) ?? settings.ExtraDevices.GetValueOrDefault(slot) ?? slot, StringComparer.Ordinal),
            ExtraPairings = usedSlots.Where(slot => !layoutIds.Contains(slot) &&
                    (newPairings.ContainsKey(slot) || settings.ExtraPairings.ContainsKey(slot)))
                .ToDictionary(slot => slot, slot => newPairings.GetValueOrDefault(slot) ?? settings.ExtraPairings[slot], StringComparer.Ordinal),
            HiddenSlots = usedSlots.Order(StringComparer.Ordinal).ToArray(),
            GameExecutable = settings.GameExecutable
        });
        return new StarCitizenConversionPlan(plan, outputs, gameSlots);

        int TakeDevice() => freeIds.TryDequeue(out int id) ? id : throw new InvalidOperationException(
            "The conversion needs more free vJoy device IDs. Free an unused vJoy device in vJoy Settings and try again.");
    }

    private static (IReadOnlyList<RuntimeRoute> Routes, Dictionary<(int Slot, string Token), GremlinOutput> Outputs)
        ExistingRoutes(StarCitizenVJoyConversion source, NativePlanSettings settings)
    {
        var outputs = new Dictionary<(int, string), GremlinOutput>();
        var retained = new HashSet<RuntimeRoute>();
        var routed = settings.Profile.Routes.SelectMany(route => RuntimeStack.Outputs(route)
            .Where(output => output.Kind is RuntimeOutputKind.Axis or RuntimeOutputKind.Button)
            .Select(output => (Route: route, Output: output))).ToLookup(pair => pair.Output.DeviceId);
        var used = new HashSet<int>();
        foreach (var joystick in source.ExistingVirtualBindings.GroupBy(binding => binding.Slot))
        {
            var signals = joystick.Select(binding => binding.Signal).Distinct().ToArray();
            var compatible = routed.Where(group => !used.Contains(group.Key) &&
                signals.All(signal => group.Any(pair => Matches(pair.Output, signal)))).ToArray();
            var chosen = compatible.FirstOrDefault(group => settings.StarCitizenVJoySlots?.GetValueOrDefault(group.Key) == joystick.Key)
                ?? (compatible is [var only] ? only : null);
            if (chosen is null)
                throw new InvalidOperationException($"Joystick {joystick.Key} already uses vJoy in this file. " +
                    "Open a plan with routes for those vJoy inputs or choose an export made with physical controllers.");
            used.Add(chosen.Key);
            foreach (var signal in signals)
            {
                outputs.Add((joystick.Key, signal.Token), new GremlinOutput(chosen.Key, signal.Kind, signal.Index));
                foreach (var pair in chosen.Where(pair => Matches(pair.Output, signal)))
                    retained.Add(pair.Route);
            }
        }
        return (settings.Profile.Routes.Where(retained.Contains).ToArray(), outputs);

        static bool Matches(RuntimeOutput output, InputSignal signal) => output.Index == signal.Index &&
            (output.Kind == RuntimeOutputKind.Axis && signal.Kind == "axis" ||
             output.Kind == RuntimeOutputKind.Button && signal.Kind == "button");
    }

    private static DriverVJoyDevice DeviceFor(int id, IEnumerable<RuntimeOutput> outputs, DriverVJoyDevice? existing = null)
    {
        var used = outputs.ToLookup(output => output.Kind, output => output.Index);
        var axes = used[RuntimeOutputKind.Axis].Concat(existing?.Axes ?? []).Distinct().Order().ToArray();
        int buttons = Math.Max(existing?.Buttons ?? 0, used[RuntimeOutputKind.Button].DefaultIfEmpty(0).Max());
        int hats = Math.Max(existing?.Hats ?? 0, used[RuntimeOutputKind.Hat].DefaultIfEmpty(0).Max());
        return new DriverVJoyDevice(id, buttons, axes, hats, existing?.ContinuousHats ?? false, existing?.ForceFeedbackEffects);
    }

    public StarCitizenConversionPlan SizeForPlan(GameTarget game, IEnumerable<VJoyPhysicalInput> controls,
        IReadOnlyList<DriverVJoyDevice> installed)
    {
        var settings = Plan.NativeSettings(game.Id);
        var sizing = VJoyInputMap.Plan(controls, settings, installed, settings.VirtualDevices.Min(device => device.Id), 128);
        if (sizing.Unmapped.Count > 0)
            throw new InvalidOperationException($"The plan needs more vJoy capacity for {sizing.Unmapped.Count} controls. vJoy supports up to 16 devices with 8 axes and 128 buttons each.");
        var slots = sizing.VirtualDevices.OrderBy(device => device.Id).Select((device, index) => (device.Id, Slot: index + 1))
            .ToDictionary(pair => pair.Id, pair => pair.Slot);
        // Provision capacity for every planned control while routing only the controls in the source profile.
        Plan.SetNativeSettings(game.Id, settings with { VirtualDevices = sizing.VirtualDevices, StarCitizenVJoySlots = slots });
        return this with { GameSlots = slots };
    }

    public IReadOnlyList<NativeBindingWrite> PrepareWrites(StarCitizenVJoyConversion source, GameTarget game,
        string planPath, string profilePath)
    {
        if (!planPath.EndsWith(".vbind.json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Save the new plan with a .vbind.json extension.", nameof(planPath));
        var profile = source.CreateWrite(profilePath, Outputs, GameSlots);
        Plan.SourceProfiles[game.Id] = profile.Path;
        Plan.SetRoutedProfile(game.Id, "", profile.Path);
        BindingPlan.Normalize(Plan);
        return [profile, new NativeBindingWrite(planPath, null, Plan.ToBytes())];
    }
}
