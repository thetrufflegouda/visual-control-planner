using System.IO;
using VisualControlsBinder.Games;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private GameBindingWatch? _gameBindingWatch;
    private IReadOnlyDictionary<GremlinOutput, RoutedBindingRead> _lastGameBindings = new Dictionary<GremlinOutput, RoutedBindingRead>();
    private readonly Dictionary<GremlinOutput, GameBinding[]> _deviceBindings = [];

    private void StopGameBindingWatch()
    {
        _gameBindingWatch?.Dispose();
        _gameBindingWatch = null;
        _lastGameBindings = new Dictionary<GremlinOutput, RoutedBindingRead>();
        _deviceBindings.Clear();
        _lastDirectBindings.Clear();
        _readDcsDefaults.Clear();
        _watchedDcsSource = null;
        _watchedDcsActions.Clear();
    }

    private void TrackNewGameOutputs(GameTarget game)
    {
        if (_gameBindingWatch is null || SelectedGame != game || !UsesVirtualRoutes(game))
            return;
        try
        {
            // Keep the previous read for existing outputs. A save may still
            // be waiting for the file watcher when a new route is added.
            var previous = _lastGameBindings;
            _lastGameBindings = ReadGameSnapshot(game).ToDictionary(pair => pair.Key, pair =>
                previous.TryGetValue(pair.Key, out var known) && known.Status is null ? known : pair.Value);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException or
            UnauthorizedAccessException or SharpGen.Runtime.SharpGenException)
        {
            Notify($"Waiting for {game.Name} controller profiles. {error.Message}");
        }
    }

    private bool BindingRefreshBusy() =>
        _readingDiagramSources || _startingNative || _exportInProgress || _learningGameBindings || IsGuidedLearning || _capture is not null;

    private void WatchGameBindings(GameTarget game)
    {
        if (OutputFor(game) == OutputMode.Xbox) return;
        if (_closed || !IsLoaded)
            return;
        var plan = _plan;
        string scope = ScopeOf(game);
        int request = _catalogRequest;
        var watch = _gameBindingWatch = new GameBindingWatch(Dispatcher,
            () => RefreshGameBindings(plan, game, scope, request), BindingRefreshBusy);
        try
        {
            var folder = GameFolder(game);
            if (game.IsMsfs)
            {
                string? selected = plan.SourceProfiles.GetValueOrDefault(MsfsBindingProfileKey(game));
                var saves = MsfsGame.LocateSaves(folder, game.Kind == GameKind.Msfs2024,
                    MsfsCloudBindingWrites.ResolveSelection(selected));
                foreach (var account in saves.Accounts())
                    watch.Add(Path.Combine(account, "containers.index"));
                foreach (var profile in _profiles.Msfs.Where(profile => !profile.IsCloudSave))
                    watch.Add(profile.Path);
                foreach (string location in new[] { saves.Local, saves.Input }.OfType<string>())
                {
                    watch.Add(Path.Combine(location, "*.xml"));
                    watch.Add(Path.Combine(location, "*.inputprofile"));
                }
                foreach (string location in saves.Steam)
                    watch.Add(Path.Combine(location, "inputprofile_*"));
            }
            else if (game.Kind == GameKind.Dcs && _aircraft is { } module)
            {
                watch.Add(Path.Combine(DcsGame.SavedJoystickDirectory(module), "*.diff.lua"));
                foreach (var selected in plan.DcsProfiles?.Where(p => p.ModuleId == module.Id) ?? [])
                    watch.Add(selected.Path);
            }
            else
            {
                watch.Add(CurrentProfilePath(game));
                if (UsesVirtualRoutes(game))
                    watch.Add(RoutedGameProfilePath(game));
                if (game.IsSwg && _profiles.SwgCatalog is { } catalog)
                    foreach (var file in catalog.SourceFiles)
                        watch.Add(file);
                if (game.Kind == GameKind.Elite && !plan.SourceProfiles.ContainsKey(scope))
                {
                    watch.Add(Path.Combine(EliteDangerousGame.BindingsDirectory, "StartPreset*.start"));
                    watch.Add(Path.Combine(EliteDangerousGame.BindingsDirectory, "*.binds"));
                }
                if (game.Kind == GameKind.WarThunder && !plan.SourceProfiles.ContainsKey(scope) &&
                    plan.GetRoutedProfile(scope, "") is null)
                    watch.Add(Path.Combine(WarThunderGame.SavesDirectory, "last", "production", "machine.blk"));
                if (game.Kind == GameKind.Il2)
                {
                    if (CurrentProfilePath(game) is { } actions && Il2Game.NeedsCompanion(actions))
                        watch.Add(Il2Profile.CompanionPath(actions));
                    watch.Add(Path.Combine(Il2Game.BindingsDirectory(folder), "profiling.txt"));
                    watch.Add(Path.Combine(Il2Game.BindingsDirectory(folder), "devices.txt"));
                }
                if (game.UsesFileActionCatalog)
                    watch.Add(NativeSettings(game).CustomBindingFile ?? CustomActionOrigin(plan, scope)?.File);
            }
            _lastGameBindings = ReadGameSnapshot(game);
            if (!UsesVirtualRoutes(game))
                _lastDirectBindings = DirectSnapshot(game);
            // Capture a save that raced initial catalog loading before the watcher was attached.
            if (_profiles.RewiredOutputs != null || _profiles.LearnedOutputs != null || _profiles.LearnedPhysical != null)
                watch.RequestRead();
        }
        catch (Exception error)
        {
            Notify($"Could not monitor {game.Name} bindings. {error.Message}");
        }
    }

    private async Task<bool> RefreshGameBindings(BindingPlan plan, GameTarget game, string scope, int request)
    {
        bool Current() => !_closed && IsCurrentGameRequest(plan, game, request) && ScopeOf(game) == scope;
        if (!Current())
            return true;
        if (BindingRefreshBusy())
            return false;
        try
        {
            var previous = _lastGameBindings;
            if (game.UsesFileActionCatalog)
            {
                if (!IsRewiredTarget(game) && !IsLearnedBindingTarget(game))
                    return true;
                var profiles = await ReadCustomSave(game);
                if (!Current())
                    return true;
                if (BindingRefreshBusy() || profiles is null)
                    return false;
                _profiles = profiles;
                var current = ReadGameSnapshot(game);
                if (UsesVirtualRoutes(game) && previous.Count > 0 && current.Count == 0)
                    return false;
                _lastGameBindings = current;
            }
            else if (game.IsMsfs)
            {
                // The game also updates containers.index for unrelated settings.
                // Re-read just the controls, not the entire installed package catalog.
                string folder = GameFolder(game);
                string? selected = plan.SourceProfiles.GetValueOrDefault(MsfsBindingProfileKey(game));
                var catalog = _actions;
                var pending = game.Kind == GameKind.Msfs2024 ? _pendingMsfsSelection : null;
                var (profiles, additions, confirmed) = await Task.Run(() =>
                {
                    bool modern = game.Kind == GameKind.Msfs2024;
                    var saved = GameProfiles.ReadMsfsProfiles(folder, modern, selected);
                    var known = catalog.Select(a => (a.Map, a.Id)).ToHashSet();
                    var extra = saved.SelectMany(p => p.CatalogActions())
                        .Select(a => modern ? MsfsGame.SharedAction(a) : a)
                        .Where(a => known.Add((a.Map, a.Id))).ToArray();
                    return (saved.Where(p => p.IsShared).ToArray(), extra, pending?.IsConfirmed() == true);
                });
                if (!Current())
                    return true;
                if (BindingRefreshBusy())
                    return false;
                if (!IsContinuousMsfsSave(_profiles.Msfs, profiles))
                    return false;
                if (confirmed && ReferenceEquals(pending, _pendingMsfsSelection))
                {
                    _pendingMsfsSelection = null;
                    Notify("MSFS 2024 saved the plan’s controller preset selections.");
                }
                if (additions.Length > 0)
                {
                    _actions = PlanningActionCatalog.Merge(_actions, additions);
                    RenderActionList();
                }
                if (profiles.Length == _profiles.Msfs.Length && profiles.All(next =>
                    _profiles.Msfs.Any(old => old.Path == next.Path && old.PresetName == next.PresetName &&
                        old.Instance == next.Instance && old.Category == next.Category && old.Bindings.SequenceEqual(next.Bindings))))
                    return true;
                _profiles = _profiles with { Msfs = profiles };
                RefreshMsfsBindings(game);
                _lastGameBindings = ReadGameSnapshot(game);
            }
            else
            {
                // Keep the watcher and the last successful snapshot alive while
                // the game replaces its files. A second save can arrive mid-read.
                var fresh = await ReadBindingFiles(game);
                if (!Current())
                    return true;
                if (BindingRefreshBusy() || fresh is null)
                    return false;
                InstallBindingFiles(game, fresh);
                var current = ReadGameSnapshot(game);
                if (current.Count > 0 && current.Values.All(row => row.Status != null))
                    return false;
                _lastGameBindings = current;
            }
            int changed = 0;
            if (!UsesVirtualRoutes(game))
            {
                var snapshot = DirectSnapshot(game);
                changed = ApplyDirectSnapshot(game, snapshot, overwrite: false, _lastDirectBindings);
                _lastDirectBindings = snapshot;
            }
            else if (previous.Count > 0 && _lastGameBindings.Count > 0)
            {
                var routes = ReadGremlinRoutesForView(game, PlannedLayouts());
                changed = game.UsesFileActionCatalog
                    ? GameBindingChanges.ApplySaved(plan, scope, CurrentProfilePath(game), _lastGameBindings, routes,
                        _actions, custom: true, overwrite: false, previous)
                    : GameBindingChanges.Merge(plan, scope, RoutedGameProfilePath(game), previous, _lastGameBindings, routes, _actions);
            }
            if (game.UsesFileActionCatalog && UsesVirtualRoutes(game) && changed == 0)
                return true;
            UpdateControl();
            QueueDiagramRefresh();
            UpdateProfileButton(game);
            Notify(changed > 0 ? $"Updated the current plan from {game.Name}. Save plan to keep the changes." :
                $"Refreshed {game.Name} bindings.");
            return true;
        }
        catch (Exception error)
        {
            if (Current())
                Notify($"Waiting for {game.Name} to finish saving. {error.Message}");
            return false;
        }
    }

    internal static bool IsContinuousMsfsSave(MsfsBindingProfile[] previous, MsfsBindingProfile[] current)
    {
        foreach (var old in previous)
        {
            bool SameDevice(MsfsBindingProfile next) => next.Instance == old.Instance &&
                next.Category == old.Category && next.SaveContext == old.SaveContext;
            if (current.Any(next => SameDevice(next) && next.IsSelected(old.Path)))
                continue;
            // The game can move a preset to a new container while saving a copy
            // on a second controller. Follow only a unique replacement on the
            // original device. A matching label on another device is insufficient.
            if (!old.IsCloudSave || old.Instance == Guid.Empty || previous.Count(SameDevice) != 1 ||
                current.Where(SameDevice).Take(2).ToArray() is not [var replacement] ||
                replacement.PresetName != old.PresetName)
                return false;
        }
        return true;
    }

    private async Task<GameProfiles?> ReadBindingFiles(GameTarget game)
    {
        var profiles = _profiles;
        var actions = _actions;
        string folder = GameFolder(game);
        if (game.Kind == GameKind.Dcs)
        {
            if (_aircraft is not { } module)
                return null;
            if (UsesVirtualRoutes(game))
                return profiles; // ReadGameSnapshot validates each mapped vJoy file.
            var devices = _plan.Devices.Select(d => (d.InstanceId, File: _plan.GetDcsProfile(module.Id, d.Id))).ToArray();
            return await Task.Run(() =>
            {
                foreach (var (id, file) in devices)
                {
                    string? path = file ?? (id.HasValue ? DcsGame.FindSavedJoystickProfile(module, id.Value) : null);
                    if (path != null)
                        DcsDiffProfile.Load(path);
                }
                return profiles;
            });
        }
        if (game.IsSwg)
        {
            string? source = UsesVirtualRoutes(game) ? RoutedGameProfilePath(game) : _plan.CharacterProfiles.GetValueOrDefault(game.Id);
            bool direct = !UsesVirtualRoutes(game);
            return await Task.Run(() =>
            {
                var catalog = SwgCatalog.ForPlanning(folder, source);
                if (catalog.SourceFiles.Count == 0)
                    return null;
                var saved = SwgNativeProfile.Load(catalog.SourceFiles);
                return profiles with { SwgCatalog = catalog, SwgNative = direct ? saved : null };
            });
        }
        string? path = UsesVirtualRoutes(game) && !UsesDeviceProfileWriter(game)
            ? RoutedGameProfilePath(game) : CurrentProfilePath(game);
        bool global = _il2Aircraft.IsGlobal;
        if (game.Kind == GameKind.WarThunder && !_plan.SourceProfiles.ContainsKey(game.Id) &&
            (!UsesVirtualRoutes(game) || _plan.GetRoutedProfile(game.Id, "") is null))
        {
            path = await Task.Run(() => GameProfiles.FindWarThunderProfile(folder)) ?? path;
            profiles = profiles with { WarThunderSource = (folder, path) };
        }
        else if (game.Kind == GameKind.Il2 && !global && !_plan.SourceProfiles.ContainsKey(ScopeOf(game)))
        {
            var plane = _il2Aircraft;
            var assigned = await Task.Run(() => Il2AircraftCatalog.RefreshProfile(folder, plane));
            path = assigned.ProfileId is null ? Il2Game.FindProfile(folder) : assigned.ProfilePath;
            profiles = profiles with { Il2Selection = assigned };
        }
        if (!File.Exists(path))
            return null;
        return await Task.Run(() => game.ClassicEdition is { } edition
            ? ReadClassicStarWarsProfiles(profiles, edition, folder, path, actions)
            : profiles.ReadNative(game.Kind, folder, path, actions, global));
    }

    private void InstallBindingFiles(GameTarget game, GameProfiles profiles)
    {
        _profiles = profiles;
        InvalidateRoutedGameBindings();
        if (game.Kind == GameKind.Dcs)
            _dcsProfiles.Clear();
        if (profiles.Elite is { } elite)
        {
            _actions = PlanningActionCatalog.Merge(_actions, elite.Actions);
            RenderActionList();
        }
        if (game.IsSwg && profiles.SwgCatalog is { } swg)
        {
            _actions = swg.Actions;
            RenderActionList();
        }
        if (game.Kind == GameKind.WarThunder && profiles.WarThunder is { } thunder)
        {
            _actions = PlanningActionCatalog.Merge(_actions, WarThunderGame.ReadSavedActions(thunder));
            RenderActionList();
        }
        if (profiles.Il2Selection is { } assigned)
            _il2Aircraft = assigned;
        if (game.Kind is GameKind.Elite or GameKind.WarThunder or GameKind.Il2)
            _gameBindingWatch?.Add(CurrentProfilePath(game));
        if (profiles.SwgCatalog is { } catalog)
            foreach (string file in catalog.SourceFiles)
                _gameBindingWatch?.Add(file);
    }

    private async Task<GameProfiles?> ReadCustomSave(GameTarget game)
    {
        if (IsRewiredTarget(game))
        {
            string? source = _profiles.Rewired?.File.SourcePath ?? await FindRewiredBindingPath(game, NativeSettings(game));
            if (!File.Exists(source))
                return null;
            return await ReadRewiredProfiles(game, source, _profiles);
        }
        if (IsLearnedBindingTarget(game))
            return await ReadLearnedProfilesAsync(game, _profiles);
        return null;
    }

    private Dictionary<GremlinOutput, RoutedBindingRead> ReadRewiredSnapshot(RewiredVJoySnapshot saved, GremlinOutput[] outputs)
    {
        var known = _actions.Select(a => a.Rewired).OfType<RewiredActionAddress>().ToHashSet();
        var missing = saved.Bindings.Where(b => !known.Contains(b.Action)).ToArray();
        if (missing.Length > 0 && _profiles.Rewired is { } source)
        {
            var observed = missing.Select(b => new RewiredSavedBinding(b.Action.ActionId, b.Action.MapCategory,
                b.Output.Kind == "axis", b.Action.Slot?.AxisRange ?? (b.Output.Kind == "axis" ? 0 : 1),
                b.Action.Slot?.Contribution ?? 0)).ToArray();
            var slots = RewiredBindingSlots.Expand(source.Catalog, observed)
                .Where(a => missing.Any(row => row.Action == a.Rewired));
            var extra = CustomActionList.NewActions(_plan.CustomActions, slots).ToArray();
            if (extra.Length > 0)
            {
                _plan.CustomActions.AddRange(extra);
                _actions = _plan.CustomActions.ToArray();
                RenderActionList();
            }
        }
        var actions = _actions.Where(a => a.Rewired != null).ToLookup(a => (a.Rewired!, a.IsAxis));
        var assignments = saved.Bindings.ToLookup(b => b.Output, b => b.Action);
        var result = new Dictionary<GremlinOutput, RoutedBindingRead>();
        foreach (var output in outputs.Where(saved.Inputs.Contains))
        {
            var rows = new List<GameBinding>();
            foreach (var address in assignments[output])
            {
                var matches = actions[(address, output.Kind == "axis")];
                if (matches.ToArray() is not [var action])
                {
                    result[output] = new RoutedBindingRead([], "The saved action could not be matched to the plan.");
                    break;
                }
                rows.Add(new GameBinding(action.Map, action.Id, ProfileSignal(output)?.Token ?? ""));
            }
            result.TryAdd(output, new RoutedBindingRead(rows));
        }
        return result;
    }

    private IReadOnlyDictionary<GremlinOutput, RoutedBindingRead> ReadGameSnapshot(GameTarget game)
    {
        if (!UsesVirtualRoutes(game))
            return new Dictionary<GremlinOutput, RoutedBindingRead>();
        var outputs = ReadGremlinRoutesForView(game, PlannedLayouts()).Select(row => row.Target.Output)
            .OfType<GremlinOutput>().Distinct().ToArray();
        if (_profiles.RewiredOutputs is { } saved)
            return ReadRewiredSnapshot(saved, outputs);
        if (_profiles.LearnedOutputs is { } learned)
            return outputs.Where(learned.ContainsKey).ToDictionary(o => o, o => learned[o]);
        if (!SupportsRoutedGameBindings(game))
            return new Dictionary<GremlinOutput, RoutedBindingRead>();
        if (!UsesDeviceProfileWriter(game))
            return ReadRoutedGameBindings(game, RoutedGameProfilePath(game), outputs);
        var deviceBindings = new Dictionary<GremlinOutput, GameBinding[]>();
        var devices = ConnectedVJoyDevices(_connected);
        foreach (var group in outputs.GroupBy(output => output.DeviceId))
        {
            if (!devices.TryGetValue(group.Key, out var pair))
                continue;
            var device = pair.Controller;
            var dcs = game.Kind == GameKind.Dcs && _aircraft is { } module &&
                DcsGame.FindSavedJoystickProfile(module, device.Id) is { } path
                ? DcsDiffProfile.Load(path).Bindings : null;
            if (game.Kind == GameKind.Dcs && dcs is null && _lastGameBindings.Any(entry =>
                entry.Key.DeviceId == group.Key && entry.Value.Bindings.Count > 0))
                throw new IOException("Waiting for the selected DCS controller file.");
            if (game.Kind == GameKind.Dcs && _aircraft is { } selectedModule)
            {
                dcs = EffectiveDcsBindings(selectedModule, device, dcs ?? []);
                var known = _actions.ToLookup(a => (a.Map, a.Id));
                var additions = dcs.Where(b => b.Change is "added" or "changed")
                    .Select(b => ResolveDcsAction(selectedModule, b, dcs))
                    .Where(a => !known.Contains((a.Map, a.Id))).DistinctBy(a => (a.Map, a.Id)).ToArray();
                if (additions.Length > 0)
                {
                    _actions = PlanningActionCatalog.Merge(_actions, additions);
                    RenderActionList();
                }
            }
            foreach (var output in group)
            {
                if (ProfileSignal(output) is not { } signal)
                    continue;
                string token = signal.Token;
                if (game.IsMsfs)
                {
                    if (!_msfsVJoyPresets.ContainsKey(group.Key) && _lastGameBindings.TryGetValue(output, out var last) &&
                        last.Bindings.Count > 0)
                        continue;
                    if (_msfsVJoyBindings.TryGetValue(group.Key, out var msfs))
                        deviceBindings[output] = msfs[token].ToArray();
                    else if (_profiles.Msfs.Length == 0)
                        deviceBindings[output] = [];
                }
                else if (game.Kind == GameKind.Dcs && _aircraft is { } aircraft)
                {
                    var rows = dcs?.Where(b => b.Change is "added" or "changed" && b.Reformers.Count == 0 &&
                        DcsJoystickInputs.Parse(b.Key) == signal) ?? [];
                    deviceBindings[output] = rows.Select(b => ResolveDcsAction(aircraft, b, dcs!))
                        .Select(a => new GameBinding(a.Map, a.Id, token)).ToArray();
                }
                else if (_profiles.Cliffs is { } cliffs && cliffs.FindDevice(device) is { } slot &&
                    CliffsBindingProfile.EncodeInput(slot, signal) is { } cliffsInput)
                    deviceBindings[output] = cliffs.Bindings.Where(b => b.Input.Equals(cliffsInput, StringComparison.OrdinalIgnoreCase))
                        .Select(b => b with { Input = token }).ToArray();
                else if (_profiles.AceCombat8 is { } aceCombat)
                    deviceBindings[output] = AceCombat8Bindings(aceCombat, device, signal).ToArray();
                else if (_profiles.Il2Slots is { } slots && slots.FindSlot(device.Id, device.Name) is { } il2 &&
                    Il2JoystickSlots.Encode(il2, signal) is { } il2Input)
                    deviceBindings[output] = _profiles.Il2Bindings.Where(b => b.Input == il2Input)
                        .Select(b => b with { Input = token }).ToArray();
                else if (outputs.All(other => other.DeviceId == output.DeviceId))
                {
                    if (_profiles.Elite is { } elite)
                        deviceBindings[output] = elite.Bindings.Where(b => !b.HasModifiers &&
                            b.Key == EliteDangerousGame.JoystickKey(signal.Kind, signal.Index, signal.Direction) &&
                            b.Device.Equals(EliteDeviceId(device.Product), StringComparison.OrdinalIgnoreCase))
                            .Select(b => new GameBinding("Controls", b.Action, token)).ToArray();
                    else if (_profiles.Squadrons?.FindDeviceSlot(device.Name) is { } squad)
                        deviceBindings[output] = _profiles.SquadronsBindings.Where(b => b.DeviceSlot == squad && b.Token == token)
                            .Select(b => new GameBinding(b.Map, b.Action, token)).ToArray();
                    else if (_profiles.AllianceUpgrade is { } upgrade)
                        deviceBindings[output] = upgrade.Bindings(ClassicAllianceBindings.ControllerId(
                            BitConverter.ToUInt16(device.Product.ToByteArray(), 0), BitConverter.ToUInt16(device.Product.ToByteArray(), 2)),
                            signal, _connected.Count == 1).ToArray();
                    else if (game.ClassicEdition is not null && File.Exists(FlightProfilePath(game)))
                        deviceBindings[output] = _profiles.ClassicStarWarsBindings.Where(b => b.Input == token).ToArray();
                }
            }
        }
        _deviceBindings.Clear();
        foreach (var (output, rows) in deviceBindings)
            _deviceBindings[output] = rows;
        return deviceBindings.ToDictionary(pair => pair.Key, pair => new RoutedBindingRead(pair.Value));
    }
}
