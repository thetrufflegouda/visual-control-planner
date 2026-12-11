using System.Globalization;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using SharpGen.Runtime;
using VisualControlsBinder.Games;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private readonly Dictionary<Guid, IReadOnlyDictionary<string, RewiredPhysicalInput>> _rewiredInputLayouts = [];

    private bool IsRewiredTarget(GameTarget game) => game.Kind == GameKind.CustomVJoy && NativeSettings(game).CustomBindingFile is null &&
        (_plan.GetRoutedProfile(ScopeOf(game), "") is not null || _plan.CustomActions.Any(action => action.Rewired is not null) ||
         DiscoveredGameCatalog.HasRewiredData(NativeSettings(game).GameExecutable));

    private sealed record RewiredExport(string Path, string Executable, NativeBindingWrite? Write, BindingEdit[] Journal);

    private async Task EditRewiredGameFiles(Window owner, GameTarget game)
    {
        const string chooseFile = "Choose game binding file…";
        const string chooseExecutable = "Choose game executable…";
        var settings = NativeSettings(game);
        bool direct = OutputFor(game) == OutputMode.DirectToGame;
        var choice = ReviewWindow.Pick(owner, "Game binding location", new[] { chooseFile, chooseExecutable },
            width: 580, describe: action => action == chooseFile
                ? "Choose the saved controls VCP reads and updates for this game."
                : "Choose the game’s program so VCP can look up its controls and device layout.");
        if (choice == chooseFile)
            PickRewiredBindingFile(owner, game);
        else if (choice == chooseExecutable)
        {
            var dialog = new OpenFileDialog { Title = "Choose the game executable", Filter = "Windows application (*.exe)|*.exe" };
            if (dialog.ShowDialog(owner) == true)
                SaveNativeSettings(game, settings with { GameExecutable = dialog.FileName });
        }
        if (direct && choice is not null)
            await LoadGame();
        UpdateNativePlayButton();
    }

    private string? PickRewiredBindingFile(Window owner, GameTarget game)
    {
        var current = _plan.GetRoutedProfile(ScopeOf(game), "");
        var dialog = new OpenFileDialog
        {
            Title = "Choose a game save with Rewired controller bindings",
            Filter = "All files (*.*)|*.*",
            InitialDirectory = current is not null ? Path.GetDirectoryName(current) ?? "" : ""
        };
        if (dialog.ShowDialog(owner) != true)
            return null;
        if (!BindingFileImport.Read(dialog.FileName).IsRewired)
            throw new InvalidDataException("This file doesn't contain readable Rewired controller bindings.");
        _plan.SetRoutedProfile(ScopeOf(game), "", dialog.FileName);
        RefreshNativePlay();
        UpdateNativePlayButton();
        return dialog.FileName;
    }

    private async void WriteCustomGameBindings(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is not { } game || !CanConfigureVJoyGameBindings(game) || _exportInProgress || _startingNative || _learningGameBindings)
            return;
        if (SupportsRoutedGameBindings(game))
        {
            await WriteRoutedGameBindings(game);
            return;
        }
        if (IsRewiredTarget(game))
        {
            await WriteRewiredBindings(this, game);
            return;
        }
        if (!CanWriteConfigNodeBindings(game, NativeSettings(game)))
        {
            await LearnCustomGameBindings(this, game);
            return;
        }
        _exportInProgress = true;
        UpdateNativePlayButton();
        try
        {
            if (await ExportLearnedGameBindings(game, routed: true) is { } message)
                ShowNativeMessage(message);
        }
        catch (Exception error) { ShowNativeMessage(error.Message); }
        finally
        {
            _exportInProgress = false;
            UpdateNativePlayButton();
        }
    }

    private async Task WriteRewiredBindings(Window owner, GameTarget game)
    {
        if (_startingNative || _exportInProgress)
            return;
        var plan = _plan;
        int request = _catalogRequest;
        string scope = ScopeOf(game);
        _exportInProgress = true;
        UpdateNativePlayButton();
        try
        {
            var settings = NativeSettings(game);
            var path = await FindRewiredBindingPath(game, settings);
            if (_closed || !IsCurrentGameRequest(plan, game, request))
                return;
            path ??= PickRewiredBindingFile(owner, game);
            if (path is null)
                return;
            var export = await PrepareRewiredExport(game, settings, path);
            if (export is null)
            {
                ShowNativeMessage("Assign a game action to a vJoy output before writing bindings.");
                return;
            }
            if (_closed || !IsCurrentGameRequest(plan, game, request))
                return;
            CommitRewiredExport(scope, export);
            ShowNativeMessage(export.Write is null ? "The game bindings already match the plan." : $"Updated {Path.GetFileName(export.Path)}.");
        }
        catch (Exception error) { ShowNativeMessage(error.Message); }
        finally
        {
            _exportInProgress = false;
            UpdateNativePlayButton();
        }
    }

    private async Task<string?> FindRewiredBindingPath(GameTarget game, NativePlanSettings settings)
    {
        if (_plan.GetRoutedProfile(ScopeOf(game), "") is { } selected)
            return selected;
        if (settings.GameExecutable is not { } exe || !File.Exists(exe))
            return null;
        return await Task.Run(() => DiscoveredGameCatalog.FindNearExecutable(exe, rewiredBindingsOnly: true)
            .Select(candidate => candidate.Path).Take(2).ToArray()) is [var path] ? path : null;
    }

    private async Task<RewiredExport?> PrepareRewiredExport(GameTarget game, NativePlanSettings settings, string path)
    {
        string scope = ScopeOf(game);
        var previous = settings.GameBindings.Where(edit => edit.Action.Rewired is not null).ToArray();
        var assignments = _plan.Edits.Where(edit => edit.Game == scope && edit.RemoveInput is null).ToArray();
        if (assignments.Length == 0 && previous.Length == 0)
            return null;
        var definitions = _plan.CustomActions.ToDictionary(action => action.Id, StringComparer.Ordinal);
        var routes = ProjectNativeRoutes(game, PlannedLayouts(), only: null)
            .Where(route => route.Address is not null && route.Target.Output is not null)
            .ToLookup(route => route.Address!);
        var staged = new List<(BindingEdit Edit, GameAction Action, GremlinOutput Output)>();
        foreach (var edit in assignments)
        {
            var action = definitions.GetValueOrDefault(edit.Action.Id, edit.Action);
            string kind = action.IsAxis ? "axis" : "button";
            var outputs = routes[edit.Address].Select(route => route.Target.Output!).Where(output => output.Kind == kind).Distinct().ToArray();
            if (outputs is not [var output])
                throw new InvalidOperationException($"Choose one vJoy {kind} for {action.Name} before writing bindings.");
            staged.Add((edit, action, output));
        }
        if (!File.Exists(path))
            throw new FileNotFoundException("Choose the current game binding file in vJoy Settings → Game bindings.", path);
        return await Task.Run(() => BuildRewiredExport(path, settings.GameExecutable, staged, previous));
    }

    private static RewiredExport BuildRewiredExport(string path, string? executable,
        IReadOnlyList<(BindingEdit Edit, GameAction Action, GremlinOutput Output)> staged, IReadOnlyList<BindingEdit> previous)
    {
        var (engine, gameExecutable) = ReadRewiredCatalog(path, executable);
        var journal = staged.Select(item =>
        {
            var address = RequireRewiredAddress(engine, item.Action);
            return item.Edit with
            {
                Action = item.Action with { Rewired = address }, ViaVJoy = true, RoutedOutput = item.Output, RoutedProfile = path
            };
        }).ToArray();
        var before = previous.Where(edit => string.Equals(edit.RoutedProfile, path, StringComparison.OrdinalIgnoreCase)).Select(AsAssignment).ToArray();
        var after = journal.Select(AsAssignment).ToArray();
        var writer = new RewiredBindings(path, engine, RewiredVJoyDevices.Read());
        return new RewiredExport(path, gameExecutable, writer.Prepare(after, before), journal);

        static RewiredVJoyAssignment AsAssignment(BindingEdit edit) =>
            new(edit.Action.Rewired!, edit.Action.Name, edit.RoutedOutput!);
    }

    private async Task<string?> ExportRewiredPhysical(GameTarget game, IReadOnlyList<BindingEdit> edits)
    {
        var plan = _plan;
        int request = _catalogRequest;
        var settings = NativeSettings(game);
        var staged = edits.Select(edit =>
        {
            if (edit.Address.Layer == GremlinShiftLayer)
                throw new InvalidOperationException("Use vJoy for software shift assignments.");
            var layout = GetLayout(edit.Address.Device);
            var device = ConnectedDevice(layout) ?? throw new InvalidOperationException($"Connect {layout.Name} before writing its bindings.");
            var signal = edit.RemoveInput is { } removed ? InputSignal.Parse(removed) : RequireInput(layout, edit.Address).Signal;
            var native = signal is not null ? TryRewiredPhysicalInput(device, signal) : null;
            if (native is null)
                throw new InvalidOperationException($"VCP couldn't verify the game's physical input numbering for {edit.Action.Name}. Use a standard axis or button, or route it through vJoy.");
            return (edit.Action, Input: native, Remove: edit.RemoveInput is not null);
        }).ToArray();
        var path = await FindRewiredBindingPath(game, settings);
        if (_closed || !IsCurrentGameRequest(plan, game, request))
            return null;
        path ??= PickRewiredBindingFile(this, game);
        if (path is null)
            return null;
        var (write, executable) = await Task.Run(() =>
        {
            var (catalog, exe) = ReadRewiredCatalog(path, settings.GameExecutable);
            var assignments = staged.Select(item =>
            {
                if (!item.Remove && (item.Input.Kind == "axis") != item.Action.IsAxis)
                    throw new InvalidOperationException($"{item.Action.Name} needs a physical {(item.Action.IsAxis ? "axis" : "button")}.");
                return new RewiredPhysicalAssignment(RequireRewiredAddress(catalog, item.Action), item.Input, item.Remove);
            }).ToArray();
            return (new RewiredBindings(path, catalog, []).PreparePhysical(assignments), exe);
        });
        if (_closed || !IsCurrentGameRequest(plan, game, request))
            return null;
        if (write is not null)
            NativeBindingWrites.Commit([write], () => EnsureNativeGameClosed(executable));
        _plan.SetRoutedProfile(ScopeOf(game), "", path);
        return write is null ? "The game bindings already match the plan." : $"Updated {Path.GetFileName(path)}.";
    }

    private RewiredPhysicalInput? TryRewiredPhysicalInput(JoystickDevice device, InputSignal signal)
    {
        if (!_rewiredInputLayouts.TryGetValue(device.Id, out var controls))
        {
            try { controls = _input?.RewiredInputs(device) ?? new Dictionary<string, RewiredPhysicalInput>(); }
            catch (SharpGenException) { controls = new Dictionary<string, RewiredPhysicalInput>(); }
            _rewiredInputLayouts[device.Id] = controls;
        }
        return controls.GetValueOrDefault(signal.Token);
    }

    private static (UnityActionCatalog.Catalog Catalog, string Executable) ReadRewiredCatalog(string path, string? executable)
    {
        var bindings = BindingFileImport.Read(path);
        if (!bindings.IsRewired)
            throw new InvalidDataException("Choose a save containing Rewired controller bindings.");
        executable = DiscoveredGameCatalog.RewiredExecutableForSave(path, executable);
        if (executable is null || !File.Exists(executable))
            throw new InvalidOperationException("Choose the game executable in Game bindings so VCP can read its controller layout.");
        var mapped = bindings.Tables.FirstOrDefault()?.Rows.Select(row => row["Action ID"]).ToHashSet(StringComparer.Ordinal) ?? [];
        UnityActionCatalog.Catalog? engine = null;
        int best = -1;
        foreach (var catalog in UnityActionCatalog.FindRewired(Path.GetDirectoryName(executable)!, Path.GetFileNameWithoutExtension(executable))
            .Where(catalog => catalog.RawInput is not null && catalog.Players.Count == 1))
        {
            int matches = catalog.Actions.Select(action => action.Id).Distinct(StringComparer.Ordinal).Count(mapped.Contains);
            if (matches > best)
            {
                best = matches;
                engine = catalog;
            }
            if (matches == mapped.Count)
                break;
        }
        if (engine is null)
            throw new InvalidDataException("The installed game didn't expose a supported Rewired Windows Raw Input layout.");
        return (engine, executable);
    }

    private static GameAction? FindRewiredAction(UnityActionCatalog.Catalog catalog, GameAction action)
    {
        var matches = catalog.Actions.Where(candidate => candidate.Rewired is not null && (action.Rewired is { } saved
            ? candidate.Rewired == (saved with { Slot = null })
            : (candidate.Name.Equals(action.Name, StringComparison.OrdinalIgnoreCase) &&
                candidate.Category.Equals(action.Category, StringComparison.OrdinalIgnoreCase) && candidate.IsAxis == action.IsAxis) ||
                action.Name == $"Action {candidate.Id}")).Take(2).ToArray();
        if (matches is not [var named])
            return null;
        if (action.Rewired?.Slot is not { } slot)
            return named;
        return !RewiredBindingSlots.IsValid(slot) || !slot.IsAxis && !named.IsAxis ? null :
            named with { IsAxis = slot.IsAxis, Rewired = named.Rewired! with { Slot = slot } };
    }

    private static RewiredActionAddress RequireRewiredAddress(UnityActionCatalog.Catalog catalog, GameAction action)
    {
        if (FindRewiredAction(catalog, action) is not { Rewired: { } address } named)
            throw new InvalidOperationException($"The game file doesn't identify {action.Name} uniquely. Re-import the actions from this game's binding file.");
        if (named.IsAxis != action.IsAxis)
            throw new InvalidOperationException($"{named.Name} uses a different input type in the game. Match its type in Custom actions.");
        return address;
    }

    private void CommitRewiredExport(string scope, RewiredExport export, Action? guard = null)
    {
        if (export.Write is { } write)
            NativeBindingWrites.Commit([write], () =>
            {
                guard?.Invoke();
                EnsureNativeGameClosed(export.Executable);
            });
        _plan.SetRoutedProfile(scope, "", export.Path);
        var settings = _plan.NativeSettings(scope);
        _plan.SetNativeSettings(scope, settings with { GameBindings = export.Journal, GameExecutable = settings.GameExecutable ?? export.Executable });
    }
}
