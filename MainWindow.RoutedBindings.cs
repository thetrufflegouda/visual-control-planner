using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using VisualControlsBinder.Games;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private (string Path, DateTime Stamp, long Length, StarCitizenProfile Profile)? _routedStarRead;
    private (string Path, DateTime Stamp, long Length, WarThunderProfile Profile)? _routedThunderRead;
    private (SwgCatalog Catalog, SwgNativeProfile Profile)? _routedSwgRead;

    private static bool SupportsRoutedGameBindings(GameTarget game) => game.IsStarCitizen || game.IsSwg || game.Kind == GameKind.WarThunder || UsesDeviceProfileWriter(game);

    private static bool CanWriteRoutedAction(GameTarget game, GameAction action) =>
        game.IsStarCitizen || game.Kind == GameKind.WarThunder || game.IsSwg && action.Map == "Space" || UsesDeviceProfileWriter(game);

    private void SelectNewGremlinProfile(GameTarget game, string path)
    {
        var gameProfile = SupportsRoutedGameBindings(game) ? RoutedGameProfilePath(game) : null;
        _plan.GremlinProfiles[game.Id] = path;
        if (gameProfile is not null)
            _plan.SetRoutedProfile(ScopeOf(game), path, gameProfile);
    }

    private string? RoutedGameProfilePath(GameTarget game, bool refreshWarThunder = false)
    {
        var scope = ScopeOf(game);
        var gremlinPath = GremlinProfilePath(game);
        var selectedProfile = OutputFor(game) == OutputMode.VcpNative
            ? _plan.GetRoutedProfile(scope, "") ?? _plan.GetRoutedProfile(scope, gremlinPath)
            : _plan.GetRoutedProfile(scope, gremlinPath) ?? _plan.GetRoutedProfile(scope, "");
        if (selectedProfile is { } selected)
            return RoutedProfileFile(game, selected);
        if (game.IsSwg)
            return _plan.CharacterProfiles.TryGetValue(game.Id, out var character) ? RoutedProfileFile(game, character)
                : _profiles.SwgCatalog?.SourceFiles.FirstOrDefault(SwgCatalog.IsSpaceProfile);
        if (game.Kind == GameKind.WarThunder)
            return FlightProfilePath(game, refreshWarThunder);
        return game.IsStarCitizen ? StarCitizenGame.FindProfile(GameFolder(game)) : null;
    }

    private static string RoutedProfileFile(GameTarget game, string path)
    {
        if (game.IsSwg && !SwgCatalog.IsSpaceProfile(path))
        {
            var space = Path.ChangeExtension(path, null) + "_space.inp";
            if (File.Exists(space))
                return space;
        }
        return path;
    }

    private static bool SameRoutedProfile(GameTarget game, string? left, string? right) =>
        string.Equals(left is null ? null : RoutedProfileFile(game, left), right, StringComparison.OrdinalIgnoreCase);

    private async void ChooseRoutedGameProfile(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is { } game && UsesVirtualRoutes(game) && SupportsRoutedGameBindings(game))
        {
            if (UsesDeviceProfileWriter(game))
                await EditNativeGameFiles(this);
            else
                await PickRoutedGameProfile(game);
        }
    }

    private async Task PickRoutedGameProfile(GameTarget game)
    {
        var current = RoutedGameProfilePath(game);
        var picker = new OpenFileDialog
        {
            Title = $"Choose the {game.Name} game binding profile",
            Filter = game.IsStarCitizen ? "Star Citizen profile (*.xml)|*.xml"
                : game.IsSwg ? "SWG character keymap (*.inp)|*.inp" : FlightProfileFilter(game.Kind),
            InitialDirectory = game.IsStarCitizen ? NativeProfileDirectory(game, current) :
                current is not null ? Path.GetDirectoryName(current) ?? "" : game.IsSwg
                    ? SwgProfileDirectory(game) : NativeProfileDirectory(game),
            FileName = current is null ? "" : Path.GetFileName(current)
        };
        if (picker.ShowDialog(this) != true)
            return;
        try
        {
            var selected = picker.FileName;
            NativePlanSettings? confirmed = null;
            if (game.IsStarCitizen)
            {
                var profile = StarCitizenGame.LoadProfile(selected);
                var registered = StarCitizenVJoyBindings.RegisteredSlots(profile);
                if (registered.Length == 0 && !profile.IsActiveProfile)
                    throw new InvalidDataException("Choose a Star Citizen profile with a registered vJoy joystick in a unique slot.");
                var settings = NativeSettings(game);
                var bindingDevices = GameBindingDevices(game, settings);
                var slots = profile.IsActiveProfile && registered.Length == 0 && bindingDevices.Length <= 1 ? new Dictionary<int, int>() :
                    ConfirmStarCitizenSlots(RoutedDeviceIds(game), bindingDevices, registered, StarCitizenSlotMappings(game, selected));
                if (slots is null)
                    return;
                if (slots.Count > 0 || settings.StarCitizenVJoySlots is not null)
                    confirmed = settings with { StarCitizenVJoySlots = slots.Count > 0 ? slots : null };
            }
            else if (game.IsSwg)
            {
                var catalog = SwgCatalog.Load(GameFolder(game), selected);
                selected = catalog.SourceFiles.FirstOrDefault(SwgCatalog.IsSpaceProfile)
                    ?? throw new InvalidDataException("Choose a character with a saved SWG Space keymap.");
            }
            else
                _ = WarThunderProfile.Load(selected);
            _plan.SetRoutedProfile(ScopeOf(game), "", selected);
            if (confirmed is not null)
                SaveNativeSettings(game, confirmed);
            await LoadGame();
        }
        catch (Exception error) { Notify(error.Message); }
    }

    private int[] RoutedDeviceIds(GameTarget game) => ReadGremlinRoutesForView(game, PlannedLayouts())
        .Select(row => row.Target.Output?.DeviceId).OfType<int>().Distinct().Order().ToArray();

    private Dictionary<int, int>? ConfirmStarCitizenSlots(int[] routedIds, int[] bindingIds, int[] registered,
        IReadOnlyDictionary<int, int>? existing)
    {
        var ids = bindingIds.Concat(routedIds).Distinct().ToArray();
        var result = (existing ?? new Dictionary<int, int>())
            .Where(pair => !ids.Contains(pair.Key) && registered.Contains(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        var slots = registered.Except(result.Values).ToList();
        if (bindingIds.Length > slots.Count)
            throw new InvalidDataException("Choose a Star Citizen profile with a joystick slot for each vJoy device used in game bindings.");
        if (ids.Length == 0 || (slots.Count == 1 && ids.Length == 1 && result.Count == 0))
            return result;

        foreach (int id in ids)
        {
            if (slots.Count == 0)
                break;
            int? preferred = existing is not null && existing.TryGetValue(id, out int current) ? current : null;
            var choices = slots.OrderBy(slot => slot != preferred).Select(slot => new StarCitizenSlotChoice(slot)).ToList();
            if (!bindingIds.Contains(id))
                choices.Insert(preferred.HasValue && slots.Contains(preferred.Value) ? choices.Count : 0, new StarCitizenSlotChoice(null));
            var selected = ReviewWindow.Pick(this, $"Confirm the Star Citizen joystick slot for vJoy {id}", choices);
            if (selected is null)
                return null;
            if (selected.Slot is { } slot)
            {
                result.Add(id, slot);
                slots.Remove(slot);
            }
        }
        return result;
    }

    private IReadOnlyDictionary<int, int>? StarCitizenSlotMappings(GameTarget game, string path) =>
        SameRoutedProfile(game, _plan.GetRoutedProfile(ScopeOf(game), ""), path) ? NativeSettings(game).StarCitizenVJoySlots : null;

    private sealed record StarCitizenSlotChoice(int? Slot)
    {
        public override string ToString() => Slot is { } slot ? $"Joystick {slot} · vJoy Device" : "Use for VCP remapping only";
    }

    private int[] GameBindingDevices(GameTarget game, NativePlanSettings settings) =>
        NativeGameEdits(game, settings).Select(edit => edit.RoutedOutput?.DeviceId).OfType<int>().Distinct().Order().ToArray();

    private int? EstablishedGameBindingDevice(GameTarget game, NativePlanSettings settings) =>
        settings.GameVJoyDeviceId ?? (GameBindingDevices(game, settings) is [var device] ? device : null);

    private IReadOnlySet<int>? WarThunderRegisteredDevices(GameTarget game, NativePlanSettings settings)
    {
        if (game.Kind != GameKind.WarThunder || RoutedGameProfilePath(game) is not { } path || !File.Exists(path))
            return null;
        try
        {
            return new WarThunderVJoyBindings(WarThunderProfile.Load(path), VisibleVJoyOutputs(game),
                settings.GameVJoyDeviceId, requiredDevices: []).RegisteredDeviceIds.ToHashSet();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
                                      InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static int[] WarThunderPlanDevices(NativePlanSettings settings) => settings.Profile.Routes.SelectMany(RuntimeStack.Outputs)
        .Where(output => output.Kind is RuntimeOutputKind.Axis or RuntimeOutputKind.Button).Select(output => output.DeviceId)
        .Concat(settings.ReservedOutputs.Select(reservation => reservation.Output.DeviceId)).Distinct().Order().ToArray();

    private bool HasChosenWarThunderSave(GameTarget game) => _plan.GetRoutedProfile(ScopeOf(game), "") is not null ||
        !string.IsNullOrWhiteSpace(_plan.SourceProfiles.GetValueOrDefault(ScopeOf(game)));

    private NativePlanSettings PreserveGameBindingTargetBeforeAutoMap(GameTarget game, NativePlanSettings settings,
        int startingDeviceId)
    {
        if (!game.IsStarCitizen && !game.IsSwg)
            return settings;

        var routed = RoutedDeviceIds(game);
        int? previous = EstablishedGameBindingDevice(game, settings) ??
            (routed is [var only] ? only : routed.Length == 0 ? startingDeviceId : null);
        if (previous is not int id || id is < 1 or > 16)
            return settings;
        if (game.IsSwg)
            return settings with { GameVJoyDeviceId = id };
        if (settings.StarCitizenVJoySlots is not { Count: > 0 } &&
            TryReadGameBindingProfile(game, path => StarCitizenVJoyBindings.SingleRegisteredSlot(StarCitizenGame.LoadProfile(path))) is { } match)
        {
            _plan.SetRoutedProfile(ScopeOf(game), "", match.Path);
            return settings with { StarCitizenVJoySlots = new Dictionary<int, int> { [id] = match.Value } };
        }
        return settings;
    }

    private (string Path, int Value)? TryReadGameBindingProfile(GameTarget game, Func<string, int?> read)
    {
        try
        {
            string? path = RoutedGameProfilePath(game);
            return path is not null && File.Exists(path) && read(path) is { } value ? (path, value) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
                                      InvalidOperationException or ArgumentException or System.Xml.XmlException)
        {
            // Auto-map can still stage runtime routes before a valid game binding file is selected.
            return null;
        }
    }

    private void InvalidateRoutedGameBindings()
    {
        _routedStarRead = null;
        _routedThunderRead = null;
        _routedSwgRead = null;
    }

    private IReadOnlyDictionary<GremlinOutput, RoutedBindingRead> ReadRoutedGameBindings(GameTarget game, string? path,
        IReadOnlyCollection<GremlinOutput> outputs, IReadOnlyCollection<int>? deviceIds = null)
    {
        if (outputs.Count == 0)
            return new Dictionary<GremlinOutput, RoutedBindingRead>();
        if (UsesDeviceProfileWriter(game))
        {
            var saved = NativeSettings(game).GameBindings.Where(edit => edit.RemoveInput is null && edit.RoutedOutput is not null)
                .ToLookup(edit => edit.RoutedOutput!);
            return outputs.Distinct().ToDictionary(output => output, output => new RoutedBindingRead(saved[output]
                .Select(edit => new GameBinding(edit.Action.Map, edit.Action.Id, ProfileSignal(output)?.Token ?? "")).Distinct().ToArray()));
        }
        try
        {
            if (path is null || !File.Exists(path))
                return RoutedBindingRead.Unavailable(outputs, $"Choose a {game.Name} game binding profile.");
            if (game.IsStarCitizen)
            {
                var file = new FileInfo(path);
                var stamp = file.LastWriteTimeUtc;
                var length = file.Length;
                if (_routedStarRead is not { } cache || !cache.Path.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                    cache.Stamp != stamp || cache.Length != length)
                    _routedStarRead = (path, stamp, length, StarCitizenGame.LoadProfile(path));
                var established = EstablishedGameBindingDevice(game, NativeSettings(game));
                return new StarCitizenVJoyBindings(_routedStarRead.Value.Profile, established is { } id ? [id] : DeviceIds(),
                    StarCitizenSlotMappings(game, path)).Read(outputs);
            }
            if (game.Kind == GameKind.WarThunder)
            {
                var file = new FileInfo(path);
                var stamp = file.LastWriteTimeUtc;
                var length = file.Length;
                if (_routedThunderRead is not { } cache || !cache.Path.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                    cache.Stamp != stamp || cache.Length != length)
                    _routedThunderRead = (path, stamp, length, WarThunderProfile.Load(path));
                var settings = NativeSettings(game);
                return new WarThunderVJoyBindings(_routedThunderRead.Value.Profile, VisibleVJoyOutputs(game),
                    settings.GameVJoyDeviceId, WarThunderPlanDevices(settings).Concat(DeviceIds())
                        .Concat(outputs.Select(output => output.DeviceId)).Distinct().ToArray()).Read(outputs, WarThunderKnownAxisIds());
            }
            if (_profiles.SwgCatalog is not { } catalog || !catalog.SourceFiles.Any(SwgCatalog.IsSpaceProfile))
                return RoutedBindingRead.Unavailable(outputs, "Choose an SWG character with a saved Space keymap.");
            if (_routedSwgRead is not { } swg || !ReferenceEquals(swg.Catalog, catalog))
                _routedSwgRead = (catalog, SwgNativeProfile.Load(catalog.SourceFiles));
            var swgDevice = EstablishedGameBindingDevice(game, NativeSettings(game));
            return new SwgVJoyBindings(_routedSwgRead.Value.Profile, swgDevice is { } swgId ? [swgId] : DeviceIds()).Read(outputs);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
                                      InvalidOperationException or ArgumentException or System.Xml.XmlException)
        {
            return RoutedBindingRead.Unavailable(outputs, error.Message);
        }

        IReadOnlyCollection<int> DeviceIds() => deviceIds ?? RoutedDeviceIds(game)
            .Concat(outputs.Select(output => output.DeviceId)).Distinct().ToArray();
    }

    private GremlinOutput PrepareRoutedAssignment(GameTarget game, ControlAddress address, GameAction action)
    {
        var routes = ControlRoutes(game, address);
        var existing = routes.Select(row => row.Target).Distinct().ToArray();
        string kind = action.IsAxis ? "axis" : "button";
        bool native = OutputFor(game) == OutputMode.VcpNative;
        var legacySignal = native ? null : RequireMatchingSignal();
        bool needsSlider = game.IsSwg && action.Id == "CMD_shipThrottleSetSlider";
        if (native)
            existing = existing.Where(target => target.Output?.Kind == kind).ToArray();
        if (existing is [{ Output: { } saved }] && saved.Kind == kind)
        {
            if (address.Layer == GremlinShiftLayer && routes.All(row => row.Inherited))
                throw new InvalidOperationException("This route inherits the base vJoy output. Edit the game binding in the base layer or choose a separate Shift output.");
            if (needsSlider && saved.InputId is not (7 or 8))
                throw new InvalidOperationException("The SWG Throttle Slider action uses vJoy Slider 1 or Slider 2. Choose one for this route.");
            var profilePath = RoutedGameProfilePath(game);
            if (File.Exists(profilePath) && ReadRoutedGameBindings(game, profilePath, [saved])[saved].Status is { } issue)
                throw new InvalidOperationException(issue);
            return saved;
        }
        if (existing.Length > 0)
            throw new InvalidOperationException("Choose a single vJoy output for this control before assigning a game action.");
        var signal = legacySignal ?? RequireMatchingSignal();
        var used = ReadGremlinRoutesForView(game, PlannedLayouts()).Select(row => row.Target.Output).OfType<GremlinOutput>().ToHashSet();
        var devices = used.Select(output => output.DeviceId).Distinct().ToArray();
        var selected = VisualRouteSelection(game, address)?.DeviceId;
        var established = EstablishedGameBindingDevice(game, NativeSettings(game));
        bool autoWarThunder = native && game.Kind == GameKind.WarThunder && selected is null;
        if (!autoWarThunder && devices.Length > 1 && selected is null && established is null)
            throw new InvalidOperationException($"Choose a vJoy device and {kind} for this control.");
        var available = VisibleVJoyOutputs(game);
        int device = selected ?? established ?? devices.FirstOrDefault();
        if (device == 0)
            device = available.Select(output => output.DeviceId).FirstOrDefault();
        var path = RoutedGameProfilePath(game);
        string? unavailable = null;
        var candidates = available.Where(output => (autoWarThunder || output.DeviceId == device) && output.Kind == kind && !used.Contains(output) &&
            (kind != "button" || output.InputId <= GremlinButtonLimit(game)) && (!needsSlider || output.InputId is 7 or 8));
        var ordered = VJoyInputMap.OrderOutputs(candidates, signal).OrderBy(output => output.DeviceId != device).ToArray();
        var routedDevices = devices.Concat(ordered.Select(output => output.DeviceId)).Distinct().ToArray();
        var assignments = File.Exists(path) ? ReadRoutedGameBindings(game, path, ordered, routedDevices) : null;
        foreach (var next in ordered)
        {
            if (assignments is not null)
            {
                var (bindings, status) = assignments[next];
                if (status is not null || bindings.Any(binding => binding.Map != action.Map || binding.Action != action.Id))
                {
                    unavailable ??= status;
                    continue;
                }
            }
            SetVirtualRouteForPhysicalInput(game, address, next.DeviceId, next);
            return next;
        }
        throw new InvalidOperationException(unavailable ?? (needsSlider ? "Choose an available vJoy slider for this control."
            : $"Choose an available vJoy {kind} for this control."));

        InputSignal RequireMatchingSignal()
        {
            var (input, _) = RequireInput(GetLayout(address.Device), address);
            if (input.Kind != kind && !(native && kind == "button" && input.Kind == "hat"))
                throw new InvalidOperationException("Choose a matching physical input or create a transform in vJoy Settings.");
            return input;
        }
    }

    internal sealed record RoutedGameExport(string? ProfilePath, IReadOnlyList<NativeBindingWrite> Writes, Action? EnsureClosed, string Details)
    {
        public bool? MsfsCloudVersion { get; init; }
        public string? SuccessStatus { get; init; }
    }

    internal RoutedGameExport PrepareRoutedGameExport(GameTarget game, IReadOnlyList<BindingEdit> edits)
    {
        if (UsesDeviceProfileWriter(game))
            return PrepareDeviceProfileExport(game, edits);
        var path = RoutedGameProfilePath(game, refreshWarThunder: true);
        if (path is null || !File.Exists(path) && !(game.IsStarCitizen && StarCitizenGame.IsDefaultProfile(GameFolder(game), path)))
            throw new InvalidOperationException($"Choose the {game.Name} game binding profile.");
        var editDevices = edits.Select(edit => edit.RoutedOutput!.DeviceId).Distinct().ToArray();
        var settings = NativeSettings(game);
        var established = EstablishedGameBindingDevice(game, settings);
        var starProfile = game.IsStarCitizen ? StarCitizenGame.OpenForWrite(GameFolder(game), path) : null;
        var star = starProfile is not null ? new StarCitizenVJoyBindings(starProfile,
            established is { } id ? [id] : RoutedDeviceIds(game).Concat(editDevices).Distinct().ToArray(), StarCitizenSlotMappings(game, path)) : null;
        var thunderProfile = game.Kind == GameKind.WarThunder ? WarThunderProfile.Load(path) : null;
        var thunder = thunderProfile is not null
            ? new WarThunderVJoyBindings(thunderProfile, VisibleVJoyOutputs(game), settings.GameVJoyDeviceId,
                WarThunderPlanDevices(settings).Concat(editDevices).Distinct().ToArray()) : null;
        var swgCatalog = game.IsSwg ? SwgCatalog.Load(GameFolder(game), path) : null;
        if (swgCatalog is not null && established is { } swgId && editDevices.Any(device => device != swgId))
            throw new InvalidOperationException($"SWG Space uses vJoy {swgId}. Move staged game assignments to that device before writing bindings.");
        var swg = swgCatalog is null ? null : new SwgVJoyBindings(SwgNativeProfile.Load(swgCatalog.SourceFiles), editDevices);
        var swgTargets = new Dictionary<GremlinOutput, (string Map, string Id)>();
        var details = new StringBuilder().AppendLine($"GAME BINDINGS · {game.Name}").AppendLine(path);
        foreach (var edit in edits)
        {
            var output = edit.RoutedOutput ?? throw new InvalidOperationException("Choose a vJoy destination for each game binding.");
            bool remove = edit.RemoveInput is not null;
            if (edit.RoutedProfile is { } destination && !SameRoutedProfile(game, destination, path))
                throw new InvalidOperationException($"The change to {edit.Action.Name} targets {Path.GetFileName(destination)}. Select that game binding profile to export it.");
            if (!remove)
            {
                var targets = ControlRoutes(game, edit.Address).Select(row => row.Target).Distinct().ToArray();
                if (OutputFor(game) == OutputMode.VcpNative ? !targets.Any(target => target.Output == output) :
                    targets is not [{ Output: { } effective }] || effective != output)
                    throw new InvalidOperationException($"The route for {edit.Action.Name} changed. Unassign the action, then assign it to the new output.");
            }
            string native = star?.Input(output) ?? thunder?.Input(output) ?? swg!.Input(output);
            if (swg is not null && !remove)
            {
                var action = (edit.Action.Map, edit.Action.Id);
                if (!swgTargets.TryAdd(output, action) && swgTargets[output] != action)
                    throw new InvalidOperationException($"{output} has competing SWG Space assignments. Choose one action for that vJoy input.");
            }
            var swgChange = swg?.Apply(edit.Action, output, edit.RemoveInput);
            var activation = EditActivation(game, edit);
            bool changed = star?.Apply(edit.Action, output, activation, edit.RemoveInput, edit.NativeActivation) ??
                thunder?.Apply(edit.Action, output, activation, edit.RemoveInput) ?? swgChange!.Changed;
            var hardware = GetLayout(edit.Address.Device);
            details.AppendLine($"  {(remove ? "Unassign" : "Assign")} · {PhysicalLabel(hardware, edit.Address)} → {output} → {edit.Action.Name}");
            details.AppendLine($"    {native}{(activation == BindingActivation.Default ? "" : $" · {activation.Label()}")}{(changed ? "" : " · already matches")}");
            if (swgChange?.ReplacedActionId is { } replaced)
                details.AppendLine($"    Replaces {swgCatalog!.Actions.FirstOrDefault(action => action.Map == edit.Action.Map && action.Id == replaced)?.Name ?? replaced}.");
        }
        if (thunderProfile is not null)
            ApplyWarThunderAxisEdits(game, thunderProfile, viaVJoy: true);
        IReadOnlyList<NativeBindingWrite> writes = star is not null
            ? star.ToWrite() is { } write ? [write] : []
            : thunder?.ToWrites() ?? swg!.ToWrites();
        Action? ensureClosed = null;
        if (writes.Count > 0)
            ensureClosed = thunder is not null ? thunder.EnsureGameClosed : swg is not null ? swg.EnsureGameClosed :
                starProfile?.IsActiveProfile == true ? () => EnsureNativeGameClosed(NativeGameExecutable(game, settings) ?? "StarCitizen.exe") : null;
        details.AppendLine(game.Kind switch
        {
            GameKind.StarCitizen when starProfile?.IsActiveProfile == true => "The game reads the updated controls on launch.",
            GameKind.StarCitizen => "Saved to the selected Control Profiles XML.",
            GameKind.WarThunder => "Import the updated preset in War Thunder if you selected an exported controls file.",
            _ => "Select the routed vJoy joystick in the SWG launcher before entering space."
        });
        return new RoutedGameExport(path, writes, ensureClosed, details.ToString());
    }
}
