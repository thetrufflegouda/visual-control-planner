using System.IO;
using System.Text;
using System.Windows;
using VisualControlsBinder.Games;
using VisualControlsBinder.Planner;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private async void ConvertStarCitizenProfile(GameTarget game, string sourcePath)
    {
        if (!CanChangeDirectGameFiles(game))
            return;
        var original = _plan;
        try
        {
            var source = await Task.Run(() => StarCitizenVJoyConversion.Read(sourcePath));
            if (!CanChangeDirectGameFiles(game) || !ReferenceEquals(_plan, original) ||
                !string.Equals(sourcePath, CurrentProfilePath(game), StringComparison.OrdinalIgnoreCase))
                return;
            if (source.Issues.Count > 0)
                throw new InvalidDataException(string.Join(Environment.NewLine, source.Issues));
            if (source.PhysicalBindings.Count == 0)
                throw new InvalidDataException("This profile has no physical joystick bindings to convert.");

            var (choices, pairings) = StarCitizenConversionDevices(game);
            if (choices.Count < source.PhysicalSlots.Count)
                throw new InvalidOperationException("Add the controllers used by this profile from Device library, or connect them and refresh devices, then retry.");
            var names = choices.ToDictionary(choice => choice.Choice.SlotId, choice => choice.Choice.DisplayName, StringComparer.Ordinal);
            var recommendations = new Dictionary<int, string>();
            foreach (var slot in source.PhysicalSlots)
            {
                if (slot.ProductGuid is not { } product || source.PhysicalSlots.Count(item => item.ProductGuid == product) != 1)
                    continue;
                var matches = choices.Where(choice => choice.Product == product).Take(2).ToArray();
                if (matches is [var only])
                    recommendations.Add(slot.Instance, only.Choice.SlotId);
            }
            var physicalSlots = StarCitizenSourceDevicesWindow.Choose(this, source.PhysicalSlots,
                choices.Select(choice => choice.Choice).ToArray(), recommendations);
            if (physicalSlots is null)
                return;

            var installed = DriverVJoyConfiguration.Read().Devices;
            var converted = StarCitizenConversionPlan.Create(original, game, source, physicalSlots, pairings, names, installed,
                source.ExistingVirtualBindings.Count == 0 ? null : EffectiveNativeProfile(game));
            converted = converted.SizeForPlan(game, AutoMapVJoyInputs(PlannedLayouts(), converted.Plan, includeGremlinModifier: true), installed);
            string stem = Path.GetFileNameWithoutExtension(sourcePath);
            string name = stem.StartsWith("layout_", StringComparison.OrdinalIgnoreCase) &&
                stem.EndsWith("_exported", StringComparison.OrdinalIgnoreCase) && stem.Length > 16
                ? stem[7..^9] : stem;
            string mappings = StarCitizenGame.MappingsDirectory(GameFolder(game));
            var profilePath = PickNewProfilePath("Save the new Star Citizen vJoy profile", "Star Citizen profile (*.xml)|*.xml",
                $"layout_{name}_vJoy_exported.xml", Directory.Exists(mappings) ? mappings : Path.GetDirectoryName(sourcePath) ?? "");
            if (profilePath is null || PickPlanSavePath("Save the new vJoy plan", $"{name}_vJoy.vbind.json", overwritePrompt: false) is not { } planPath)
                return;
            var writes = converted.PrepareWrites(source, game, planPath, profilePath);
            int bindings = source.PhysicalBindings.Count;
            var layouts = converted.Plan.NativeSettings(game.Id).VirtualDevices;
            var details = new StringBuilder().AppendLine($"Transfer {bindings} joystick bindings from {Path.GetFileName(sourcePath)}.").AppendLine()
                .AppendLine($"New plan · {planPath}").AppendLine($"New Star Citizen profile · {profilePath}")
                .AppendLine($"{layouts.Count} vJoy devices · {layouts.Sum(device => device.Axes.Count)} axes · {layouts.Sum(device => device.Buttons)} buttons")
                .AppendLine();
            foreach (var (slot, controller) in physicalSlots.OrderBy(pair => pair.Key))
            {
                var destinations = converted.Outputs.Where(pair => pair.Key.Slot == slot).Select(pair => pair.Value.DeviceId)
                    .Distinct().Order().Select(id => $"vJoy {id} (profile joystick {converted.GameSlots[id]})");
                details.AppendLine($"{names[controller]} → {string.Join(", ", destinations)}");
            }
            if (source.ExistingVirtualBindings.Count > 0)
            {
                details.AppendLine($"Retain {source.ExistingVirtualBindings.Count} existing vJoy bindings and their routes.");
                foreach (int id in source.ExistingVirtualBindings.Select(binding => converted.Outputs[(binding.Slot, binding.Signal.Token)].DeviceId)
                    .Distinct().Order())
                    details.AppendLine($"Existing vJoy {id} → profile joystick {converted.GameSlots[id]}");
            }
            foreach (var (id, slot) in converted.GameSlots.Where(pair => converted.Outputs.Values.All(output => output.DeviceId != pair.Key)))
                details.AppendLine($"Spare capacity · vJoy {id} → profile joystick {slot}");
            if (original.Edits.Any(edit => edit.Game == game.Id && !edit.ViaVJoy))
                details.AppendLine().AppendLine("This conversion reads the saved XML. Write to bindings first to include any pending direct assignments.");
            details.AppendLine().AppendLine("Activate the new plan before opening Star Citizen to apply its vJoy layouts and hide the source controllers. In Control Profiles, import the new XML and match each profile joystick to the listed vJoy device.");
            if (!ReviewWindow.Confirm(this, "Convert Star Citizen profile to vJoy", details.ToString(), "Save new plan and profile"))
                return;

            _exportInProgress = true;
            try { await Task.Run(() => NativeBindingWrites.Commit(writes, createBackups: false)); }
            finally { _exportInProgress = false; }
            Notify($"Saved {Path.GetFileName(planPath)} and {Path.GetFileName(profilePath)}. Open the new plan when ready.");
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Could not convert the Star Citizen profile", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private (IReadOnlyList<(StarCitizenSourceDeviceChoice Choice, Guid? Product)> Choices,
        IReadOnlyDictionary<string, NativeDevicePair> Pairings) StarCitizenConversionDevices(GameTarget game)
    {
        var settings = NativeSettings(game);
        var layouts = PlannedLayouts().Where(layout => !layout.GripOnly).ToArray();
        var choices = layouts.Select(layout => (Choice: new StarCitizenSourceDeviceChoice(layout.Id, layout.Name),
            Product: ProductGuid(layout))).ToList();
        choices.AddRange(settings.ExtraDevices.Where(pair => layouts.All(layout => layout.Id != pair.Key)).Select(pair =>
            (new StarCitizenSourceDeviceChoice(pair.Key, pair.Value), (Guid?)settings.ExtraPairings.GetValueOrDefault(pair.Key)?.ProductId)));
        var used = _plan.Devices.Select(device => device.InstanceId)
            .Concat(settings.ExtraPairings.Values.Select(pair => (Guid?)pair.InstanceId)).ToHashSet();
        var pairs = new Dictionary<string, NativeDevicePair>(StringComparer.Ordinal);
        foreach (var group in _connected.Where(device => !IsVJoy(device) && !used.Contains(device.Id)).GroupBy(device => device.Product))
        {
            var unpaired = layouts.Where(layout => _plan.Devices.Any(slot => slot.Id == layout.Id && slot.InstanceId is null) &&
                ProductGuid(layout) == group.Key).Take(2).ToArray();
            if (group.Take(2).ToArray() is [var device] && unpaired is [var layout])
            {
                pairs.Add(layout.Id, new NativeDevicePair(device.Id, device.Product));
                continue;
            }
            foreach (var connected in group)
            {
                string id = $"starcitizen-input-{connected.Id:N}";
                var choice = new StarCitizenSourceDeviceChoice(id, $"{connected.Name} · {connected.Id.ToString("N")[..8]}");
                choices.Add((choice, connected.Product));
                pairs.Add(id, new NativeDevicePair(connected.Id, connected.Product));
            }
        }
        return (choices, pairs);
    }
}
