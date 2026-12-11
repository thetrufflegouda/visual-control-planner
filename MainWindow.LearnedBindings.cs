using System.IO;
using System.Windows;
using Microsoft.Win32;
using VisualControlsBinder.Games;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private bool _learningGameBindings;

    private sealed record SampleAssignment(LearnedGameBindings.Assignment Assignment, string DeviceName, string Label)
    {
        public override string ToString() => $"{Assignment.Action.Name} · {Label}";
    }

    private bool IsLearnedBindingTarget(GameTarget game) => game.UsesFileActionCatalog &&
        NativeSettings(game).CustomBindingFile is not null && _plan.FileActions(game).Any(action => action.ConfigNodeId is not null);

    private static bool CanWriteConfigNodeBindings(GameTarget game, NativePlanSettings settings) =>
        game.IsKerbal || settings.LearnedBindings is { Count: > 0 };

    private async Task EditCustomBindingFiles(Window owner, GameTarget game)
    {
        const string choose = "Choose current binding file…";
        const string learn = "Learn game bindings…";
        var settings = NativeSettings(game);
        string? choice = ReviewWindow.Pick(owner, "Game binding location", new[] { choose, learn }, width: 570,
            describe: option => option == choose ? "Choose the current game save that VCP should read and update."
                : "Compare binding changes to learn how this game stores controller inputs.");
        if (choice == learn)
            await LearnCustomGameBindings(owner, game);
        else if (choice == choose && PickBindingSample(owner, "Choose the current game binding file", settings.CustomBindingFile) is { } path)
        {
            bool same = SameCustomGameFile(settings, settings.GameExecutable, path);
            var selected = same ? settings.LearnedBindings : null;
            if (!same && settings.LearnedBindings is { Count: > 0 } samples)
            {
                var profile = await Task.Run(() => BindingSaveSample.Read(path));
                string table = LearnedGameBindings.DeviceTableId(profile.Settings);
                if (profile.Settings.Controls.Count > 0)
                    selected = samples.Where(binding => binding.DeviceTable == table).ToArray();
            }
            if (NativeSettings(game) != settings || SelectedGame != game)
                return;
            SaveNativeSettings(game, settings with { CustomBindingFile = path, LearnedBindings = selected });
            await LoadGame();
        }
    }

    private async void LearnCustomGameBindings(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is { UsesFileActionCatalog: true } game)
            await LearnCustomGameBindings(this, game);
    }

    private async Task LearnCustomGameBindings(Window owner, GameTarget game)
    {
        if (_learningGameBindings || _startingNative || _exportInProgress)
            return;
        var plan = _plan;
        int request = _catalogRequest;
        var settings = NativeSettings(game);
        const string inGame = "Rebind in the game and save";
        const string compareFiles = "Choose a second binding file";
        string? mode = ReviewWindow.Pick(owner, "Learn game bindings", new[] { inGame, compareFiles }, width: 560,
            describe: option => option == inGame ? "Create a comparison by changing and saving an assignment in the game."
                : "Compare with a saved copy that already contains a different controller assignment.");
        if (mode is null)
            return;

        string? path = settings.CustomBindingFile;
        if (path is null || !File.Exists(path))
            path = PickBindingSample(owner, "Choose the current or default game binding file", path);
        if (path is null)
            return;

        _learningGameBindings = true;
        LearnGameBindingsButton.IsEnabled = false;
        try
        {
            var before = await Task.Run(() => BindingSaveSample.Read(path));
            if (_closed || !IsCurrentGameRequest(plan, game, request))
                return;
            bool routed = UsesVirtualRoutes(game);
            var edits = plan.Edits.Where(edit => edit.Game == ScopeOf(game) && edit.RemoveInput is null && EditForOutput(game, edit)).ToArray();
            var candidates = before.Settings.Controls.Count == 0 ? [] :
                CustomSampleAssignments(game, routed, edits, skipUnavailable: true).Where(item =>
                    item.Assignment.Action.ConfigNodeId is { } id && before.Settings.Controls.ContainsKey(id)).ToArray();
            SampleAssignment? chosen = null;
            string? afterPath;
            if (mode == inGame)
            {
                if (candidates.Length > 0)
                {
                    chosen = ReviewWindow.Pick(owner, "Choose the action to rebind in the game", candidates, width: 700);
                    if (chosen is null)
                        return;
                }
                string instruction = chosen is null ? "Change one joystick or axis assignment and save the controls." :
                    $"Bind {chosen.Assignment.Action.Name} to {chosen.Label} and save the controls.";
                if (chosen is not null && routed && _liveScope != ScopeOf(game))
                    throw new InvalidOperationException("Select Activate before testing vJoy input in the game, or compare a second binding file.");
                if (!ReviewWindow.Confirm(owner, "Save a sample binding", $"VCP has captured {Path.GetFileName(path)}. " +
                    $"Switch to the game. {instruction} Exit the game, then return here.", "Compare saved bindings"))
                    return;
                afterPath = path;
            }
            else
            {
                afterPath = PickBindingSample(owner, "Choose a binding file with different assignments", path);
                if (afterPath is null)
                    return;
                if (string.Equals(path, afterPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Choose a different file, or use Rebind in the game and save to compare the same file over time.");
            }

            var after = await Task.Run(() => BindingSaveSample.Read(afterPath));
            if (_closed || !IsCurrentGameRequest(plan, game, request))
                return;
            if (before.Bytes.AsSpan().SequenceEqual(after.Bytes))
                throw new InvalidDataException("The two binding saves are identical. Change an assignment and save it, or choose another copy.");

            var changes = LearnedGameBindings.Compare(before, after);
            var sampleCandidates = chosen is not null ? [chosen] : candidates.GroupBy(item => item.Assignment.Action.ConfigNodeId)
                .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
            var ready = new List<(SampleAssignment Sample, LearnedBinding Binding)>();
            foreach (var candidate in sampleCandidates.Where(item => changes.Any(change => change.Id == item.Assignment.Action.ConfigNodeId)))
            {
                try { ready.Add((candidate, LearnedGameBindings.Learn(before, after, candidate.Assignment, candidate.DeviceName))); }
                catch (InvalidDataException) when (chosen is null) { }
            }
            if (chosen is not null && ready.Count == 0)
                throw new InvalidDataException($"No game binding changed for {chosen.Assignment.Action.Name}.");

            var lines = changes.Count > 0 ? changes.Take(40).Select(change => change.ToString()).ToArray() :
                await Task.Run(() => BindingSaveDifferences.Describe(before, after));
            string details = string.Join(Environment.NewLine, lines);
            if (ready.Count == 0)
            {
                string message = before.Settings.Controls.Count == 0
                    ? "VCP found these file changes. This format can be compared but doesn't have a verified writer yet."
                    : "VCP found these file changes. Assign the changed action to the same controller input in your plan, then compare again to learn it.";
                ReviewWindow.Confirm(owner, "Binding file comparison", $"{message}\n\n{details}", "Done");
                return;
            }

            string inputs = string.Join(Environment.NewLine, ready.Take(40).Select(item => item.Sample.ToString()));
            bool needsCurrentFile = mode == compareFiles && ready.Any(item => item.Binding.DeviceTable != LearnedGameBindings.DeviceTableId(before.Settings));
            string location = routed ? "vJoy Settings → Game bindings" : "Game Files";
            string destination = needsCurrentFile ? $"\nThe sample uses a different controller layout. Choose the current game save in {location} before writing." : "";
            if (!ReviewWindow.Confirm(owner, "Review learned controller inputs", "Confirm these actions were saved using the inputs shown. " +
                "VCP will remember those inputs for Apply to game." + destination + "\n\n" + inputs + "\n\n" + details, "Learn these inputs"))
                return;
            if (_closed || !IsCurrentGameRequest(plan, game, request))
                return;
            var current = NativeSettings(game);
            if (!SameCustomGameFile(current, settings.GameExecutable, settings.CustomBindingFile))
                return;
            var previous = SameCustomGameFile(current, settings.GameExecutable, path) ? current.LearnedBindings ?? [] : [];
            var samples = ready.Select(item => item.Binding).GroupBy(binding => (binding.Input, binding.DeviceTable)).ToArray();
            if (samples.Any(group => group.Select(binding => (binding.Value, binding.Axis)).Distinct().Count() > 1))
                throw new InvalidDataException("The samples disagree about a controller input. Compare a save with a single changed action.");
            var learned = previous.Concat(samples.Select(group => group.First())).GroupBy(binding => (binding.Input, binding.DeviceTable))
                .Select(group => group.Last()).ToArray();
            SaveNativeSettings(game, current with { CustomBindingFile = path, LearnedBindings = learned });
            await LoadGame();
            ShowNativeMessage($"Learned {ready.Select(item => item.Binding.Input).Distinct().Count()} controller input(s)." +
                (needsCurrentFile ? $" Choose the current game save in {location} before writing." : " Use Apply to game to write the bindings."));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            if (!_closed && IsCurrentGameRequest(plan, game, request))
                ShowNativeMessage(error.Message);
        }
        finally
        {
            _learningGameBindings = false;
            LearnGameBindingsButton.IsEnabled = true;
        }
    }

    private static string? PickBindingSample(Window owner, string title, string? initial)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = "All files (*.*)|*.*", InitialDirectory = Path.GetDirectoryName(initial) ?? "" };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    private IReadOnlyList<SampleAssignment> CustomSampleAssignments(GameTarget game, bool routed, IReadOnlyList<BindingEdit> edits,
        bool skipUnavailable = false)
    {
        if (edits.Count == 0)
            return [];
        var actions = _plan.FileActions(game).ToDictionary(action => action.Id, StringComparer.Ordinal);
        var routes = (routed ? ProjectNativeRoutes(game, PlannedLayouts(), only: null) : [])
            .Where(route => route.Address is not null && route.Target.Output is not null).ToLookup(route => route.Address!);
        var virtualDevices = routed && routes.Count > 0 ? RewiredVJoyDevices.Read() : [];
        if (!routed)
            RefreshConnectedDevices();
        var assignments = new List<SampleAssignment>();
        foreach (var edit in edits)
        {
            var action = actions.GetValueOrDefault(edit.Action.Id, edit.Action);
            string kind = action.IsAxis ? "axis" : "button";
            SampleAssignment? sample = null;
            if (routed)
            {
                var outputs = routes[edit.Address].Select(route => route.Target.Output!).Where(output => output.Kind == kind).Distinct().ToArray();
                if (outputs is [var output] && virtualDevices.SingleOrDefault(device => device.Id == output.DeviceId) is { } device &&
                    (kind == "axis" ? device.Axes.Contains(output.InputId) : output.InputId <= device.Buttons))
                    sample = new(new(action, new(device.Instance, device.Id, kind, output.InputId)), "vJoy", output.ToString());
            }
            else
            {
                var layout = GetLayout(edit.Address.Device);
                if (edit.Address.Layer != GremlinShiftLayer && ConnectedDevice(layout) is { } device &&
                    KnownSignal(edit.Address, layout) is { } signal && signal.Kind == kind)
                    sample = new(new(action, new(device.Id, 0, kind, signal.Index)), device.Name, $"{layout.Name} · {signal}");
            }
            if (sample is not null)
                assignments.Add(sample);
            else if (!skipUnavailable)
                throw new InvalidOperationException($"Connect the controller and choose one available {kind} for {action.Name}.");
        }
        return assignments.Distinct().ToArray();
    }

    private Task<NativeBindingWrite?> PrepareLearnedGameBindings(GameTarget game, NativePlanSettings settings, bool routed,
        IReadOnlyList<BindingEdit>? edits = null)
    {
        if (settings.CustomBindingFile is not { } path || !CanWriteConfigNodeBindings(game, settings))
            throw new InvalidOperationException("Use Learn game bindings to compare a sample before writing this format.");
        if (settings.GameExecutable is not { } executable || !File.Exists(executable))
            throw new InvalidOperationException("Use Find game actions to choose the game executable before writing bindings.");
        var pending = edits ?? _plan.Edits.Where(edit => edit.Game == ScopeOf(game) && edit.RemoveInput is null && EditForOutput(game, edit)).ToArray();
        if (pending.Any(edit => edit.RemoveInput is not null))
            throw new InvalidOperationException("Clear existing native inputs in the game before writing this plan.");
        var samples = CustomSampleAssignments(game, routed, pending);
        if (samples.Count == 0)
            return Task.FromResult<NativeBindingWrite?>(null);
        var assignments = samples.Select(item => item.Assignment).ToArray();
        Func<ConfigNodeActionCatalog.Settings, BindingSampleInput, LearnedBinding?>? resolveNative = null;
        if (game.IsKerbal)
        {
            if (assignments.FirstOrDefault(assignment => assignment.Input is { Kind: "button", Number: > 20 }) is { } unsupported)
                throw new InvalidOperationException($"Kerbal Space Program uses joystick buttons 1–20. Choose one of those buttons for {unsupported.Action.Name}.");
            var devices = GameVisibleControllers(game, (_input ??= new DirectInputReader()).Enumerate());
            var virtualLayouts = routed && devices.Count(IsVJoy) == 1 ? RewiredVJoyDevices.Read() : [];
            var names = samples.ToLookup(sample => sample.Assignment.Input, sample => sample.DeviceName);
            resolveNative = (gameSettings, input) =>
            {
                var layout = virtualLayouts.SingleOrDefault(device => device.Id == input.VirtualDevice && device.Instance == input.Device);
                if (routed && layout is null)
                    return null;
                string name = names[input].First();
                if (!routed && devices.Count(device => device.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) != 1)
                    return null;
                bool standardAxes = layout is not null && layout.Axes.SetEquals(Enumerable.Range(1, layout.Axes.Count));
                return KerbalControlFiles.NativeBinding(gameSettings, input, name, devices.Count, standardAxes);
            };
        }
        return Task.Run(() => LearnedGameBindings.Prepare(path, settings.LearnedBindings ?? [], assignments, resolveNative));
    }

    private async Task<string?> ExportLearnedGameBindings(GameTarget game, bool routed, IReadOnlyList<BindingEdit>? edits = null)
    {
        var plan = _plan;
        int request = _catalogRequest;
        var settings = NativeSettings(game);
        var write = await PrepareLearnedGameBindings(game, settings, routed, edits);
        if (_closed || !IsCurrentGameRequest(plan, game, request) || NativeSettings(game) != settings)
            return null;
        if (write is not null)
            NativeBindingWrites.Commit([write], () => EnsureNativeGameClosed(settings.GameExecutable));
        return write is null ? "No binding changes to write." : $"Updated {Path.GetFileName(write.Path)}.";
    }
}
