using System.IO;
using System.Windows.Controls;
using VisualControlsBinder.Games;
using VisualControlsBinder.Planner;
using VisualControlsBinder.Inputs;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private bool _settingAircraft;
    private DcsModule? _aircraft;

    private async Task<IReadOnlyList<GameAction>> LoadFlightActions(GameTarget game, string folder, int request)
    {
        if (game.IsKerbal)
            return await LoadKerbalActions(game, folder, request);
        if (game.Kind == GameKind.CustomVJoy)
            return _plan.CustomActions.ToArray();
        if (game.ClassicEdition is { } edition)
            return await Task.Run(() => ClassicStarWarsGame.ReadActions(edition, folder));
        if (game.Kind == GameKind.Dcs)
        {
            string? selected = _plan.Aircraft.GetValueOrDefault(game.Id);
            var modules = await Task.Run(() => DcsPlanningCatalog.Discover(folder, selected));
            if (request != _catalogRequest)
                return [];
            _settingAircraft = true;
            try
            {
                AircraftPicker.ItemsSource = modules;
                _aircraft = modules.FirstOrDefault(module => module.Id == _plan.Aircraft.GetValueOrDefault(game.Id))
                    ?? modules.FirstOrDefault(module => module.Id == "F-16C_50") ?? modules.FirstOrDefault();
                AircraftPicker.SelectedItem = _aircraft;
                if (_aircraft is null)
                    throw new InvalidOperationException("No aircraft input modules were found. Choose the DCS World install folder.");
            }
            finally { _settingAircraft = false; }
            var aircraft = _aircraft;
            var actions = await Task.Run(() => DcsPlanningCatalog.Load(aircraft));
            if (request != _catalogRequest)
                return [];
            return PlanningActionCatalog.Merge(actions, _plan.Edits.Where(edit => edit.Game == $"{game.Id}/{aircraft.Id}")
                .Select(edit => edit.Action));
        }

        if (game.Kind == GameKind.Il2)
            return await LoadIl2Actions(game, folder, request);
        var source = game.Kind switch
        {
            GameKind.WarThunder when UsesVirtualRoutes(game) => RoutedGameProfilePath(game),
            GameKind.Squadrons => SquadronsProfile(game),
            GameKind.Msfs2020 or GameKind.Msfs2024 or GameKind.CliffsOfDover => _plan.SourceProfiles.GetValueOrDefault(game.Id),
            GameKind.Discovered => FindAddedGame(game)?.BindingFile,
            _ => FlightProfilePath(game)
        };
        if (source is not null && game.Kind != GameKind.Discovered && !File.Exists(source))
            source = game.Kind == GameKind.Squadrons ? SquadronsGame.FindProfile() : null;
        return await Task.Run(() => GameProfiles.ReadActions(game.Kind, folder, source));
    }

    private async Task<IReadOnlyList<GameAction>> LoadKerbalActions(GameTarget game, string folder, int request)
    {
        var plan = _plan;
        var saved = plan.FileActions(game);
        string scope = ScopeOf(game);
        if (CustomActionOrigin(plan, scope) is not null)
            return saved;

        string? path = KerbalControlFiles.FindBindings(folder);
        IReadOnlyList<GameAction> actions = [];
        if (path is not null)
        {
            var imported = await Task.Run(() => BindingFileImport.Read(path, includeGuided: false));
            if (!IsCurrentGameRequest(plan, game, request))
                return [];
            actions = imported.Actions;
        }
        var bundled = PlanningActionCatalog.ForGame(game.Id);
        IReadOnlyList<GameAction> available = PlanningActionCatalog.Merge(actions,
            bundled.Count == 0 ? KerbalControlFiles.PlanningActions() : bundled);
        var (additions, renamed) = CustomActionList.Import(saved, available, rewired: false);
        plan.SetFileActions(game, saved.Select(action => renamed.GetValueOrDefault(action.Id, action)).Concat(additions).ToList());
        if (path is not null)
        {
            var executable = Path.Combine(folder, "KSP_x64.exe");
            ApplyCustomActionSource(game, new CustomActionSource(path, File.Exists(executable) ? executable : null),
                replace: false, rewiredSave: false, usesRewired: false);
        }
        return plan.FileActions(game);
    }

    private async void AircraftChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingAircraft || SelectedGame is not { } game)
            return;
        string? id = (game.Kind, AircraftPicker.SelectedItem) switch
        {
            (GameKind.Dcs, DcsModule module) => module.Id,
            (GameKind.Il2, Il2Aircraft plane) => plane.Id,
            _ => null
        };
        if (id is null || id == _plan.Aircraft.GetValueOrDefault(game.Id, ""))
            return;
        if (id.Length == 0)
            _plan.Aircraft.Remove(game.Id);
        else
            _plan.Aircraft[game.Id] = id;
        await LoadGame();
    }

    private string ActiveGameLabel(GameTarget game) => game.Kind switch
    {
        GameKind.Dcs when _aircraft is { } aircraft => $"DCS: {aircraft.Name}",
        GameKind.Il2 when !_il2Aircraft.IsGlobal => $"IL-2: {_il2Aircraft.Name}",
        _ => game.Name
    };

    private string ScopeOf(GameTarget game) => game.Kind switch
    {
        GameKind.Dcs => $"{game.Id}/{_aircraft?.Id ?? _plan.Aircraft.GetValueOrDefault(game.Id, "")}",
        GameKind.Il2 when _plan.Aircraft.GetValueOrDefault(game.Id) is { Length: > 0 } id => $"{game.Id}/{id}",
        _ => game.Id
    };

    private string? FlightProfilePath(GameTarget game, bool refreshWarThunder = false)
    {
        if (game.Kind == GameKind.Dcs)
            return _selectedDcsProfile?.Path;
        if (game.ClassicEdition is { } edition)
            return ClassicStarWarsGame.BindingPath(edition, GameFolder(game));
        var selected = _plan.SourceProfiles.GetValueOrDefault(ScopeOf(game));
        if (!string.IsNullOrWhiteSpace(selected))
            return selected;
        var folder = GameFolder(game);
        return game.Kind switch
        {
            GameKind.WarThunder when !refreshWarThunder && _profiles.WarThunderSource is { } source &&
                string.Equals(source.Folder, folder, StringComparison.OrdinalIgnoreCase) => source.Path,
            GameKind.WarThunder => GameProfiles.FindWarThunderProfile(folder),
            GameKind.Il2 => Il2SourcePath(game, folder),
            GameKind.Elite => EliteDangerousGame.FindProfile(folder),
            _ => null
        };
    }

    private static string FlightProfileFilter(GameKind kind) => kind switch
    {
        GameKind.Dcs => "DCS binding profile (*.diff.lua)|*.diff.lua",
            GameKind.CliffsOfDover => "Cliffs of Dover controls (*.ini)|*.ini",
        GameKind.WarThunder => "War Thunder control profile (*.blk)|*.blk",
        GameKind.Il2 => "IL-2 action file (*.actions)|*.actions",
        GameKind.Elite => "Elite Dangerous control profile (*.binds)|*.binds",
        _ => "All files|*.*"
    };

    private string? ExportFlightProfile(GameTarget game, IReadOnlyList<BindingEdit> edits)
    {
        return game.Kind switch
        {
            GameKind.Dcs => ExportDcs(game, edits),
            GameKind.Squadrons => ExportSquadrons(game, edits),
            GameKind.CliffsOfDover => ExportCliffs(game, edits),
            GameKind.Elite => ExportElite(game, edits),
            GameKind.WarThunder => ExportWarThunder(game, edits),
            GameKind.Il2 => ExportIl2(game, edits),
            GameKind.ClassicStarWars => ExportClassicStarWars(game, edits),
            _ => throw new InvalidOperationException($"Assign controls for {ActiveGameLabel(game)} in the game's controls menu.")
        };
    }

    private string? ExportWarThunder(GameTarget game, IReadOnlyList<BindingEdit> edits)
    {
        var path = FlightProfilePath(game, refreshWarThunder: true) ??
            throw new InvalidOperationException("Save controls in War Thunder or choose a controls .blk profile first.");
        var profile = WarThunderProfile.Load(path);
        foreach (var edit in edits)
        {
            var device = GetLayout(edit.Address.Device);
            var signal = edit.RemoveInput is { } removal && InputSignal.Parse(removal) is { } saved
                ? saved : RequireInput(device, edit.Address).Signal;
            var (vendor, product) = ControllerProductIds(device);
            var mapped = profile.FindDevice(vendor, product) ??
                throw new InvalidOperationException($"{device.Name}: save a War Thunder device map that identifies this controller exactly once.");
            var activation = EditActivation(game, edit);
            if (signal.Kind == "button" && edit.Action.Map == WarThunderAxisButtons.Map &&
                WarThunderAxisButtons.TryParse(edit.Action.Id, out string axisId, out var role))
                profile.ApplyAxisButton(axisId, role, mapped.NativeButton(signal.Index), edit.RemoveInput is not null,
                    activation == BindingActivation.Default ? BindingActivation.Tap : activation);
            else if (signal.Kind == "axis" && edit.Action.IsAxis)
                profile.ApplyAxis(edit.Action.Id, mapped, signal.Index, edit.RemoveInput is not null);
            else if (signal.Kind == "button" && !edit.Action.IsAxis)
                profile.ApplyButton(edit.Action.Id, mapped.NativeButton(signal.Index), activation, edit.RemoveInput is not null);
            else
                throw new InvalidOperationException($"{PhysicalLabel(device, edit.Address)}: choose a supported War Thunder button or axis.");
        }
        ApplyWarThunderAxisEdits(game, profile, viaVJoy: false);
        RequireLivePlanDevices(edits, game);
        profile.SaveChanges();
        return profile.IsMachineProfile ? "Updated the active War Thunder control settings."
            : $"Updated {Path.GetFileName(path)}. Import it in War Thunder Controls.";
    }

    private string? ExportElite(GameTarget game, IReadOnlyList<BindingEdit> edits)
    {
        var inputs = edits.Select(edit =>
        {
            var device = GetLayout(edit.Address.Device);
            var signal = edit.RemoveInput is { } removal && InputSignal.Parse(removal) is { } saved
                ? saved : RequireInput(device, edit.Address).Signal;
            var id = ProductGuid(device) ?? throw new InvalidOperationException($"{device.Name}: pair this layout with a Windows controller first.");
            return (edit.Action, id, signal, edit.RemoveInput is not null);
        }).ToArray();
        var export = PrepareEliteDeviceProfile(game, inputs);
        RequireLivePlanDevices(edits, game);
        NativeBindingWrites.Commit(export.Writes, export.EnsureClosed);
        return export.Writes.Count == 0 ? "The Elite Dangerous bindings already match the plan." : export.Details;
    }

    private RoutedGameExport PrepareEliteDeviceProfile(GameTarget game,
        IReadOnlyList<(GameAction Action, Guid Product, InputSignal Signal, bool Remove)> inputs)
    {
        string path = FlightProfilePath(game) ?? throw new InvalidOperationException("Choose an Elite Dangerous binding preset.");
        string? schemes = EliteDangerousGame.SchemeDirectory(GameFolder(game));
        bool stock = schemes is not null && string.Equals(Path.GetDirectoryName(path), schemes, StringComparison.OrdinalIgnoreCase);
        string directory = EliteDangerousGame.BindingsDirectory;
        bool currentEdition = schemes?.Contains("odyssey", StringComparison.OrdinalIgnoreCase) == true ||
            File.Exists(Path.Combine(directory, "StartPreset.4.start"));
        int major = currentEdition ? 4 : 3;
        string stockName = EliteDangerousGame.PresetFileName(path);
        string customName = $"VCP {stockName}";
        string custom = Path.Combine(directory, $"{customName}.{major}.0.binds");
        bool hasCustom = stock && File.Exists(custom);
        if (hasCustom)
            path = custom;
        var profile = EliteDangerousGame.LoadProfile(path);
        bool changed = false;
        foreach (var (action, product, signal, remove) in inputs)
            changed |= profile.Apply(action, EliteDeviceId(product), EliteDangerousGame.JoystickKey(signal.Kind, signal.Index, signal.Direction), remove).Changed;
        if (!stock)
            return DeviceProfileExport(changed ? [profile.ToWrite()] : [], profile.EnsureGameClosed) with { Details = $"Updated {Path.GetFileName(path)}." };

        var writes = new List<NativeBindingWrite>();
        if (changed)
            writes.Add(hasCustom ? profile.ToWrite() : profile.ToNewPreset(custom, major, 0));
        string selection = Path.Combine(directory, currentEdition ? "StartPreset.4.start" : "StartPreset.start");
        if ((changed || hasCustom) && inputs.Any(input => !input.Remove) &&
            EliteDangerousGame.PreparePresetSelection(selection, stockName, customName, currentEdition ? 4 : 1) is { } preset)
            writes.Add(preset);
        return DeviceProfileExport(writes, profile.EnsureGameClosed) with
        {
            Details = changed && !hasCustom ? $"Created {Path.GetFileName(custom)} in Elite Dangerous’s controls folder."
                : $"Updated {Path.GetFileName(custom)}."
        };
    }

    private static string EliteDeviceId(Guid id)
    {
        uint value = BitConverter.ToUInt32(id.ToByteArray());
        return $"{value & 0xffff:X4}{value >> 16:X4}";
    }
}
