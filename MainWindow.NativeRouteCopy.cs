using System.IO;
using System.Windows;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder;

public partial class MainWindow
{
    internal RuntimeRoute? PasteNativeRoutes(Window owner, string slot, IReadOnlyList<RuntimeRoute> copied, RuntimeRoute? selected)
    {
        if (SelectedGame is not { } game || _startingNative || copied.Count == 0)
            return null;
        var names = NativeDeviceNames(game);
        if (!names.TryGetValue(slot, out var device))
            return null;

        var original = copied[0].Source;
        var inputs = CompatiblePasteInputs(original.Input)
            .Where(input => new RuntimeSource(slot, input) != original)
            .OrderByDescending(input => selected?.Source == new RuntimeSource(slot, input))
            .Select(input => new InputChoice(input)).ToArray();
        if (inputs.Length == 0 || ReviewWindow.Pick(owner, $"Paste settings to {device}", inputs, width: 570) is not { } choice)
            return null;

        var destination = new RuntimeSource(slot, choice.Token);
        var settings = NativeSettings(game);
        var profile = EffectiveNativeProfile(game);
        var modes = profile.Modes.Select(mode => mode.Name).Prepend(profile.BaseMode).Distinct().ToArray();
        string mode = selected?.Source == destination ? selected.Mode ?? profile.BaseMode
            : copied[0].Mode is { } copiedMode && modes.Contains(copiedMode) ? copiedMode : profile.BaseMode;
        var existing = settings.Profile.Routes.Where(route => route.Source == destination &&
            (route.Mode ?? profile.BaseMode) == mode).ToArray();
        List<RuntimeRoute> replacements = [];
        using var monitor = UseInputMonitor();

        for (int index = 0; index < copied.Count; index++)
        {
            var route = copied[index] with { Source = destination, Mode = mode };
            var originalOutputs = RuntimeStack.Outputs(route).ToArray();
            var targetOutputs = index < existing.Length ? RuntimeStack.Outputs(existing[index]).ToArray() : [];
            bool keepOutputs = originalOutputs.Select(output => output.Kind).SequenceEqual(targetOutputs.Select(output => output.Kind));
            if (keepOutputs)
                route = WithTerminalOutputs(route, targetOutputs);
            else
            {
                var configured = NativeStackEditor.Edit(owner, route, names, [mode], ReadNativeSnapshot);
                if (configured is null)
                    return null;
                route = configured;
            }
            replacements.Add(route);
        }

        if (existing.Length > 0)
        {
            var details = $"Apply the copied settings to {device} · {choice} in {mode}.";
            if (existing.Length != replacements.Count)
                details += $"\n\nReplaces {existing.Length} routes with {replacements.Count} copied routes.";
            if (!ReviewWindow.Confirm(owner, "Paste input settings", details, "Paste settings"))
                return null;
        }

        var routes = settings.Profile.Routes.Where(route => !existing.Contains(route)).Concat(replacements).ToArray();
        try
        {
            _ = new RuntimeEvaluator(profile with { Routes = routes });
            ApplyNativeEditorChanges(game, settings with { Profile = settings.Profile with { Routes = routes } });
            ShowNativeMessage($"Pasted settings to {device} · {choice}.");
            return replacements[0];
        }
        catch (InvalidDataException error)
        {
            ShowNativeMessage(error.Message);
            return null;
        }
    }

    private static IEnumerable<string> CompatiblePasteInputs(string input) => InputSignal.Parse(input)?.Kind switch
    {
        "axis" => Enumerable.Range(1, 8).Select(index => InputSignal.Axis(index).Token),
        "button" or "hat" => Enumerable.Range(1, 128).Select(index => InputSignal.Button(index).Token)
            .Concat(Enumerable.Range(1, 4).SelectMany(index => new[] { "up", "right", "down", "left" }
                .Select(direction => InputSignal.Hat(index, direction).Token))),
        _ => Enumerable.Range(1, 4).Select(index => $"hat{index}")
    };

    private static RuntimeRoute WithTerminalOutputs(RuntimeRoute route, IReadOnlyList<RuntimeOutput> outputs)
    {
        if (route.Stack.Count == 0)
            return route with { Output = outputs[0], SecondaryOutput = outputs.Count > 1 ? outputs[1] : null };

        int next = 0;
        var steps = ReplaceTerminals(route.Stack);
        return route with { Stack = steps, Output = steps[0].Transform.Output, SecondaryOutput = steps[0].Transform.SecondaryOutput };

        IReadOnlyList<RuntimeStackStep> ReplaceTerminals(IReadOnlyList<RuntimeStackStep> current)
        {
            var revised = new RuntimeStackStep[current.Count];
            for (int index = 0; index < current.Count; index++)
            {
                var step = current[index];
                var transform = step.Transform;
                if (index == current.Count - 1)
                    transform = transform with { Output = outputs[next++] };
                var branch = step.SecondaryBranch;
                if (branch.Count > 0)
                    branch = ReplaceTerminals(branch);
                else if (transform.SecondaryOutput is not null)
                    transform = transform with { SecondaryOutput = outputs[next++] };
                revised[index] = step with { Transform = transform, SecondaryBranch = branch };
            }
            return revised;
        }
    }

    private sealed record InputChoice(string Token)
    {
        public override string ToString() => InputSignal.Parse(Token)?.ToString() ?? $"POV {Token[3..]}";
    }
}
