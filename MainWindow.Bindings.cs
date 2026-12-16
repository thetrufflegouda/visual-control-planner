using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using VisualControlsBinder.Games;
using VisualControlsBinder.Hardware;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private BindingPlan _plan = new();
    private IReadOnlyList<GameAction> _actions = [];
    private (string Folder, DateTime Modified, long Length)? _starCatalogRevision;
    private GameProfiles _profiles = new();
    private int _catalogRequest;
    private JoystickCapture? _capture;
    private DispatcherTimer? _learnTimer;
    private DateTime _learnUntil;
    private bool _awaitingLearnArm;
    private readonly HashSet<InputSignal> _latchingLearnCandidates = [];
    private long _lastLatchingPress;
    private BindingActivation _bindingActivation;
    private ControlAddress? _activationAddress;
    private const string AxisLearnPrompt = "Move just this axis toward the end of its travel and hold it briefly.";

    private GameTarget? SelectedGame => GamePicker.SelectedItem as GameTarget;
    private string Layer => LayerPicker.SelectedItem as string ?? "Normal";
    private ControlAddress? CurrentAddress => _hardware is not null && _control is not null
        ? new ControlAddress(_hardware.Id, _control.Id, Layer) : null;

    private async void GameChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_liveGameId is { } active && active != SelectedGame?.Id)
            StopNativePlay();
        if (_inputMonitorUsers > 0)
            RefreshInputMonitor();
        _bindingActivation = BindingActivation.Default;
        _activationAddress = null;
        await LoadGame();
    }

    private string GameFolder(GameTarget game)
    {
        if (game.Kind == GameKind.Squadrons && _plan.SourceProfiles.GetValueOrDefault(game.Id) is { } profile &&
            File.Exists(profile) && Path.GetDirectoryName(profile) is { } settings)
            return settings;
        if (game.IsMsfs)
            return MsfsPlanFolder(_plan, game);
        if (!_plan.GameFolders.TryGetValue(game.Id, out var selected))
            return game.Folder;
        // Keep explicit account/store and custom game choices. A portable plan's
        // old install path can be absent on a PC with a different launcher.
        return game.Kind is GameKind.CustomVJoy or GameKind.Discovered || Directory.Exists(selected) ||
            !Directory.Exists(game.Folder) ? selected : game.Folder;
    }

    private string CatalogFolder(GameTarget game)
    {
        string folder = GameFolder(game);
        return Directory.Exists(folder) ? folder : game.Folder;
    }

    private bool IsCurrentGameRequest(BindingPlan plan, GameTarget game, int request) =>
        ReferenceEquals(plan, _plan) && game == SelectedGame && request == _catalogRequest;

    private static (string Folder, DateTime Modified, long Length)? StarCatalogRevision(string folder)
    {
        var archive = new FileInfo(Path.Combine(folder, "Data.p4k"));
        try { return archive.Exists ? (folder, archive.LastWriteTimeUtc, archive.Length) : null; }
        catch (IOException) { return null; }
    }

    private async Task RefreshStarCatalogAfterActivation()
    {
        if (SelectedGame is not { IsStarCitizen: true } game || _readingDiagramSources || _exportInProgress || _startingNative)
            return;
        var plan = _plan;
        int request = _catalogRequest;
        string folder = CatalogFolder(game);
        var revision = await Task.Run(() => StarCatalogRevision(folder));
        if (!_closed && IsCurrentGameRequest(plan, game, request) && !_exportInProgress && !_startingNative &&
            revision != _starCatalogRevision)
            await LoadGame();
    }

    private async Task LoadGame()
    {
        var target = SelectedGame;
        if (target is null)
            return;
        StopGameBindingWatch();
        int request = ++_catalogRequest;
        var plan = _plan;
        var folder = CatalogFolder(target);
        var output = OutputFor(target);
        var bundled = PlanningActionCatalog.ForGame(target.Id);
        if (target.ClassicEdition is { DosConfig: null } windowsEdition)
            bundled = PlanningActionCatalog.Merge(ClassicStarWarsGame.FlightAxes(windowsEdition), bundled);
        _msfsVJoyBindings.Clear();
        _msfsVJoyPresets.Clear();
        _readingDiagramSources = true;
        StopLearning();
        _actions = [];
        _profiles = new GameProfiles
        {
            WarThunderSource = target.Kind == GameKind.WarThunder ? (folder, null) : null
        };
        _aircraft = null;
        _dcsProfiles.Clear();
        var character = target.IsSwg && output != OutputMode.DirectToGame
            ? RoutedGameProfilePath(target) : plan.CharacterProfiles.GetValueOrDefault(target.Id);
        SelectOutput(target);
        AircraftRow.Visibility = target.Kind is GameKind.Dcs or GameKind.Il2 ? Visibility.Visible : Visibility.Collapsed;
        AircraftHeading.Text = target.Kind == GameKind.Dcs ? "MODULE" : "AIRCRAFT";
        AircraftPicker.ToolTip = target.Kind == GameKind.Il2
            ? "Aircraft come from installed Great Battles data. Your IL-2 account controls access to each aircraft."
            : null;
        UpdateProfileButton(target);
        Notify($"Reading {target.Name} controls…");
        ActionPicker.IsEnabled = false;
        if (_listedGame != target.Id)
        {
            _actionRows = [];
            ActionPicker.ItemsSource = null;
        }
        UpdateControl();

        try
        {
            if (target.Kind == GameKind.WarThunder && string.IsNullOrWhiteSpace(plan.SourceProfiles.GetValueOrDefault(target.Id)))
            {
                var source = await Task.Run(() => GameProfiles.FindWarThunderProfile(folder));
                if (!IsCurrentGameRequest(plan, target, request))
                    return;
                _profiles = _profiles with { WarThunderSource = (folder, source) };
            }
            if (target.IsStarCitizen)
            {
                var revision = await Task.Run(() => StarCatalogRevision(folder));
                if (!IsCurrentGameRequest(plan, target, request))
                    return;
                _starCatalogRevision = revision;
                var actions = revision is null ? bundled : await Task.Run(() => StarCitizenGame.LoadActions(folder));
                if (!IsCurrentGameRequest(plan, target, request))
                    return;
                _actions = actions;
            }
            else if (target.IsSwg)
            {
                var catalog = await Task.Run(() => SwgCatalog.ForPlanning(folder, character));
                if (!IsCurrentGameRequest(plan, target, request))
                    return;
                _profiles = _profiles with { SwgCatalog = catalog };
                _actions = catalog.Actions;
            }
            else
            {
                var flightActions = await LoadFlightActions(target, folder, request);
                if (!IsCurrentGameRequest(plan, target, request))
                    return;
                _actions = target.IsKerbal ? flightActions : PlanningActionCatalog.Merge(flightActions, bundled);
            }

            if (IsRewiredTarget(target))
            {
                var source = await FindRewiredBindingPath(target, NativeSettings(target));
                if (!IsCurrentGameRequest(plan, target, request))
                    return;
                if (source is not null && File.Exists(source))
                {
                    var loaded = await ReadRewiredProfiles(target, source, _profiles);
                    if (!IsCurrentGameRequest(plan, target, request))
                        return;
                    _profiles = loaded;
                }
            }
            else if (IsLearnedBindingTarget(target))
            {
                var loaded = await ReadLearnedProfilesAsync(target, _profiles);
                if (!IsCurrentGameRequest(plan, target, request))
                    return;
                _profiles = loaded;
            }
            else if (target.IsStarCitizen || target.IsMsfs || (target.Kind != GameKind.Dcs &&
                (output == OutputMode.DirectToGame || UsesDeviceProfileWriter(target))))
            {
                var source = target.Kind switch
                {
                    GameKind.StarCitizen => StarProfilePath(target),
                    GameKind.Squadrons => SquadronsProfile(target),
                    GameKind.CliffsOfDover => CliffsProfilePath(target),
                    GameKind.AceCombat8 => AceCombat8ProfilePath(target),
                    GameKind.Msfs2020 or GameKind.Msfs2024 => plan.SourceProfiles.GetValueOrDefault(MsfsBindingProfileKey(target)),
                    _ => FlightProfilePath(target)
                };
                var profiles = _profiles;
                var actions = _actions;
                bool globalIl2 = _il2Aircraft.IsGlobal;
                var loaded = await Task.Run(() => target.ClassicEdition is { } edition
                    ? ReadClassicStarWarsProfiles(profiles, edition, folder, source, actions)
                    : profiles.ReadNative(target.Kind, folder, source, actions, globalIl2));
                if (!IsCurrentGameRequest(plan, target, request))
                    return;
                _profiles = loaded;
                RefreshMsfsBindings(target);
            }
            var aircraftStatus = Il2AircraftStatus(target);
            string? keymapStatus = target.IsSwg && _profiles.SwgCatalog?.SourceFiles.Count == 0
                ? " · Select a character keymap to write bindings" : null;
            string? catalogStatus = _aircraft is { } dcs ? DcsPlanningCatalog.Status(dcs) :
                target.IsStarCitizen && _starCatalogRevision is null ? "Offline catalog" : null;
            Notify(target.UsesFileActionCatalog && _actions.Count == 0 ? "Find game actions from an executable or open Custom actions to import a file."
                : $"{ActiveGameLabel(target)} · {ActionCount(target)} game actions" +
                    (aircraftStatus is null ? "" : $" · {aircraftStatus}") + keymapStatus +
                    (catalogStatus is null ? "" : $" · {catalogStatus}"));
        }
        catch (Exception error)
        {
            if (!IsCurrentGameRequest(plan, target, request))
                return;
            if (_actions.Count == 0 && bundled.Count > 0)
            {
                _actions = bundled;
                bool offline = MissingGameInstallation(target, folder) &&
                    !File.Exists(_plan.SourceProfiles.GetValueOrDefault(ScopeOf(target)));
                Notify($"{ActiveGameLabel(target)} · {ActionCount(target)} game actions · Offline catalog" +
                    (offline ? "" : $" · {error.Message}"));
            }
            else
            {
                bool canOfferInstallPicker = _actions.Count == 0 && !_plan.GameFolders.ContainsKey(target.Id) &&
                    !_plan.SourceProfiles.ContainsKey(ScopeOf(target)) && !_plan.CharacterProfiles.ContainsKey(target.Id);
                Notify(canOfferInstallPicker && MissingGameInstallation(target, folder)
                    ? $"Couldn't locate the {target.Name} installation. Use Game files… to choose its folder."
                    : error.Message);
            }
        }
        if (output == OutputMode.VcpNative && MigrateLegacyRouting(target) is { } notice)
            Notify(notice);
        if (output == OutputMode.VcpNative && !_exportInProgress)
            StageLegacyProfileBindings(target);
        await ConfigureClassicVJoy(target, output);
        if (request != _catalogRequest || !ReferenceEquals(plan, _plan))
            return;
        _readingDiagramSources = false;
        WatchGameBindings(target);
        if (target.IsKerbal)
            SelectOutput(target);
        UpdateProfileButton(target);
        RefreshNativePlay();
        RenderActionList();
        ActionPicker.IsEnabled = true;
        UpdateControl();
    }

    private static bool MissingGameInstallation(GameTarget game, string folder) => game.Kind switch
    {
        GameKind.StarCitizen => !File.Exists(Path.Combine(folder, "Data.p4k")),
        GameKind.Dcs => !DcsInstall.IsInstallation(folder),
        GameKind.Il2 => !StandaloneFlightSimInstalls.IsIl2(folder),
        GameKind.WarThunder => !StandaloneFlightSimInstalls.IsWarThunder(folder),
        GameKind.Elite => !StandaloneFlightSimInstalls.IsEliteDangerous(folder),
        GameKind.ClassicStarWars => !Directory.Exists(folder),
        GameKind.CliffsOfDover => !Directory.Exists(folder),
        GameKind.AceCombat8 => !AceCombat8Game.IsInstallation(folder),
        GameKind.Swg => !StandaloneFlightSimInstalls.IsSwg(folder, game.Id),
        _ => false
    };

    private static string FriendlyProfile(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return name.StartsWith("layout_", StringComparison.Ordinal) && name.EndsWith("_exported", StringComparison.Ordinal)
            ? name[7..^9] : name;
    }

    private void UpdateProfileButton(GameTarget game)
    {
        bool direct = OutputFor(game) == OutputMode.DirectToGame;
        WriteBindingsButton.Visibility = direct ? Visibility.Visible : Visibility.Collapsed;
        NativePlayButton.Visibility = direct ? Visibility.Collapsed : Visibility.Visible;
        VJoyHeaderTools.Visibility = UsesVirtualRoutes(game) ? Visibility.Visible : Visibility.Collapsed;
        RefreshXboxLayout();
        HidHideSettingsButton.Visibility = NativePlayButton.Visibility;
        CustomGameActionsButton.Visibility = OutputFor(game) != OutputMode.Xbox && game.UsesFileActionCatalog ? Visibility.Visible : Visibility.Collapsed;
        DiscoverCustomActionsButton.Visibility = CustomGameActionsButton.Visibility;
        LearnGameBindingsButton.Visibility = OutputFor(game) != OutputMode.Xbox && game.UsesFileActionCatalog && !IsRewiredTarget(game)
            ? Visibility.Visible : Visibility.Collapsed;
        var profile = direct ? CurrentProfilePath(game) : game.IsSwg ? RoutedGameProfilePath(game) : null;
        var location = File.Exists(profile) ? profile : direct ? ProfileDialogDirectory(game) : game.IsSwg ? GameFolder(game) : null;
        const string locationHelp = "Choose where VCP looks for the game and which binding file it updates.";
        GameFilesButton.ToolTip = string.IsNullOrWhiteSpace(location) ? locationHelp : $"{locationHelp}\n{location}";
        UpdateNativePlayButton();
    }

    private async void ChooseSource(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is not { } game || !CanChangeGameFiles(game))
            return;
        if (game.IsSwg)
        {
            if (UsesVirtualRoutes(game))
                await PickRoutedGameProfile(game);
            else
                await ChooseCharacterMap(game);
            return;
        }
        if (UsesVirtualRoutes(game))
            return;
        if (game.Kind == GameKind.Dcs)
        {
            ChooseDcsDeviceProfile(sender, e);
            return;
        }
        try { await ChooseControllerFile(game); }
        catch (Exception error) { Notify(error.Message); }
    }

    private async Task ChooseControllerFile(GameTarget game)
    {
        if (game.Kind == GameKind.Squadrons)
        {
            await ChooseSquadronsProfile(game);
            return;
        }
        if (game.IsMsfs)
        {
            await ChooseMsfsBindingProfile(game);
            return;
        }
        var dialog = new OpenFileDialog
        {
            Title = $"Open {game.Name} binding profile",
            Filter = game.IsStarCitizen ? "Profile XML (*.xml)|*.xml" : FlightProfileFilter(game.Kind),
            InitialDirectory = ProfileDialogDirectory(game)
        };
        if (dialog.ShowDialog(this) == true)
        {
            _plan.SourceProfiles[ScopeOf(game)] = dialog.FileName;
            await LoadGame();
        }
    }

    private async void ChooseGameFolder(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is not { } game)
            return;
        try { await ChooseGameFolder(this, game); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        { ShowNativeMessage($"Couldn't open the game files. {error.Message}"); }
    }

    private async Task ChooseGameFolder(Window owner, GameTarget game)
    {
        if (game.UsesFileActionCatalog)
        {
            await EditCustomGameActions(game);
            return;
        }
        if (game.Kind == GameKind.Squadrons)
        {
            await ChooseSquadronsProfile(game);
            return;
        }
        if (game.Kind == GameKind.CliffsOfDover)
        {
            await ChooseCliffsControls(game);
            return;
        }
        if (game.Kind == GameKind.AceCombat8)
        {
            await ChooseAceCombat8Profile(game);
            return;
        }
        if (game.IsMsfs)
        {
            await ChooseMsfsSource(game);
            return;
        }
        if (game.Kind == GameKind.Discovered)
        {
            await ChangeDiscoveredFile(game);
            return;
        }
        string? folder = ShowGameFolderPicker($"Choose {game.Name} install folder", GameFolder(game), dialog => dialog.ShowDialog(owner));
        if (folder is null)
            return;
        if (game.IsStarCitizen)
        {
            var install = StarCitizenInstall.ResolveLiveDirectory(folder);
            if (install is null)
            {
                Notify("Choose the Star Citizen folder containing Data.p4k or its library folder.");
                return;
            }
            folder = install;
        }
        _plan.GameFolders[game.Id] = folder;
        if (game.IsSwg && UsesVirtualRoutes(game))
        {
            _plan.SetRoutedProfile(ScopeOf(game), "", null);
            _plan.SetRoutedProfile(ScopeOf(game), GremlinProfilePath(game), null);
        }
        _plan.CharacterProfiles.Remove(game.Id);
        await LoadGame();
    }

    private async Task ChooseCharacterMap(GameTarget game)
    {
        if (OutputFor(game) == OutputMode.JoystickGremlin)
        {
            await PickRoutedGameProfile(game);
            return;
        }

        var keymap = new OpenFileDialog
        {
            Title = "Choose a saved SWG character keymap",
            Filter = "SWG keymap (*.inp)|*.inp|All files|*.*",
            InitialDirectory = SwgProfileDirectory(game)
        };
        if (keymap.ShowDialog(this) != true)
            return;
        var plan = _plan;
        string install = GameFolder(game);
        string selected = keymap.FileName;
        var catalog = await Task.Run(() => SwgCatalog.ForPlanning(install, selected));
        if (!ReferenceEquals(_plan, plan) || SelectedGame?.Id != game.Id || UsesVirtualRoutes(game))
            return;
        if (catalog.SourceFiles.Count == 0)
        {
            Notify("Choose a valid saved SWG character keymap.");
            return;
        }
        _plan.CharacterProfiles[game.Id] = selected;
        await LoadGame();
    }

    private void LayerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingControls)
            return;
        StopLearning();
        UpdateControl();
    }

    private void UpdateControl()
    {
        RefreshDcsProfile();
        ReadSavedGremlinShift();
        RefreshGremlinLayer();
        var address = CurrentAddress;
        bool hardwareShift = address is not null && _plan.IsHardwareShift(address);
        ControlTitle.Text = _control?.Name.ToUpperInvariant() ?? "CHOOSE A CONTROL";
        var physicalSignal = address is null ? null : _plan.GetPhysicalSignal(PhysicalAddress(address, _hardware));
        bool offPosition = physicalSignal?.IsButtonOffPosition == true;
        bool connected = _hardware is not null && ConnectedDevice(_hardware) is not null;
        LearnButton.IsEnabled = address is not null && !hardwareShift && !offPosition && connected;
        LearnButton.ToolTip = _capture is not null ? "Stop detecting this control’s physical input."
            : address is null ? "Select a control on the photo before learning its input."
            : hardwareShift || offPosition ? "This control already has a hardware shift or switch-off role."
            : connected ? "Move or press this control to record the input it sends to Windows."
            : "Connect and pair this controller to detect its physical input.";
        ManualInputButton.IsEnabled = address is not null && !hardwareShift && !offPosition;
        var signal = offPosition ? null : physicalSignal;
        UnlearnButton.Visibility = physicalSignal is null ? Visibility.Collapsed : Visibility.Visible;
        var hint = address is null ? null : ReferenceSignal(address, _hardware);
        var routes = address is not null && SelectedGame is { } game && UsesVirtualRoutes(game)
            ? ControlRoutes(game, address) : [];
        InputSummary.Text = address is null ? "Click a control on the hardware."
            : hardwareShift ? (signal is null ? "Hardware shift modifier" : $"Hardware shift · {signal}")
            : physicalSignal is not null ? physicalSignal.ToString()
            : hint is not null ? $"Reference: {hint} · Learn to verify"
            : "Input needs learning";
        UpdateVirtualRouting(routes);
        RefreshInputRole(address, physicalSignal ?? hint);
        RefreshBindingActivations(address, signal ?? hint);
        RefreshAssignments(address, signal ?? hint, routes);
        UpdateActionCompatibility(routes, hardwareShift || offPosition || IsGremlinModifier(address));
        RefreshGuidedLearnControls();
        RefreshControlPad();
        UpdateSetupGuide();
        QueueDiagramRefresh();
    }

    private InputSignal? ReferenceSignal(ControlAddress address, HardwareDefinition? hardware)
    {
        hardware ??= FindPlannedLayout(address.Device);
        if (hardware is null)
            return null;
        address = PhysicalAddress(address, hardware);
        if (_plan.UnlearnedSignal(address) is not null || _plan.GetPhysicalSignal(address)?.IsButtonOffPosition == true)
            return null;
        if (address.Layer is not ("Normal" or "Mode 1"))
            return null;
        if (!CanUseReferenceInputs(hardware))
            return null;
        return InputSignal.Parse(hardware.Controls.FirstOrDefault(control => control.Id == address.Control)?.SuggestedInput);
    }

    private bool CanUseReferenceInputs(HardwareDefinition device) => device.MatchesReferenceProduct(ControllerProductIds(device));

    private void RefreshAssignments(ControlAddress? address, InputSignal? signal, IReadOnlyList<GremlinRouteView> routes)
    {
        bool selectedNewControl = _activationAddress != address;
        _activationAddress = address;
        var rows = new List<AssignmentRow>();
        AssignmentEmpty.Text = "No bindings assigned.";
        if (SelectedGame is { } pad && OutputFor(pad) == OutputMode.Xbox)
        {
            if (NativeSettings(pad).Xbox.FirstOrDefault(m => m.Address == address) is { } mapping)
                AssignmentEmpty.Text = "Xbox · " + Runtime.XboxRuntimeOutput.Labels[mapping.Target - 1];
        }
        else if (address is not null && !IsGremlinModifier(address) && SelectedGame is { } game)
        {
            bool directOutput = OutputFor(game) == OutputMode.DirectToGame;
            bool routed = !directOutput && SupportsRoutedGameBindings(game);
            var edits = _plan.Edits.Where(edit => edit.Game == ScopeOf(game) && edit.Address == address &&
                EditForOutput(game, edit)).ToArray();
            if (routed)
            {
                var outputs = routes.Select(row => row.Target.Output).OfType<GremlinOutput>().Distinct().ToArray();
                if (outputs.Length == 0)
                    AssignmentEmpty.Text = "Choose a vJoy output or assign an action to route this control.";
                if (game.ClassicEdition is not null)
                    rows.AddRange(NativeSettings(game).Shortcuts.Where(item => item.Address == address)
                        .Select(item => new AssignmentRow(item.Action, Shortcut: item)));
                var saved = PlannedOutputBindings(game);
                foreach (var output in outputs)
                {
                    bool inherited = address.Layer == GremlinShiftLayer &&
                        routes.Where(row => row.Target.Output == output).All(row => row.Inherited);
                    foreach (var binding in saved.GetValueOrDefault(output)?.Bindings ?? [])
                    {
                        var action = _actions.FirstOrDefault(item => item.Map == binding.Map && item.Id == binding.Action)
                            ?? NativeSettings(game).GameBindings.First(e => e.Action.Map == binding.Map && e.Action.Id == binding.Action).Action;
                        rows.Add(new AssignmentRow(action, Original: binding, RoutedOutput: output, Inherited: inherited));
                    }
                }
            }
            rows.AddRange(edits.Where(edit => edit.RemoveInput is null)
                .Select(edit => new AssignmentRow(edit.Action, Edit: edit, RoutedOutput: edit.RoutedOutput)));
        }
        if (address != null && SelectedGame is { ClassicEdition: { DosConfig: null } windows } flight &&
            OutputFor(flight) != OutputMode.Xbox && _profiles.AllianceUpgrade == null &&
            FixedFlightAction(flight, signal, routes) is { } axis)
            AssignmentEmpty.Text = axis.Name + " · Fixed game axis";
        if (ActivationButtons.Visibility == Visibility.Visible && SelectedGame is { } target)
        {
            var byActivation = rows.Where(row => row.Action.Map != WarThunderAxisButtons.Map)
                .ToLookup(row => row.Edit is { } edit ? EditActivation(target, edit)
                : row.Original?.Activation ?? BindingActivation.Default);
            if (selectedNewControl && !byActivation[SelectedActivation(target)].Any() && byActivation.FirstOrDefault() is { } assigned)
            {
                _bindingActivation = assigned.Key;
                RefreshBindingActivations(address, signal);
            }
            foreach (Button button in ActivationButtons.Children)
            {
                var activation = (BindingActivation)button.Tag;
                int count = byActivation[activation].Count();
                button.Content = activation.Label().ToUpperInvariant() + (count > 0 ? " •" : "");
                var help = activation switch
                {
                    BindingActivation.Tap => "Use a quick press to trigger the action.",
                    BindingActivation.DoubleTap => "Use two quick presses to trigger the action.",
                    BindingActivation.Hold => "Hold the control down to trigger the action.",
                    _ => "Use the game’s default behavior for this action."
                };
                button.ToolTip = $"{help}\n{count} binding{(count == 1 ? "" : "s")}";
            }
            AssignmentPicker.ItemsSource = byActivation[SelectedActivation(target)]
                .Concat(rows.Where(row => row.Action.Map == WarThunderAxisButtons.Map)).ToArray();
        }
        else
            AssignmentPicker.ItemsSource = rows;
        RemoveButton.IsEnabled = false;
    }

    private static BindingActivation EditActivation(GameTarget game, BindingEdit edit) =>
        game.Kind == GameKind.WarThunder && !edit.Action.IsAxis && edit.Action.Map != WarThunderAxisButtons.Map && edit.Activation == BindingActivation.Default
            ? BindingActivation.Tap : edit.Activation;

    private bool EditForOutput(GameTarget game, BindingEdit edit)
    {
        if (OutputFor(game) == OutputMode.DirectToGame)
            return !edit.ViaVJoy;
        bool routed = SupportsRoutedGameBindings(game) && CanWriteRoutedAction(game, edit.Action);
        return routed ? edit.ViaVJoy : !edit.ViaVJoy && edit.Activation == BindingActivation.Default;
    }

    private BindingActivation SelectedActivation(GameTarget game) => ActivationButtons.Visibility != Visibility.Visible
        ? BindingActivation.Default : game.Kind == GameKind.WarThunder && _bindingActivation == BindingActivation.Default
            ? BindingActivation.Tap : _bindingActivation;

    private void RefreshBindingActivations(ControlAddress? address, InputSignal? signal)
    {
        if (SelectedGame is not { } game)
            return;
        bool direct = OutputFor(game) == OutputMode.DirectToGame;
        bool visible = address is not null && _control?.Kind.Equals("axis", StringComparison.OrdinalIgnoreCase) != true &&
            (direct || SupportsRoutedGameBindings(game) && RoutedGameProfilePath(game) is not null && signal?.Kind is null or "button") &&
            (game.IsStarCitizen || (game.Kind == GameKind.WarThunder && signal?.Kind is null or "button"));
        ActivationButtons.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
            return;
        DefaultActivationButton.Visibility = game.IsStarCitizen ? Visibility.Visible : Visibility.Collapsed;
        foreach (Button button in ActivationButtons.Children)
        {
            bool selected = (BindingActivation)button.Tag == SelectedActivation(game);
            button.SetResourceReference(BackgroundProperty, selected ? "SelectionBackground" : "ControlBackground");
            button.SetResourceReference(BorderBrushProperty, selected ? "Accent" : "PanelBorder");
            System.Windows.Automation.AutomationProperties.SetItemStatus(button, selected ? "Selected" : "");
        }
    }

    private void SelectBindingActivation(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BindingActivation activation })
        {
            _bindingActivation = activation;
            UpdateControl();
        }
    }

    private IEnumerable<GameBinding> NativeAssignments(HardwareDefinition device, InputSignal signal)
    {
        if (_profiles.LearnedPhysical is { } learned && ConnectedDevice(device) is { } physicalDevice &&
            learned.TryGetValue(new(physicalDevice.Id, 0, signal.Kind, signal.Index), out var saved) && saved.Status is null)
            return saved.Bindings.Select(binding => binding with { Input = signal.Token });
        if (_profiles.Rewired is { } rewired && ConnectedDevice(device) is { } rewiredDevice)
        {
            var physical = TryRewiredPhysicalInput(rewiredDevice, signal);
            return physical is null ? [] : rewired.File.ReadPhysical(physical)
                .SelectMany(address => _actions.Where(action => FindRewiredAction(rewired.Catalog, action)?.Rewired == address))
                .Select(action => new GameBinding(action.Map, action.Id, signal.Token)).ToArray();
        }
        if (_profiles.AllianceUpgrade is { } upgrade && ConnectedDevice(device) is not null)
        {
            var (vendor, product) = ControllerProductIds(device);
            return upgrade.Bindings(ClassicAllianceBindings.ControllerId(vendor, product), signal, _connected.Count == 1);
        }
        if (SelectedGame is { ClassicEdition: not null } classic &&
            _plan.NativeJoysticks.GetValueOrDefault(classic.Id) == device.Id)
            return _profiles.ClassicStarWarsBindings.Where(binding => binding.Input == signal.Token);
        if (_profiles.Msfs.Length > 0 && SelectedGame is { IsMsfs: true } msfs && ConnectedDevice(device) is { } msfsDevice)
            return VisibleMsfsProfiles(msfs, msfsDevice).SelectMany(profile => profile.Bindings)
                .Where(binding => binding.Input == signal.Token).Distinct();
        if (_profiles.Cliffs is { } cliffs && ConnectedDevice(device) is { } cliffsDevice &&
            GetCliffsSlot(cliffs, cliffsDevice) is { } cliffsSlot &&
            CliffsBindingProfile.EncodeInput(cliffsSlot, signal) is { } cliffsInput)
            return cliffs.Bindings.Where(binding => binding.Input.Equals(cliffsInput, StringComparison.OrdinalIgnoreCase))
                .Select(binding => binding with { Input = signal.Token });
        if (_profiles.AceCombat8 is { } aceCombat && ConnectedDevice(device) is { } aceCombatDevice)
            return AceCombat8Bindings(aceCombat, aceCombatDevice, signal);
        if (_profiles.Squadrons is { } squadrons && ConnectedDevice(device) is { } controller &&
            squadrons.FindDeviceSlot(controller.Name) is { } squadronSlot)
            return _profiles.SquadronsBindings.Where(binding => binding.DeviceSlot == squadronSlot && binding.Token == signal.Token)
                .Select(binding => new GameBinding(binding.Map, binding.Action, binding.Token));
        if (_profiles.StarCitizen is { } profile && FindSlot(profile, device) is { } slot)
            return profile.Bindings.Where(binding => binding.Input == StarInput(slot, signal));
        if (_profiles.Il2Slots is { } slots && FindIl2Slot(slots, device) is { } il2Slot &&
            Il2JoystickSlots.Encode(il2Slot, signal) is { } il2Input)
            return _profiles.Il2Bindings.Where(binding => binding.Input == il2Input)
                .Select(binding => binding with { Input = signal.Token });
        if (_profiles.SwgNative is { } native && SelectedGame is { } game &&
            _plan.NativeJoysticks.GetValueOrDefault(game.Id) == device.Id)
            return native.Bindings.Where(binding => binding.Kind == signal.Kind && binding.Index == signal.Index)
                .Select(binding => new GameBinding(binding.Map, binding.Action, signal.Token));
        if (_profiles.Elite is { } elite && ProductGuid(device) is { } id)
        {
            string key = EliteDangerousGame.JoystickKey(signal.Kind, signal.Index, signal.Direction);
            string model = EliteDeviceId(id);
            return elite.Bindings.Where(binding => !binding.HasModifiers && binding.Key == key &&
                binding.Device.Equals(model, StringComparison.OrdinalIgnoreCase))
                .Select(binding => new GameBinding("Controls", binding.Action, signal.Token));
        }
        if (_profiles.WarThunder is { } thunder && signal.Kind is "axis" or "button" or "hat")
        {
            var (vendor, product) = ControllerProductIds(device);
            if (thunder.FindDevice(vendor, product) is not { } mapped)
                return [];
            var layout = WarThunderController(ConnectedDevice(device));
            int? nativeSlot = layout?.Slot(mapped, signal) ?? (layout is null && signal.Kind == "button" ? signal.Index : null);
            if (nativeSlot is null)
                return [];
            string? key = signal.Kind == "axis" && mapped.AxesOffset >= 0
                ? $"axisId:{mapped.NativeAxisSlot(nativeSlot.Value)}"
                : nativeSlot <= mapped.ButtonsCount && mapped.ButtonsOffset >= 0
                    ? $"joyButton:{mapped.NativeButton(nativeSlot.Value)}" : null;
            return thunder.ReadBindings(WarThunderKnownAxisIds()).Where(binding => binding.Input.Equals(key, StringComparison.Ordinal))
                .Select(binding => binding with { Input = signal.Token });
        }
        return [];
    }

    private void ActionSearchChanged(object sender, TextChangedEventArgs e) => RenderActionList();

    private ActionRow[] _actionRows = [];
    private string? _keyboardGame;
    private bool _classicModes;
    private Func<GameAction, string?>? _shortcutLookup;

    private void ClassicModeDoubleClick(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void ToggleClassicInput(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is not { ClassicEdition: { } edition } game || OutputFor(game) != OutputMode.VcpNative)
            return;
        _keyboardGame = _keyboardGame == game.Id ? null : game.Id;
        try
        {
            _shortcutLookup = _keyboardGame is null ? null : ClassicShortcuts.Read(edition, GameFolder(game));
            foreach (var row in _actionRows)
                row.SetKeyboard(_keyboardGame is not null, _shortcutLookup?.Invoke(row.Action), _compatibleInputs);
            UpdateAssignButton();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _keyboardGame = null;
            foreach (var row in _actionRows) row.SetKeyboard(false, null, _compatibleInputs);
            Notify(error.Message);
        }
    }
    private string? _listedGame;
    private string? _listedSearch;
    private (bool Buttons, bool Axes) _compatibleInputs = (true, true);

    private int ActionCount(GameTarget game) => game.ClassicEdition is null ? _actions.Count :
        ClassicStarWarsGame.PickerCommands(_actions).Count();

    private void RenderActionList()
    {
        if (ActionPicker is null || ActionSearch is null || _readingDiagramSources)
            return;
        var search = ActionSearch.Text.Trim();
        var matching = search.Length == 0 ? _actions : _actions.Where(action => MatchesActionSearch(action, search));
        var game = SelectedGame;
        if (game?.ClassicEdition is not null)
            matching = ClassicStarWarsGame.PickerCommands(matching);
        // Replacing the grouped view resets WPF's scroll position, even if all
        // of the rows are identical. Only the catalog or a search can change it.
        bool classicModes = game?.ClassicEdition is not null && OutputFor(game) == OutputMode.VcpNative;
        if (!classicModes || _listedGame != game?.Id)
            _keyboardGame = null;
        if (_classicModes == classicModes && _listedGame == game?.Id && _listedSearch == search && ActionPicker.ItemsSource is not null &&
            _actionRows.Select(row => row.Action).SequenceEqual(matching))
            return;
        var selected = _listedGame == game?.Id ? (ActionPicker.SelectedItem as ActionRow)?.Action : null;
        _listedGame = game?.Id;
        _listedSearch = search;
        _classicModes = classicModes;
        _actionRows = matching.Select(action => new ActionRow(action, game?.IsSwg == true, classicModes && !action.IsAxis)).ToArray();
        if (_keyboardGame is not null)
            foreach (var row in _actionRows)
                row.SetKeyboard(true, _shortcutLookup?.Invoke(row.Action), _compatibleInputs);
        foreach (var row in _actionRows)
            row.SetCompatibility(_compatibleInputs);
        var view = new ListCollectionView(_actionRows);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ActionRow.Group)));
        ActionPicker.ItemsSource = view;
        ActionPicker.SelectedItem = selected is null ? null : _actionRows.FirstOrDefault(row => SameAction(row.Action, selected));
        UpdateAssignButton();
    }

    private void UpdateActionCompatibility(IReadOnlyList<GremlinRouteView> routes, bool reserved)
    {
        bool axes = _control?.Kind.Equals("axis", StringComparison.OrdinalIgnoreCase) == true;
        bool buttons = !axes;
        if (_control is null)
            buttons = axes = true;
        else if (reserved)
            buttons = axes = false;
        else if (routes.Any(route => route.Target.Output is not null))
        {
            // A transform can make a physical axis send buttons or a button drive an axis.
            buttons = routes.Any(route => route.Target.Output?.Kind is "button" or "hat");
            axes = routes.Any(route => route.Target.Output?.Kind == "axis");
        }
        if (_compatibleInputs != (buttons, axes))
        {
            _compatibleInputs = (buttons, axes);
            foreach (var row in _actionRows)
                row.SetCompatibility(_compatibleInputs);
        }
        UpdateAssignButton();
    }

    private void ActionSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateAssignButton();
    private void UpdateAssignButton()
    {
        if (AssignButton is not null)
            AssignButton.IsEnabled = !_readingDiagramSources && CurrentAddress is not null &&
                ActionPicker.SelectedItem is ActionRow { Compatible: true };
        if (WarThunderAxisSettingsButton is not null)
        {
            WarThunderAxisSettingsButton.Visibility = SelectedGame?.Kind == GameKind.WarThunder ? Visibility.Visible : Visibility.Collapsed;
            WarThunderAxisSettingsButton.IsEnabled = !_readingDiagramSources &&
                ActionPicker.SelectedItem is ActionRow { Action: var action } && WarThunderAxisId(action) is not null;
        }
    }

    private void AssignmentSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = AssignmentPicker.SelectedItem as AssignmentRow;
        RemoveButton.IsEnabled = row?.Shortcut is not null || row?.Edit is not null || row is { Original: not null, Inherited: false };
        RemoveButton.ToolTip = row?.Inherited == true
            ? "Edit this binding in the base layer, or route this Shift control to its own vJoy input."
            : row is null ? "Select an assigned action to remove it from this control."
            : "Remove the selected action from this control when the plan’s bindings are applied.";
    }
    private void ActionDoubleClicked(object sender, MouseButtonEventArgs e) => StageAction();
    private void AddAssignment(object sender, RoutedEventArgs e) => StageAction();

    private void StageAction()
    {
        if (_startingNative || _exportInProgress || _readingDiagramSources || SelectedGame is not { } game ||
            CurrentAddress is not { } address || ActionPicker.SelectedItem is not ActionRow { Compatible: true, Action: var action })
            return;
        if ((AssignmentPicker.ItemsSource as IEnumerable<AssignmentRow>)?.Any(row =>
            SameAction(row.Action, action) && (row.Shortcut is not null || row.Edit is { RemoveInput: null } || row.Original is not null)) == true)
        {
            Notify($"{action.Name} is already assigned here.");
            return;
        }
        if (OutputFor(game) == OutputMode.Xbox) return;
        if (game.ClassicEdition is { DosConfig: null } editionWithAxes && action.Map == ClassicStarWarsGame.AxisMap &&
            !ClassicStarWarsGame.UsesAllianceHook(editionWithAxes, GameFolder(game)))
        {
            try { AssignClassicAxis(game, address, action); }
            catch (InvalidOperationException error) { Notify(error.Message); }
            return;
        }
        if ((game.IsSwg || game.ClassicEdition is not null) && OutputFor(game) == OutputMode.DirectToGame &&
            !_plan.NativeJoysticks.ContainsKey(game.Id))
            _plan.NativeJoysticks[game.Id] = address.Device;
        bool direct = OutputFor(game) == OutputMode.DirectToGame;
        if (direct && game.ClassicEdition is not null)
            _plan.Edits.RemoveAll(edit => edit.Game == ScopeOf(game) && edit.Address == address &&
                !edit.ViaVJoy && edit.RemoveInput is null && !SameAction(edit.Action, action));
        bool routed = !direct && SupportsRoutedGameBindings(game) && CanWriteRoutedAction(game, action);
        var routedProfile = routed ? RoutedGameProfilePath(game) : null;
        var activation = action.Map == WarThunderAxisButtons.Map ? BindingActivation.Default : SelectedActivation(game);
        GremlinOutput? routedOutput = null;
        if (routed)
        {
            if (VisualRouteSelection(game, address) is { Output: null } choosing &&
                ControlRoutes(game, address).Any(row => row.Target.Output is { } output && output.DeviceId != choosing.DeviceId))
            {
                Notify("Choose an input on the selected vJoy device before assigning this action.");
                return;
            }
            try
            {
                if (action.IsAxis || _keyboardGame != game.Id || game.ClassicEdition is null)
                    routedOutput = PrepareRoutedAssignment(game, address, action);
                if (routedOutput is null && game.ClassicEdition is { } edition)
                {
                    var key = ClassicShortcuts.Read(edition, GameFolder(game))(action);
                    if (key is null || ClassicShortcuts.Keys(key).Length == 0)
                        throw new InvalidOperationException("No native slot or known keyboard shortcut for this action. Choose a free button or POV direction.");
                    if (KnownSignal(address) is { Kind: "axis" } or { IsButtonOffPosition: true } || _control?.Kind.Equals("axis", StringComparison.OrdinalIgnoreCase) == true)
                        throw new InvalidOperationException("Choose a physical button or POV direction to send this shortcut.");
                    var settings = NativeSettings(game);
                    SaveNativeSettings(game, settings with { Shortcuts = [.. settings.Shortcuts.Where(item => item.Address != address),
                        new ClassicShortcut(address, action, key)] });
                    UpdateControl();
                    Notify($"{action.Name} · Keyboard {key} · " + (KnownSignal(address) is null
                        ? "Learn this input to enable the shortcut." : "Sent by VCP while active."));
                    QueueDiagramRefresh();
                    return;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                Notify(error.Message);
                return;
            }
        }
        if (routed && game.ClassicEdition is not null)
        {
            var current = NativeSettings(game);
            if (current.Shortcuts.Any(item => item.Address == address))
                SaveNativeSettings(game, current with { Shortcuts = current.Shortcuts.Where(item => item.Address != address).ToArray() });
        }
        int undone = direct || routed ? _plan.Edits.RemoveAll(edit =>
            edit.Game == ScopeOf(game) && edit.Address == address && SameAction(edit.Action, action) &&
            edit.ViaVJoy == routed && edit.RoutedOutput == routedOutput &&
            (!routed || SameRoutedProfile(game, edit.RoutedProfile, routedProfile)) &&
            EditActivation(game, edit) == activation && edit.RemoveInput is not null) : 0;
        if (undone == 0 || direct)
            _plan.Edits.Add(new BindingEdit(ScopeOf(game), address, action)
                { Activation = activation, ViaVJoy = routed, OutputModeExplicit = true, RoutedOutput = routedOutput, RoutedProfile = routedProfile });
        UpdateControl();
        Notify("");
    }

    private void RemoveAssignment(object sender, RoutedEventArgs e)
    {
        if (_startingNative || _exportInProgress || SelectedGame is not { } game || CurrentAddress is not { } address ||
            AssignmentPicker.SelectedItem is not AssignmentRow selected)
            return;
        if (selected.Shortcut is { } shortcut)
        {
            var settings = NativeSettings(game);
            SaveNativeSettings(game, settings with { Shortcuts = settings.Shortcuts.Where(item => item != shortcut).ToArray() });
            QueueDiagramRefresh();
        }
        else if (selected.Edit is { } edit)
        {
            _plan.Edits.Remove(edit);
            if (OutputFor(game) == OutputMode.DirectToGame && _lastDirectBindings.TryGetValue(address, out var saved))
            {
                foreach (var row in saved.Rows.Where(row => SameAction(row.Action, edit.Action) &&
                    row.Binding.Activation == EditActivation(game, edit)))
                    _plan.Edits.Add(edit with { RemoveInput = row.Binding.Input, NativeActivation = row.Binding.NativeActivation });
            }
        }
        else if (!selected.Inherited && selected.Original is { } binding &&
            (OutputFor(game) == OutputMode.DirectToGame || selected.RoutedOutput is not null))
            _plan.Edits.Add(new BindingEdit(ScopeOf(game), address, selected.Action, binding.Input)
            {
                Activation = binding.Activation,
                NativeActivation = binding.NativeActivation,
                ViaVJoy = selected.RoutedOutput is not null,
                OutputModeExplicit = true,
                RoutedOutput = selected.RoutedOutput,
                RoutedProfile = selected.RoutedOutput is not null ? RoutedGameProfilePath(game) : null
            });
        else
            return;
        UpdateControl();
        Notify("");
    }

    private void ChooseInput(object sender, RoutedEventArgs e)
    {
        if (CurrentAddress is not { } address || _control is null)
            return;
        StopLearning();
        var options = _control.Kind.Equals("axis", StringComparison.OrdinalIgnoreCase)
            ? Enumerable.Range(1, 8).Select(InputSignal.Axis).ToArray()
            : Enumerable.Range(1, 128).Select(InputSignal.Button)
                .Concat(Enumerable.Range(1, 4).SelectMany(index =>
                    new[] { "up", "right", "down", "left" }.Select(direction => InputSignal.Hat(index, direction)))).ToArray();
        var signal = ReviewWindow.Pick(this, "Set input manually", options);
        if (signal is not null)
        {
            var physical = PhysicalAddress(address, _hardware);
            RememberPhysicalInput(physical, signal);
            UpdateControl();
            Notify($"{_control.Name} · {signal}");
        }
    }

    private void UnlearnInput(object sender, RoutedEventArgs e)
    {
        if (CurrentAddress is not { } address)
            return;
        StopLearning();
        var physical = PhysicalAddress(address, _hardware);
        if (_plan.Unlearn(physical))
        {
            NativeReservationInputChanged(physical, explicitRoute: true);
            UpdateControl();
            Notify($"Cleared learned input for {_control?.Name} · {address.Layer}");
        }
    }

    private void LearnInput(object sender, RoutedEventArgs e)
    {
        if (_capture is not null)
        {
            StopLearning();
            UpdateControl();
            return;
        }
        if (CurrentAddress is not { } address || _control is null || _hardware is null ||
            ConnectedDevice(_hardware) is not { } device || _input is null)
            return;
        StopSelectByInput();
        try
        {
            bool axes = _control.Kind.Equals("axis", StringComparison.OrdinalIgnoreCase);
            _capture = _input.Open(device, new WindowInteropHelper(this).Handle, axes);
            RefreshSelectByInputButton();
            RefreshControllerReadButton();
            LearnButton.Content = "Cancel";
            LearnButton.ToolTip = "Stop detecting this control’s physical input.";
            if (_control.IsLatchingSwitch)
            {
                _awaitingLearnArm = true;
                InputSummary.Text = PrepareLatchingInput;
                RefreshGuidedLearnControls();
                return;
            }
            StartSingleInputTimer(axes ? AxisLearnPrompt
                : _control.Id.Contains("stage-2", StringComparison.Ordinal) ? "Hold the first detent, click Learn, then press through."
                : $"{address.Layer} · press the selected control.");
        }
        catch (Exception error)
        {
            StopLearning();
            Notify(error.Message);
        }
    }

    private void StartSingleInputTimer(string prompt)
    {
        RefreshDirectionCue();
        _learnUntil = DateTime.UtcNow.AddSeconds(12);
        InputSummary.Text = prompt;
        _learnTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        _learnTimer.Tick += ReadLearnedInput;
        _learnTimer.Start();
    }

    private void ReadLearnedInput(object? sender, EventArgs e)
    {
        if (_capture is null)
            return;
        if (DateTime.UtcNow >= _learnUntil)
        {
            StopLearning();
            UpdateControl();
            Notify("No matching controller input received. Select the layer first and retry, or set the input manually.");
            return;
        }
        bool latching = _control?.IsLatchingSwitch == true;
        if ((latching && !IsActive) || !_capture.TryReadChanges(out var changes))
        {
            if (latching)
            {
                _learnTimer?.Stop();
                _learnTimer = null;
                _latchingLearnCandidates.Clear();
                _awaitingLearnArm = true;
                InputSummary.Text = PrepareLatchingInput;
                RefreshGuidedLearnControls();
            }
            return;
        }
        if (latching)
        {
            if (changes.Count > 0)
            {
                _latchingLearnCandidates.UnionWith(changes);
                _lastLatchingPress = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            if (_latchingLearnCandidates.Count == 0 ||
                System.Diagnostics.Stopwatch.GetElapsedTime(_lastLatchingPress) < LatchingInput.SettleInterval)
                return;
            changes = LatchingInput.CandidatesAtRest(_latchingLearnCandidates, _capture.IsHeld);
        }
        if (changes.Count == 0)
            return;
        var address = CurrentAddress;
        StopLearning();
        var signal = changes.Count == 1 ? changes[0] : ReviewWindow.Pick(this, "Multiple inputs detected", changes);
        if (address is not null && signal is not null)
        {
            var physical = PhysicalAddress(address, _hardware);
            RememberPhysicalInput(physical, signal);
            Notify($"Learned {signal} · {address.Layer}");
        }
        UpdateControl();
    }

    private void StopLearning()
    {
        _awaitingLearnArm = false;
        _latchingLearnCandidates.Clear();
        _learnTimer?.Stop();
        _learnTimer = null;
        _capture?.Dispose();
        _capture = null;
        StopGuidedLearn();
        RefreshDirectionCue();
        if (LearnButton is not null)
            LearnButton.Content = "Learn this control";
    }

    private static string StarInput(int slot, InputSignal signal) => $"js{slot}_{signal.Token}";
    private int? FindSlot(StarCitizenProfile profile, HardwareDefinition device)
    {
        return ProductGuid(device) is { } product
            ? Single(profile.Devices.Where(item => item.ProductGuid == product))?.Instance : null;
    }

    private Guid? ProductGuid(HardwareDefinition device) => ConnectedDevice(device)?.Product
        ?? _plan.Devices.FirstOrDefault(slot => slot.Id == device.Id)?.ProductId
        ?? FindCustom(device)?.ProductId
        ?? (device.VendorId > 0 ? Guid.Parse($"{device.ProductId:X4}{device.VendorId:X4}-0000-0000-0000-504944564944") : null);

    private (int Vendor, int Product) ControllerProductIds(HardwareDefinition device)
    {
        if (ProductGuid(device) is not { } id)
            return (device.VendorId, device.ProductId);
        uint value = BitConverter.ToUInt32(id.ToByteArray());
        return ((int)(value & 0xffff), (int)(value >> 16));
    }

    private sealed class ActionRow(GameAction action, bool swg = false, bool classicModes = false) : INotifyPropertyChanged
    {
        public GameAction Action { get; } = action;
        public bool Compatible { get; private set; } = true;
        private bool keyboard;
        private string? shortcut;
        public Visibility ModeVisibility => classicModes ? Visibility.Visible : Visibility.Collapsed;
        public string ModeLabel => keyboard ? "KEYBOARD" : "JOYSTICK";
        public void SetKeyboard(bool enabled, string? key, (bool Buttons, bool Axes) inputs)
        {
            keyboard = enabled && !Action.IsAxis;
            shortcut = ClassicShortcuts.Keys(key).Length > 0 ? key : null;
            SetCompatibility(inputs);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
        public string UnavailableHint => keyboard && shortcut is null ? "No keyboard shortcut was found for this command."
            : Action.Map == "Ground" && swg
            ? "SWG ground controls use keyboard shortcuts. Set up a keyboard route in vJoy settings."
            : Action.IsAxis ? "Choose an axis or a vJoy axis output." : "Choose a button or a vJoy button output.";
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetCompatibility((bool Buttons, bool Axes) inputs)
        {
            bool compatible = (!keyboard || shortcut is not null) && !(swg && Action.Map == "Ground") && (Action.IsAxis ? inputs.Axes : inputs.Buttons);
            if (Compatible == compatible)
                return;
            Compatible = compatible;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Compatible)));
        }

        public string Name => keyboard && shortcut is not null ? $"{Action.Name}   ·   {shortcut.ToUpperInvariant()}" : Action.Name;
        public string Group => string.Join(" / ", new[] { Action.Category, Action.Section }
            .Where(part => !string.IsNullOrWhiteSpace(part)).Distinct()).ToUpperInvariant();
    }

    private static string AssignmentLabel(GameAction action)
    {
        var title = AssignmentTitle(action);
        return title.Length == 0 ? action.Name : $"{title} · {action.Name}";
    }

    private static string AssignmentTitle(GameAction action)
    {
        var group = new ActionRow(action).Group;
        return group.Length > 0 ? group : action.Map.ToUpperInvariant();
    }

    private sealed record AssignmentRow(GameAction Action, BindingEdit? Edit = null, GameBinding? Original = null,
        GremlinOutput? RoutedOutput = null, bool Inherited = false, ClassicShortcut? Shortcut = null)
    {
        public string Title { get; } = AssignmentTitle(Action);
        public string Entry => Action.Name;
        public string Label => string.Join(" · ", new[] { Title, Entry, Shortcut is null ? RoutedOutput?.ToString() : $"Keyboard {Shortcut.Shortcut}" }
            .Where(value => !string.IsNullOrEmpty(value)));
    }
}
