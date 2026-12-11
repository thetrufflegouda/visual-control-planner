using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using VisualControlsBinder.Games;
using VisualControlsBinder.Planner;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private NativePlayWindow? _nativePlay;
    private RuntimeEngine? _nativeEngine;
    private DriverHidHideLease? _nativeVisibility;
    private string? _liveGameId;
    private string? _liveScope;
    private bool _nativePlanDirty;
    private string? _nativeFault;
    private bool _startingNative;
    private bool _exitFromTray;
    private bool _resumeNativePlayWindow;
    private bool _resumeNativeMonitorWindow;
    private WindowState _stateBeforeTray;
    private System.Windows.Forms.NotifyIcon? _nativeTray;
    private System.Drawing.Icon? _nativeTrayIcon;
    private DispatcherTimer? _nativeHealth;
    private static readonly string[] SwgExecutables = ["SwgClient_r.exe", "SwgClient.exe"];

    private void OpenNativePlay(object sender, RoutedEventArgs e) => ShowNativePlay();

    private async void ActivateNativeOutput(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is not { } game || OutputFor(game) != OutputMode.VcpNative)
            return;
        NativePlayButton.IsEnabled = false;
        try { await ToggleNativePlay(); }
        finally { UpdateNativePlayButton(); }
    }

    private void ShowNativePlay()
    {
        if (SelectedGame is not { } game)
            return;
        var migration = MigrateLegacyRouting(game);
        if (_nativePlay is null)
        {
            var play = new NativePlayWindow(this) { Owner = this };
            _nativePlay = play;
            WindowState? ownerState = null;
            play.Closing += (_, _) => ownerState = IsVisible ? WindowState : null;
            play.Closed += (_, _) =>
            {
                _nativePlay = null;
                RestoreAfterVJoySettings(this, ownerState);
            };
            RefreshNativePlay();
            play.Show();
        }
        else
        {
            if (!_nativePlay.IsVisible)
                _nativePlay.Show();
            if (_nativePlay.WindowState == WindowState.Minimized)
                _nativePlay.WindowState = WindowState.Normal;
            _nativePlay.Activate();
        }
        if (migration is not null)
            ShowNativeMessage(migration);
    }

    private void RestoreAfterVJoySettings(Window owner, WindowState? ownerState)
    {
        if (ownerState is not (WindowState.Normal or WindowState.Maximized))
            return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_closed || _exitFromTray || !IsVisible || !owner.IsVisible)
                return;
            if (WindowState == WindowState.Minimized)
                WindowState = ownerState.Value;
            owner.Activate();
        });
    }

    private void RefreshNativePlay()
    {
        if (_nativePlay is not { } window || SelectedGame is not { } game)
            return;
        var names = NativeDeviceNames(game);
        var settings = NativeSettings(game);
        var pairs = names.Keys.Select(slot => NativeDevicePairing(settings, slot)).OfType<NativeDevicePair>().ToArray();
        int connected = pairs.Count(pair => _connected.Any(device => device.Id == pair.InstanceId && device.Product == pair.ProductId));
        var layouts = PlannedLayouts();
        var controls = layouts.SelectMany(layout => layout.Controls.Select(control =>
        {
            var address = new ControlAddress(layout.Id, control.Id, HardwareLayers(layout)[0]);
            var signal = KnownSignal(address, layout);
            bool shift = _plan.IsHardwareShift(address);
            string description = shift ? "Hardware shift" : signal?.IsButtonOffPosition == true ? "Switch release" :
                signal is null ? "Learn on device diagram" : "Unmapped";
            var source = shift || signal is null || signal.IsButtonOffPosition ? null : new RuntimeSource(layout.Id, signal.Token);
            return new NativePlanControl(address, control.Name, description, source, control.Kind, signal);
        })).ToArray();
        var imported = names.Keys.Except(layouts.Select(layout => layout.Id)).ToHashSet(StringComparer.Ordinal);
        window.SetPlan(ActiveGameLabel(game), settings, names, pairs.Length, connected,
            OutputFor(game) == OutputMode.VcpNative, _hardware?.Id, ResolveNativeReservations(settings), controls, imported);
    }

    private void SaveNativeSettings(GameTarget game, NativePlanSettings settings)
    {
        _plan.SetNativeSettings(ScopeOf(game), settings);
        if (_liveScope == ScopeOf(game))
            _nativePlanDirty = true;
        RefreshNativePlay();
    }

    private void NativeReservationInputChanged(ControlAddress address, bool explicitRoute = false)
    {
        if (_liveScope is { } scope)
        {
            var liveSettings = _plan.NativeSettings(scope);
            if (liveSettings.ReservedOutputs.Any(item => item.Address == address) ||
                explicitRoute && liveSettings.HasDeviceReferences(address.Device))
                _nativePlanDirty = true;
        }
        if (explicitRoute || SelectedGame is { } game && NativeSettings(game).ReservedOutputs.Any(item => item.Address == address))
            RefreshNativePlay();
    }

    private Dictionary<string, string> NativeDeviceNames(GameTarget game)
    {
        var settings = NativeSettings(game);
        var names = PlannedLayouts().ToDictionary(device => device.Id, device => device.Name, StringComparer.Ordinal);
        foreach (var (slot, name) in settings.ExtraDevices)
            names.TryAdd(slot, name);
        foreach (var source in RuntimeSources(settings.Profile))
            names.TryAdd(source.DeviceSlot, source.DeviceSlot);
        return names;
    }

    private NativeDevicePair? NativeDevicePairing(NativePlanSettings settings, string slot)
    {
        var planned = _plan.Devices.FirstOrDefault(device => device.Id == slot);
        if (planned is { InstanceId: { } id, ProductId: { } product })
            return new NativeDevicePair(id, product);
        return settings.ExtraPairings.GetValueOrDefault(slot);
    }

    private static IEnumerable<RuntimeSource> RuntimeSources(RuntimeProfile profile) =>
        profile.Routes.SelectMany(RuntimeStack.Sources)
            .Concat(profile.Shifts.Select(shift => shift.Source));

    internal async Task ImportNativeGremlin(Window owner)
    {
        if (SelectedGame is not { } game || _startingNative)
            return;
        var import = new OpenFileDialog
        {
            Title = "Import Joystick Gremlin routes", Filter = "Gremlin profile (*.xml)|*.xml",
            InitialDirectory = GremlinProfileDirectory(game)
        };
        if (import.ShowDialog(owner) != true)
            return;
        try
        {
            var settings = NativeSettings(game);
            var (imported, result) = ReadGremlinPlan(import.FileName, settings);
            string summary = $"Import {result.Profile.Routes.Count} routes and {result.Profile.Routes.Count(route => route.Curve is not null)} curves for {game.Name}.";
            if (settings.Profile.Routes.Count > 0)
                summary += "\n\nThis replaces the native routes currently saved for this game.";
            if (result.Notices.Count > 0)
                summary += "\n\n" + string.Join(Environment.NewLine, result.Notices);
            if (!ReviewWindow.Confirm(owner, "Import Gremlin profile", summary, "Import into plan"))
                return;
            if (_liveGameId == game.Id && !StopNativePlay())
                return;
            SaveNativeSettings(game, imported);
            if (_inputMonitorUsers > 0)
                RefreshInputMonitor();
            await LoadGame();
            ShowNativeMessage($"Imported {result.Profile.Routes.Count} routes into this plan." +
                (result.Notices.Count > 0 ? $" {result.Notices.Count} import notices." : ""));
        }
        catch (Exception error) { ShowNativeMessage(error.Message); }
    }

    internal RuntimeRoute? EditNativeRoute(Window owner, RuntimeRoute? existing, string? preferredDeviceSlot = null,
        RuntimeSource? fixedSource = null)
    {
        if (SelectedGame is not { } game || _startingNative)
            return null;
        var settings = NativeSettings(game);
        var profile = EffectiveNativeProfile(game);
        var names = NativeDeviceNames(game);
        if (names.Count == 0)
        {
            ShowNativeMessage("Add a controller from the Device Library or import a Gremlin profile first.");
            return null;
        }
        var modes = profile.Modes.Select(mode => mode.Name).Prepend(profile.BaseMode).Distinct().ToArray();
        using var monitor = UseInputMonitor();
        RuntimeRoute? route;
        if (existing is not null)
            route = NativeStackEditor.Edit(owner, existing, names, modes, ReadNativeSnapshot);
        else if (fixedSource is not null)
        {
            var template = new RuntimeRoute(fixedSource, RuntimeRouteKind.PassThrough,
                new RuntimeOutput(1, RuntimeOutputKind.Axis, 1));
            route = NativeStackEditor.Edit(owner, template, names, modes, ReadNativeSnapshot, startEmpty: true);
        }
        else
            route = NativeRouteEditor.Edit(owner, null, names, modes, preferredDeviceSlot, readAxis: ReadNativeAxis);
        if (route is null)
            return null;
        var routes = settings.Profile.Routes.ToList();
        int index = existing is null ? -1 : routes.IndexOf(existing);
        if (index < 0)
            routes.Add(route);
        else
            routes[index] = route;
        ApplyNativeEditorChanges(game, settings with { Profile = settings.Profile with { Routes = routes } });
        return route;
    }

    internal void RemoveNativeRoute(RuntimeRoute route)
    {
        if (SelectedGame is not { } game || _startingNative)
            return;
        var settings = NativeSettings(game);
        var routes = settings.Profile.Routes.ToList();
        if (routes.Remove(route))
            ApplyNativeEditorChanges(game, settings with { Profile = settings.Profile with { Routes = routes } });
    }

    private void ApplyNativeEditorChanges(GameTarget game, NativePlanSettings settings)
    {
        SaveNativeSettings(game, settings);
        UpdateControl(revealAssignment: true);
        ShowNativeMessage(_liveGameId == game.Id ? "Saved to the plan. Pause and activate again to apply these changes." : "");
    }

    internal async Task ToggleNativePlay()
    {
        if (_startingNative || SelectedGame is not { } game)
            return;
        if (_nativeEngine?.IsRunning == true && _liveScope == ScopeOf(game))
        {
            StopNativePlay();
            RefreshInputMonitor();
            return;
        }
        await StartNativePlay(game);
    }

    private async Task StartNativePlay(GameTarget game)
    {
        if (_startingNative || _exportInProgress || OutputFor(game) != OutputMode.VcpNative)
            return;
        var plan = _plan;
        string scope = ScopeOf(game);
        await RefreshControllerInputsBeforeUse();
        if (_closed || !ReferenceEquals(plan, _plan) || SelectedGame is not { } selected || ScopeOf(selected) != scope ||
            _startingNative || _exportInProgress || OutputFor(game) != OutputMode.VcpNative)
            return;
        if (!StopNativePlay())
            return;
        _startingNative = true;
        StopInputMonitor();
        _nativeFault = null;
        _ = MigrateLegacyRouting(game);
        var settings = _plan.NativeSettings(scope);
        string? rewiredExecutable = null;
        var setup = new NativeActivationSetup(() => IsNativeGameRunning(game.Kind, rewiredExecutable ?? settings.GameExecutable));
        const string gameBindings = "game binding updates";
        DriverVJoyState? beforeConfiguration = null;
        RuntimeEngine? newEngine = null;
        try
        {
            StopLearning();
            var reservations = ResolveNativeReservations(settings);
            var pending = reservations.Where(item => item.PendingReason is not null &&
                _plan.GetPhysicalSignal(PhysicalAddress(item.Reservation.Address, FindPlannedLayout(item.Reservation.Address.Device)))
                    ?.IsButtonOffPosition != true).ToArray();
            if (pending.Length > 0)
            {
                var first = pending[0];
                string message = $"Learn {first.ControlName} to activate remapping. {pending.Length} reserved vJoy " +
                    $"{(pending.Length == 1 ? "output needs" : "outputs need")} attention.";
                if (!await SaveWarThunderBindingsOffline(game, scope, settings, message))
                {
                    ShowNativeMessage(message + $" {first.PendingReason}. Learn, reassign, or remove the reservation in vJoy Settings.");
                }
                return;
            }
            var profile = EffectiveNativeProfile(game, reservations);
            if (profile.Routes.Count == 0)
            {
                if (await SaveWarThunderBindingsOffline(game, scope, settings, "Add a route to activate remapping."))
                    return;
                throw new InvalidOperationException("Add at least one route to this plan before activating it.");
            }
            _ = new RuntimeEvaluator(profile);
            var connected = RefreshConnectedDevices();
            var names = NativeDeviceNames(game);
            var bindings = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (string slot in RuntimeSources(profile).Select(source => source.DeviceSlot).Distinct())
            {
                if (NativeDevicePairing(settings, slot) is not { } pair ||
                    !connected.Any(device => device.Id == pair.InstanceId && device.Product == pair.ProductId && !IsVJoy(device)))
                {
                    string message = $"Connect and pair {names.GetValueOrDefault(slot, slot)} to activate remapping.";
                    if (await SaveWarThunderBindingsOffline(game, scope, settings, message))
                        return;
                    throw new InvalidOperationException(message);
                }
                bindings.Add(slot, pair.InstanceId);
            }
            if (bindings.Values.Distinct().Count() != bindings.Count)
                throw new InvalidOperationException("Each plan controller must be paired with a different physical device.");
            foreach (string slot in names.Keys)
                if (NativeDevicePairing(settings, slot) is { } extra && !bindings.ContainsValue(extra.InstanceId) &&
                    connected.Any(device => device.Id == extra.InstanceId && device.Product == extra.ProductId && !IsVJoy(device)))
                    bindings.TryAdd(slot, extra.InstanceId);

            var outputs = profile.Routes.SelectMany(RuntimeStack.Outputs).ToArray();
            bool usesVJoy = outputs.Any(output => output.Kind != RuntimeOutputKind.Keyboard);
            ValidatePlanVJoyOutputs(settings, outputs, settings.VJoyEnabled != false);
            bool deferredVJoy = false;
            if (usesVJoy && (settings.VirtualDevices.Count > 0 || settings.DisabledVirtualDevices.Count > 0 || settings.VJoyEnabled.HasValue))
            {
                var current = DriverVJoyConfiguration.Read();
                if (VirtualConfigurationChanges(settings, current))
                {
                    if (setup.CanApply("vJoy device settings"))
                    {
                        beforeConfiguration = current;
                        await Task.Run(() => SetVirtualConfiguration(settings, current, outputs));
                    }
                    else
                        deferredVJoy = true;
                }
            }
            ValidateNativeOutputs(outputs, deferredVJoy);
            if ((settings.HiddenSlots.Count > 0 || settings.HiddenInstances.Count > 0) && setup.CanApply("HidHide settings"))
            {
                var cloaked = ResolveDeviceVisibility(settings, bindings);
                string? gameExe = NativeGameExecutable(game, settings);
                if (setup.CanApply("HidHide settings"))
                    _nativeVisibility = DriverHidHide.Apply(cloaked, gameExe);
            }

            var journal = usesVJoy && SupportsRoutedGameBindings(game) ? NativeGameEdits(game, settings) : [];
            RoutedGameExport? gameExport = null;
            string? deviceProfileStatus = null;
            if (ShouldSaveNativeGameBindings(game, settings, journal) && setup.CanApply(gameBindings))
            {
                try { gameExport = PrepareRoutedGameExport(game, journal); }
                catch (Exception error) when (UsesDeviceProfileWriter(game) &&
                    error is (IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or System.Xml.XmlException))
                { deviceProfileStatus = $" Bindings are still staged. {error.Message}"; }
            }
            var rewiredPath = usesVJoy && IsRewiredTarget(game) && setup.CanApply(gameBindings)
                ? await FindRewiredBindingPath(game, settings) : null;
            RewiredExport? rewiredExport = null;
            if (rewiredPath is not null)
            {
                rewiredExecutable = await Task.Run(() => DiscoveredGameCatalog.RewiredExecutableForSave(rewiredPath, settings.GameExecutable));
                if (setup.CanApply(gameBindings))
                    rewiredExport = await PrepareRewiredExport(game, settings with { GameExecutable = rewiredExecutable }, rewiredPath);
            }
            NativeBindingWrite? learnedExport = null;
            string? learnedWriteStatus = null;
            if (usesVJoy && IsLearnedBindingTarget(game) &&
                CanWriteConfigNodeBindings(game, settings) && setup.CanApply(gameBindings))
            {
                try { learnedExport = await PrepareLearnedGameBindings(game, settings, routed: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
                { learnedWriteStatus = $" Bindings are still staged. {error.Message}"; }
            }
            if (_closed || !ReferenceEquals(plan, _plan) || SelectedGame is not { } currentGame || ScopeOf(currentGame) != scope)
                throw new InvalidOperationException("The plan changed before activation. Activate the current plan again.");

            var handle = new WindowInteropHelper(this).EnsureHandle();
            newEngine = new RuntimeEngine(profile, bindings, new WindowsRuntimeOutputSink(), handle);
            newEngine.Start();
            if (gameExport is not null)
            {
                try
                {
                    var guardedExport = gameExport with
                    {
                        EnsureClosed = () =>
                        {
                            setup.RequireClosed(gameBindings);
                            gameExport.EnsureClosed?.Invoke();
                        }
                    };
                    await CommitNativeGameExport(scope, guardedExport, journal, settings);
                    if (gameExport.SuccessStatus is { } message && gameExport.Writes.Count > 0)
                        deviceProfileStatus = $" {message}";
                }
                catch (NativeActivationSetup.GameOpenedException)
                {
                    // The game opened during activation. Its binding edits are still staged.
                }
                catch (Exception error) when (UsesDeviceProfileWriter(game) && error is (IOException or UnauthorizedAccessException or InvalidOperationException))
                { deviceProfileStatus = $" Bindings are still staged. {error.Message}"; }
            }
            if (rewiredExport is not null && setup.CanApply(gameBindings))
            {
                try { CommitRewiredExport(scope, rewiredExport, () => setup.RequireClosed(gameBindings)); }
                catch (NativeActivationSetup.GameOpenedException) { /* The binding changes can be written when the game closes. */ }
            }
            if (learnedExport is not null && setup.CanApply(gameBindings))
            {
                try { NativeBindingWrites.Commit([learnedExport], () => setup.RequireClosed(gameBindings)); }
                catch (NativeActivationSetup.GameOpenedException) { /* The binding changes can be written when the game closes. */ }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { learnedWriteStatus = $" Bindings are still staged. {error.Message}"; }
            }

            _nativeEngine = newEngine;
            newEngine = null;
            _liveGameId = game.Id;
            _liveScope = scope;
            _nativePlanDirty = false;
            _nativeHealth ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _nativeHealth.Tick -= CheckNativeHealth;
            _nativeHealth.Tick += CheckNativeHealth;
            _nativeHealth.Start();
            UpdateNativePlayButton();
            if (ReferenceEquals(SelectedGame, game))
                await LoadGame();
            ShowNativeMessage($"{game.Name} is active. {profile.Routes.Count} routes are running.{setup.DeferredMessage}{learnedWriteStatus}{deviceProfileStatus}");
        }
        catch (Exception error)
        {
            string message = error.Message;
            try { newEngine?.Dispose(); }
            catch (Exception cleanupError) { message += $" Output cleanup needs attention. {cleanupError.Message}"; }
            if (!StopNativePlay() && _nativeFault is { } restoreError)
                message += $" {restoreError}";
            if (beforeConfiguration is not null)
                try { await Task.Run(() => RestoreVirtualConfiguration(beforeConfiguration, settings)); }
                catch (Exception restoreFailure) { message += $" vJoy restore needs attention. {restoreFailure.Message}"; }
            _nativeFault = message;
            ShowNativeMessage(message);
        }
        finally
        {
            _startingNative = false;
            StartInputMonitor();
            UpdateNativePlayButton();
        }
    }

    private bool ShouldSaveNativeGameBindings(GameTarget game, NativePlanSettings settings, IReadOnlyList<BindingEdit> journal) =>
        journal.Count > 0 || game.Kind == GameKind.WarThunder &&
            (WarThunderAxisEdits(game, viaVJoy: true).Length > 0 || HasChosenWarThunderSave(game) && WarThunderPlanDevices(settings).Length > 0);

    private async Task<bool> SaveWarThunderBindingsOffline(GameTarget game, string scope, NativePlanSettings settings, string waiting)
    {
        if (game.Kind != GameKind.WarThunder ||
            settings.VJoyEnabled == false && WarThunderPlanDevices(settings).Length > 0 ||
            IsNativeGameRunning(game.Kind, settings.GameExecutable))
            return false;
        var journal = NativeGameEdits(game, settings);
        if (!ShouldSaveNativeGameBindings(game, settings, journal))
            return false;

        var export = PrepareRoutedGameExport(game, journal);
        if (export.Writes.Count > 0)
            EnsureNativeGameClosed(NativeGameExecutable(game, settings));
        await CommitNativeGameExport(scope, export, journal, settings);
        if (ReferenceEquals(SelectedGame, game))
            await LoadGame();
        string result = export.Writes.Count > 0 ? $"Saved {Path.GetFileName(export.ProfilePath)}." : "War Thunder bindings are up to date.";
        ShowNativeMessage($"{result} {waiting}");
        return true;
    }

    private void CheckNativeHealth(object? sender, EventArgs e)
    {
        if (_nativeEngine is not { IsRunning: false } failed)
            return;
        string detail = failed.Snapshot.Error ?? "The remapper stopped.";
        StopNativePlay();
        _nativeFault = detail + (_nativeFault is null ? "" : $" {_nativeFault}");
        RefreshInputMonitor();
        UpdateNativePlayButton();
        ShowNativeMessage(_nativeFault);
    }

    private bool StopNativePlay()
    {
        _nativeHealth?.Stop();
        _nativeFault = null;
        var engine = _nativeEngine;
        _nativeEngine = null;
        _liveGameId = null;
        _liveScope = null;
        _nativePlanDirty = false;
        try { engine?.Dispose(); }
        catch (Exception error) { _nativeFault = $"Could not cleanly release every output. {error.Message}"; }
        try
        {
            _nativeVisibility?.Restore();
            _nativeVisibility = null;
        }
        catch (Exception error) { _nativeFault = $"{_nativeFault} Could not restore HidHide settings. {error.Message}".Trim(); }
        UpdateNativePlayButton();
        if (_nativeFault is not null)
            ShowNativeMessage(_nativeFault);
        else if (engine is not null)
            ShowNativeMessage("Remapping deactivated.");
        return _nativeFault is null;
    }

    private string[] ResolveDeviceVisibility(NativePlanSettings settings, Dictionary<string, Guid> bindings)
    {
        if (settings.HiddenSlots.Count == 0 && settings.HiddenInstances.Count == 0)
            return [];
        var inventory = DriverHidHide.ReadDevices();
        var instances = settings.HiddenInstances.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string slot in settings.HiddenSlots)
        {
            var id = bindings.TryGetValue(slot, out var active) ? active : NativeDevicePairing(settings, slot)?.InstanceId;
            var matches = inventory.Where(device => device.DirectInputId == id).ToArray();
            if (matches.Length == 0)
                throw new InvalidOperationException($"Connect the controller for {slot} before applying Device Visibility.");
            instances.UnionWith(matches.Select(device => device.InstanceId));
        }
        return instances.ToArray();
    }

    private string? NativeGameExecutable(GameTarget game, NativePlanSettings settings)
    {
        if (settings.GameExecutable is { } selected)
        {
            if (!File.Exists(selected))
                throw new InvalidOperationException($"Windows could not find {Path.GetFileName(selected)}. Update the game executable in HidHide Settings.");
            return selected;
        }
        var folder = GameFolder(game);
        if (game.ClassicEdition is { } classic)
        {
            string executable = Path.Combine(classic.DataPath(folder), classic.DosConfig is null
                ? classic.Executable + ".exe" : Path.Combine("DOSBOX", "DOSBox.exe"));
            return File.Exists(executable) ? executable : null;
        }
        return NativeGameExecutablePaths(game.Kind).Select(path => Path.Combine(folder, path)).FirstOrDefault(File.Exists);
    }

    private static string[] NativeGameExecutablePaths(GameKind kind) => kind switch
        {
            GameKind.StarCitizen => [@"Bin64\StarCitizen.exe"],
            GameKind.Swg => SwgExecutables,
            GameKind.WarThunder => [@"win64\aces.exe", "aces.exe"],
            GameKind.Dcs => [@"bin\DCS.exe", @"bin-mt\DCS.exe"],
            GameKind.Il2 => [@"bin\game\Il-2.exe"],
            GameKind.Elite => ["EliteDangerous64.exe", "EliteDangerous.exe"],
            GameKind.Squadrons => ["starwarssquadrons.exe"],
            GameKind.Msfs2020 => ["FlightSimulator.exe"],
            GameKind.Msfs2024 => ["FlightSimulator2024.exe"],
            GameKind.CliffsOfDover => ["Launcher64.exe"],
            GameKind.ClassicStarWars => ["DOSBox.exe", "XWING95.exe", "TIE95.exe", "z_xvt__.exe", "xwingalliance.exe"],
            GameKind.KerbalSpaceProgram => ["KSP_x64.exe"],
            _ => []
        };

    internal static bool IsNativeGameRunning(GameKind kind, string? configuredExecutable) =>
        NativeGameExecutablePaths(kind).Append(configuredExecutable)
            .Select(Path.GetFileNameWithoutExtension).OfType<string>().Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Any(IsProcessRunning);

    private static void EnsureNativeGameClosed(string? executable)
    {
        if (Path.GetFileNameWithoutExtension(executable) is { Length: > 0 } name && IsProcessRunning(name))
            throw new InvalidOperationException($"Close {name} before applying device or binding-file changes.");
    }

    private static bool IsProcessRunning(string name)
    {
        var processes = Process.GetProcessesByName(name);
        foreach (var process in processes)
            process.Dispose();
        return processes.Length > 0;
    }

    private void ShowNativeMessage(string text)
    {
        _nativePlay?.SetMessage(text);
        Notify(text);
    }

    internal (string Label, RuntimeSnapshot Snapshot, bool Active) NativeMonitorState()
    {
        var engine = _nativeEngine;
        bool active = engine?.IsRunning == true;
        var snapshot = ReadNativeSnapshot();
        if (_startingNative)
            return ("Activating…", snapshot, active);
        if (_nativeFault is not null)
            return ("Setup needs attention", snapshot, active);
        if (!active)
            return (_inputMonitor?.IsRunning == true ? "Monitoring only" : "Paused", snapshot, false);
        string label = snapshot.DisconnectedSlots.Count > 0 ? "Waiting for controller" :
            $"Active · {snapshot.Mode}";
        if (_liveGameId != SelectedGame?.Id)
            label = $"Active · {_liveGameId}";
        else if (_nativePlanDirty)
            label += " · unapplied changes";
        return (label, snapshot, _liveScope == (SelectedGame is { } selected ? ScopeOf(selected) : null));
    }

    private void UpdateNativePlayButton()
    {
        bool active = _nativeEngine?.IsRunning == true;
        NativePlayButton.Content = active ? "DEACTIVATE" : "ACTIVATE";
        NativePlayButton.ToolTip = active ? "Stop vJoy remapping. The game keeps its saved bindings."
            : SelectedGame is { } selected && CanConfigureVJoyGameBindings(selected)
                ? "Start vJoy remapping and apply this plan’s game bindings when the game is ready for updates."
                : "Start sending your controller inputs through this plan’s vJoy mappings.";
        NativePlayButton.IsEnabled = !_startingNative && !_exportInProgress && SelectedGame is not null;
        WriteCustomBindingsButton.ToolTip = ApplyVJoyBindingsHelp;
        WriteCustomBindingsButton.Visibility = SelectedGame is { } game && CanConfigureVJoyGameBindings(game)
            ? Visibility.Visible : Visibility.Collapsed;
        WriteCustomBindingsButton.IsEnabled = !_startingNative && !_exportInProgress && !_learningGameBindings;
        GameFilesButton.Visibility = SelectedGame is { } target &&
            (!UsesVirtualRoutes(target) || target.IsKerbal || CanConfigureVJoyGameBindings(target)) ? Visibility.Visible : Visibility.Collapsed;
        GameFilesButton.IsEnabled = WriteCustomBindingsButton.IsEnabled;
        if (_nativeTray is not null)
            _nativeTray.Text = active ? "VCP · Remapping active" : "VCP · Remapping paused";
        UpdateSetupGuide();
    }

    private void CloseOrMinimizeToTray(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_exitFromTray)
        {
            SavePlanSession(sender, e);
            return;
        }
        e.Cancel = true;
        Dispatcher.BeginInvoke(MinimizeNativeTray);
    }

    private void MinimizeNativeTray()
    {
        if (_closed || !IsVisible)
            return;
        try
        {
            if (_nativeTray is null)
            {
                _nativeTrayIcon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application;
                var menu = new System.Windows.Forms.ContextMenuStrip();
                menu.Items.Add("Open Visual Control Planner", null, (_, _) => Dispatcher.BeginInvoke(RestoreNativeTray));
                menu.Items.Add("Pause / activate", null, (_, _) => Dispatcher.BeginInvoke(async () =>
                {
                    if (_nativeEngine?.IsRunning == true)
                    {
                        StopNativePlay();
                        RefreshInputMonitor();
                    }
                    else
                    {
                        RestoreNativeTray();
                        if (SelectedGame is { } game)
                            await StartNativePlay(game);
                    }
                }));
                menu.Items.Add("Exit VCP", null, (_, _) => Dispatcher.BeginInvoke(() =>
                {
                    RestoreNativeTray();
                    _exitFromTray = true;
                    try { Close(); }
                    finally { _exitFromTray = false; }
                }));
                _nativeTray = new System.Windows.Forms.NotifyIcon { Icon = _nativeTrayIcon, ContextMenuStrip = menu };
                _nativeTray.DoubleClick += (_, _) => Dispatcher.BeginInvoke(RestoreNativeTray);
            }
            UpdateNativePlayButton();
            _nativeTray.Visible = true;
            _resumeNativePlayWindow = _nativePlay?.IsVisible == true;
            _resumeNativeMonitorWindow = _nativeMonitor?.IsVisible == true;
            _stateBeforeTray = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;
            _nativePlay?.Hide();
            _nativeMonitor?.Hide();
            Hide();
        }
        catch (Exception error) { ShowNativeMessage(error.Message); }
    }

    private void RestoreNativeTray()
    {
        if (_nativeTray?.Visible != true)
            return;
        _nativeTray.Visible = false;
        Show();
        WindowState = _stateBeforeTray;
        if (_resumeNativePlayWindow)
            _nativePlay?.Show();
        if (_resumeNativeMonitorWindow)
            _nativeMonitor?.Show();
        Activate();
    }

    private void CloseNativeRuntime()
    {
        StopInputMonitor();
        StopNativePlay();
        var menu = _nativeTray?.ContextMenuStrip;
        _nativeTray?.Dispose();
        menu?.Dispose();
        _nativeTrayIcon?.Dispose();
    }

}
