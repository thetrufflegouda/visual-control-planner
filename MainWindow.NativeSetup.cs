using System.IO;
using System.Windows;
using System.Windows.Controls;
using VisualControlsBinder.Games;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private NativeMonitorWindow? _nativeMonitor;
    private RuntimeEngine? _inputMonitor;
    private int _inputMonitorUsers;
    private readonly Dictionary<string, string> _monitorNames = new(StringComparer.Ordinal);

    internal void ConnectImportedNativeController(Window owner, string slot, string name)
    {
        if (SelectedGame is not { } game || _startingNative || _plan.Devices.Any(device => device.Id == slot))
            return;
        try
        {
            var settings = NativeSettings(game);
            var connected = RefreshConnectedDevices().Where(device => !IsVJoy(device)).ToArray();
            var assigned = NativeDeviceNames(game).Keys.Where(key => key != slot)
                .Select(key => NativeDevicePairing(settings, key)?.InstanceId).ToHashSet();
            var choices = connected.Where(device => !assigned.Contains(device.Id))
                .Select(device => new PhysicalChoice(device, $"{device.Name} · {device.Id.ToString("N")[..8]}"))
                .Append(new PhysicalChoice(null, "Disconnect")).ToArray();
            if (ReviewWindow.Pick(owner, $"Connect {name}", choices, width: 550) is not { } choice)
                return;
            var pairings = new Dictionary<string, NativeDevicePair>(settings.ExtraPairings, StringComparer.Ordinal);
            var extras = new Dictionary<string, string>(settings.ExtraDevices, StringComparer.Ordinal) { [slot] = name };
            if (choice.Device is { } device)
                pairings[slot] = new NativeDevicePair(device.Id, device.Product);
            else
                pairings.Remove(slot);
            ApplyNativeEditorChanges(game, settings with { ExtraPairings = pairings, ExtraDevices = extras });
            if (_inputMonitorUsers > 0)
                RefreshInputMonitor();
        }
        catch (Exception error) { ShowNativeMessage(error.Message); }
    }

    private static bool IsVJoy(JoystickDevice device) => device.Product == StarCitizenVJoyBindings.ProductId ||
        device.Name.StartsWith("vJoy", StringComparison.OrdinalIgnoreCase);

    internal async Task EditNativeVirtualDevices(Window owner)
    {
        if (SelectedGame is not { } game || _startingNative || _exportInProgress)
            return;
        string scope = ScopeOf(game);
        var plan = _plan;
        bool applying = false;
        try
        {
            var ownerState = WindowState;
            var updated = NativeDriverEditor.EditVirtual(owner, plan.NativeSettings(scope), DriverVJoyConfiguration.Read());
            RestoreAfterVJoySettings(owner, ownerState);
            if (updated is null || _startingNative || _exportInProgress || !ReferenceEquals(plan, _plan))
                return;

            var current = DriverVJoyConfiguration.Read();
            bool enable = updated.VJoyEnabled ?? current.Enabled;
            bool needsChange = current.Installed && (enable ? VirtualConfigurationChanges(updated, current) : current.Enabled);
            bool paused = false;
            if (needsChange)
            {
                EnsureNativeGameClosed(NativeGameExecutable(game, updated));
                _startingNative = applying = true;
                UpdateNativePlayButton();
                paused = _nativeEngine?.IsRunning == true;
                if ((_nativeEngine is not null || _nativeVisibility is not null) && !StopNativePlay())
                    throw new InvalidOperationException(_nativeFault ?? "Could not pause remapping before applying vJoy settings.");
                StopLearning();
                StopInputMonitor();
                ShowNativeMessage("Applying vJoy settings in Windows…");
                await Task.Run(() => ApplyVirtualDeviceSettings(updated, current));
            }

            plan.SetNativeSettings(scope, plan.NativeSettings(scope) with
            {
                VJoyEnabled = updated.VJoyEnabled,
                VirtualDevices = updated.VirtualDevices,
                DisabledVirtualDevices = updated.DisabledVirtualDevices
            });
            InvalidateRoutedGameBindings();
            RefreshNativePlay();
            UpdateControl(revealAssignment: true);
            QueueDiagramRefresh();

            string status = !current.Installed ? "Saved to the plan. Install vJoy to apply these settings in Windows."
                : needsChange ? "Saved to the plan and applied in Windows."
                : enable ? "Saved to the plan. Windows already matches these vJoy settings."
                : "Saved to the plan. vJoy is disabled in Windows.";
            ShowNativeMessage(paused && enable ? $"{status} Activate when ready to resume remapping." : status);
        }
        catch (Exception error) { ShowNativeMessage(error.Message); }
        finally
        {
            if (applying)
            {
                _startingNative = false;
                StartInputMonitor();
                UpdateNativePlayButton();
            }
        }
    }

    private static void ApplyVirtualDeviceSettings(NativePlanSettings settings, DriverVJoyState original)
    {
        var beforeLayouts = original;
        try
        {
            if (!original.Enabled && settings.VJoyEnabled == true &&
                (settings.VirtualDevices.Count > 0 || settings.DisabledVirtualDevices.Count > 0))
            {
                // The driver exposes its current layouts only while it is enabled.
                DriverVJoyConfiguration.SetEnabled(true);
                beforeLayouts = DriverVJoyConfiguration.Read();
            }
            SetVirtualConfiguration(settings, beforeLayouts, []);
        }
        catch (Exception error)
        {
            var issues = new List<string>();
            try { RestoreVirtualConfiguration(beforeLayouts, settings); }
            catch (Exception restoreError) { issues.Add(restoreError.Message); }
            if (beforeLayouts.Enabled != original.Enabled)
            {
                try { DriverVJoyConfiguration.SetEnabled(original.Enabled); }
                catch (Exception restoreError) { issues.Add(restoreError.Message); }
            }
            if (issues.Count > 0)
                throw new InvalidOperationException($"{error.Message} Restoring the prior Windows vJoy settings needs attention. {string.Join(" ", issues)}", error);
            throw;
        }
    }

    private void OpenHidHideSettings(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is not { } game || _startingNative)
            return;
        var migration = MigrateLegacyRouting(game);
        if (migration is not null)
            ShowNativeMessage(migration);
        var settings = NativeSettings(game);
        var issues = new List<string>();
        DriverHidHideState state;
        IReadOnlyList<DriverHidHideDevice> devices;
        try { state = DriverHidHide.Read(); }
        catch (Exception error)
        {
            state = new DriverHidHideState(false, false, false, [], []);
            issues.Add($"Windows HidHide settings could not be read. {error.Message}");
        }
        try { devices = DriverHidHide.ReadDevices(); }
        catch (Exception error)
        {
            devices = [];
            issues.Add($"Windows controller inventory could not be read. {error.Message}");
        }
        try
        {
            string? detected = NativeGameExecutable(game, settings with { GameExecutable = null });
            var slots = NativeDeviceNames(game);
            var pairings = slots.Keys.Select(slot => (Slot: slot, Pair: NativeDevicePairing(settings, slot)))
                .Where(item => item.Pair is not null).ToDictionary(item => item.Slot, item => item.Pair!.InstanceId, StringComparer.Ordinal);
            if (NativeDriverEditor.EditVisibility(this, settings, slots, pairings, devices, state,
                detected, issues.Count == 0 ? null : string.Join(Environment.NewLine, issues)) is { } updated)
                ApplyNativeEditorChanges(game, updated);
        }
        catch (Exception error) { ShowNativeMessage(error.Message); }
    }

    private const string ApplyVJoyBindingsHelp = "Write this plan’s vJoy assignments to the game now, with or without remapping running.";

    private bool CanConfigureVJoyGameBindings(GameTarget game) => UsesVirtualRoutes(game) &&
        (SupportsRoutedGameBindings(game) || IsRewiredTarget(game) || IsLearnedBindingTarget(game));

    internal async Task EditNativeGameFiles(Window owner)
    {
        if (SelectedGame is not { } game || _startingNative)
            return;
        if (game.UsesFileActionCatalog)
        {
            try
            {
                if (IsRewiredTarget(game))
                    await EditRewiredGameFiles(owner, game);
                else
                    await EditCustomBindingFiles(owner, game);
            }
            catch (Exception error) { ShowNativeMessage(error.Message); }
            return;
        }
        if (!CanConfigureVJoyGameBindings(game))
            return;

        var panel = new StackPanel();
        Func<Task>? change = null;
        string? profile = game.IsMsfs ? _plan.SourceProfiles.GetValueOrDefault(MsfsBindingProfileKey(game))
            : RoutedGameProfilePath(game);
        AddSetting(game.IsMsfs ? "Device preset" : "Binding destination",
            profile ?? (game.IsMsfs ? "Automatically select the vJoy preset" : "Automatically find the game's binding file"),
            game.IsMsfs ? "Change preset…" : "Choose file…",
            "Choose which saved game controls VCP updates with your plan’s vJoy assignments.",
            game.IsMsfs ? () => ChooseMsfsBindingProfile(game) :
            UsesDeviceProfileWriter(game) ? null : () => PickRoutedGameProfile(game));
        var folder = GameFolder(game);
        AddSetting("Game location", Directory.Exists(folder) ? folder : "Automatically look for the game",
            "Browse…", "Point VCP at the installation so it can find the game’s controls and binding files.",
            () => ChooseGameFolder(owner, game));

        try
        {
            if (ReviewWindow.Show(owner, "Game binding location", panel, "Done", 650, 285) && change is not null)
                await change();
        }
        catch (Exception error) { ShowNativeMessage(error.Message); }

        void AddSetting(string title, string text, string label, string tooltip, Func<Task>? action)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
            if (action is not null)
            {
                var browse = new Button { Content = label, ToolTip = tooltip,
                    Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(browse, Dock.Right);
                browse.Click += (_, _) =>
                {
                    change = action;
                    if (Window.GetWindow(panel) is { } dialog)
                        dialog.DialogResult = true;
                };
                row.Children.Add(browse);
            }
            var details = new StackPanel();
            details.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
            var location = new TextBlock { Text = text, ToolTip = text, TextTrimming = TextTrimming.CharacterEllipsis };
            location.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            details.Children.Add(location);
            row.Children.Add(details);
            panel.Children.Add(row);
        }
    }

    private void OpenLiveMonitor(object sender, RoutedEventArgs e)
    {
        if (_nativeMonitor is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }
        var monitor = new NativeMonitorWindow(() =>
        {
            var (label, snapshot, _) = NativeMonitorState();
            var names = SelectedGame is { } game ? NativeDeviceNames(game) : new Dictionary<string, string>();
            foreach (var (slot, name) in _monitorNames)
                names.TryAdd(slot, name);
            return (label, snapshot, names);
        }) { Owner = this };
        var capture = UseInputMonitor();
        _nativeMonitor = monitor;
        monitor.Closed += (_, _) =>
        {
            _nativeMonitor = null;
            capture.Dispose();
        };
        try { monitor.Show(); }
        catch (InvalidOperationException error)
        {
            monitor.Close();
            capture.Dispose();
            _nativeMonitor = null;
            ShowNativeMessage($"Live monitor could not open. {error.Message}");
        }
    }

    private IDisposable UseInputMonitor()
    {
        _inputMonitorUsers++;
        StartInputMonitor();
        return new InputMonitorUse(this);
    }

    private sealed class InputMonitorUse(MainWindow owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            if (--owner._inputMonitorUsers == 0)
                owner.StopInputMonitor();
        }
    }

    private double? ReadNativeAxis(RuntimeSource source)
    {
        if (InputSignal.Parse(source.Input) is not { Kind: "axis" })
            return null;
        foreach (var input in ReadNativeSnapshot().Inputs)
            if (input.DeviceSlot == source.DeviceSlot && input.Input == source.Input)
                return input.Value;
        return null;
    }

    private RuntimeSnapshot ReadNativeSnapshot()
    {
        var active = _nativeEngine?.Snapshot;
        var passive = _inputMonitor?.Snapshot ?? RuntimeSnapshot.Empty;
        if (active is null)
            return passive;
        return passive.Inputs.Count == 0 ? active : active with { Inputs = [.. active.Inputs, .. passive.Inputs] };
    }

    private void RefreshInputMonitor()
    {
        StopInputMonitor();
        StartInputMonitor();
    }

    private void StartInputMonitor()
    {
        if (_inputMonitorUsers == 0 || _inputMonitor is not null || SelectedGame is not { } game)
            return;
        try
        {
            var settings = NativeSettings(game);
            bool IsCaptured(Guid id) => _nativeEngine is { IsRunning: true } engine && engine.ReadsDevice(id);
            var bindings = NativeDeviceNames(game).Keys.Select(slot => (Slot: slot, Pair: NativeDevicePairing(settings, slot)))
                .Where(item => item.Pair is { } pair && !IsCaptured(pair.InstanceId))
                .ToDictionary(item => item.Slot, item => item.Pair!.InstanceId);
            _monitorNames.Clear();
            foreach (var device in RefreshConnectedDevices().Where(device => !IsVJoy(device)))
            {
                if (bindings.ContainsValue(device.Id) || IsCaptured(device.Id))
                    continue;
                string slot = $"monitor-{device.Id:N}";
                bindings.Add(slot, device.Id);
                _monitorNames.Add(slot, device.Name);
            }
            if (bindings.Count == 0)
                return;
            _inputMonitor = new RuntimeEngine(new RuntimeProfile(), bindings, new WindowsRuntimeOutputSink(),
                new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle());
            _inputMonitor.Start();
        }
        catch (Exception error)
        {
            StopInputMonitor();
            ShowNativeMessage($"Live monitor could not start. {error.Message}");
        }
    }

    private void StopInputMonitor()
    {
        var monitor = _inputMonitor;
        _inputMonitor = null;
        try { monitor?.Dispose(); }
        catch (Exception error) { ShowNativeMessage($"Live monitor could not stop. {error.Message}"); }
    }

    private IReadOnlyList<BindingEdit> NativeGameEdits(GameTarget game, NativePlanSettings settings)
    {
        string scope = ScopeOf(game);
        var desired = settings.GameBindings.ToList();
        foreach (var edit in _plan.Edits.Where(edit => edit.Game == scope && edit.ViaVJoy))
        {
            desired.RemoveAll(previous => previous.Address == edit.Address && SameAction(previous.Action, edit.Action) &&
                previous.RoutedOutput == edit.RoutedOutput && EditActivation(game, previous) == EditActivation(game, edit));
            desired.Add(edit);
        }
        return desired.OrderBy(edit => edit.RemoveInput is null).ToArray();
    }



    private async Task CommitNativeGameExport(string scope, RoutedGameExport export,
        IReadOnlyList<BindingEdit> edits, NativePlanSettings settings)
    {
        if (export.Writes.Count > 0)
        {
            if (export.MsfsCloudVersion is { } version)
            {
                export.EnsureClosed?.Invoke();
                await Task.Run(() => MsfsCloudBindingWrites.Commit(export.Writes, version));
            }
            else
                NativeBindingWrites.Commit(export.Writes, export.EnsureClosed);
        }
        if (export.ProfilePath is not null)
            _plan.SetRoutedProfile(scope, "", export.ProfilePath);
        _plan.Edits.RemoveAll(edit => edit.Game == scope && edits.Contains(edit));
        _plan.SetNativeSettings(scope, settings with { GameBindings = export.ProfilePath is null ? edits.Where(edit => edit.RemoveInput is null).ToArray() : edits });
        InvalidateRoutedGameBindings();
        RefreshNativePlay();
    }

    private static bool VirtualConfigurationChanges(NativePlanSettings settings, DriverVJoyState state) =>
        settings.VJoyEnabled is { } required && required != state.Enabled ||
        (settings.VJoyEnabled != false && (
            settings.VirtualDevices.Any(device => !SameVirtualDevice(state.Devices.FirstOrDefault(item => item.Id == device.Id), device)) ||
            state.Devices.Any(item => settings.DisabledVirtualDevices.Contains(item.Id))));

    private static bool SameVirtualDevice(DriverVJoyDevice? actual, DriverVJoyDevice target) => actual is not null &&
        actual.Id == target.Id && actual.Buttons == target.Buttons && actual.Hats == target.Hats &&
        (actual.Hats == 0 || actual.ContinuousHats == target.ContinuousHats) &&
        actual.Axes.Order().SequenceEqual(target.Axes.Order());

    private static void SetVirtualConfiguration(NativePlanSettings settings, DriverVJoyState current, RuntimeOutput[] outputs)
    {
        bool enabled = settings.VJoyEnabled ?? current.Enabled;
        ValidatePlanVJoyOutputs(settings, outputs, enabled);
        if (enabled && !current.Enabled)
            DriverVJoyConfiguration.SetEnabled(true);
        if (enabled)
        {
            foreach (var device in settings.VirtualDevices)
                DriverVJoyConfiguration.Configure(device, replaceExisting: true);
            foreach (int id in settings.DisabledVirtualDevices)
                DriverVJoyConfiguration.Remove(id);
        }
        else if (current.Enabled)
            DriverVJoyConfiguration.SetEnabled(false);
    }

    private static void RestoreVirtualConfiguration(DriverVJoyState original, NativePlanSettings settings)
    {
        var changed = settings.VirtualDevices.Select(device => device.Id).Concat(settings.DisabledVirtualDevices).ToHashSet();
        var current = DriverVJoyConfiguration.Read();
        if (original.Enabled && !current.Enabled)
            DriverVJoyConfiguration.SetEnabled(true);
        if (!original.Enabled && !current.Enabled)
            return;
        if (!original.Enabled)
        {
            DriverVJoyConfiguration.SetEnabled(false);
            return;
        }
        foreach (int id in changed)
        {
            if (original.Devices.FirstOrDefault(device => device.Id == id) is { } device)
                DriverVJoyConfiguration.Configure(device, replaceExisting: true);
            else
                DriverVJoyConfiguration.Remove(id);
        }
    }

    private static void ValidatePlanVJoyOutputs(NativePlanSettings settings, RuntimeOutput[] outputs, bool enabled)
    {
        if (outputs.Any(output => output.Kind != RuntimeOutputKind.Keyboard &&
            (!enabled || settings.DisabledVirtualDevices.Contains(output.DeviceId))))
            throw new InvalidOperationException("An active route uses a vJoy device disabled by this plan.");
    }

    private static void ValidateNativeOutputs(RuntimeOutput[] outputs, bool deferredVJoy)
    {
        if (outputs.All(output => output.Kind == RuntimeOutputKind.Keyboard))
            return;
        var available = DriverVJoyConfiguration.Read();
        const string closeGame = " Activate with the game closed to apply the plan’s vJoy device settings.";
        if (!available.Enabled)
            throw new InvalidOperationException(deferredVJoy ? "The plan needs vJoy enabled." + closeGame :
                "Enable vJoy in Virtual devices or install it using Install-Drivers.ps1.");
        foreach (var output in outputs.Where(output => output.Kind != RuntimeOutputKind.Keyboard).Distinct())
        {
            var device = available.Devices.FirstOrDefault(device => device.Id == output.DeviceId);
            bool valid = device is not null && (output.Kind switch
            {
                RuntimeOutputKind.Axis => device.Axes.Contains(output.Index),
                RuntimeOutputKind.Button => output.Index <= device.Buttons,
                RuntimeOutputKind.Hat => output.Index <= device.Hats,
                _ => false
            });
            if (!valid)
                throw new InvalidOperationException($"{NativePlayWindow.Describe(output)} is missing." +
                    (deferredVJoy ? closeGame : " Edit the route or configure that vJoy output in Virtual devices."));
        }
    }

    private sealed record PhysicalChoice(JoystickDevice? Device, string Label)
    {
        public override string ToString() => Label;
    }
}
