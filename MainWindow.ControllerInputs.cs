using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using VisualControlsBinder.Hardware;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private readonly SemaphoreSlim _controllerProfileTransfer = new(1, 1);
    private readonly HashSet<(BindingPlan Plan, string Slot, Guid Device)> _controllerProfileReads = [];
    private DispatcherTimer? _controllerArrivalTimer;
    private bool _closed;

    private void StartControllerArrivalListener()
    {
        if (PresentationSource.FromVisual(this) is HwndSource source)
            source.AddHook(ControllerArrivalMessage);
    }

    private nint ControllerArrivalMessage(nint window, int message, nint eventCode, nint data, ref bool handled)
    {
        const int deviceChange = 0x0219;
        const int nodesChanged = 0x0007;
        if (message == deviceChange && eventCode == nodesChanged)
            ScheduleControllerReadback();
        return 0;
    }

    private void ScheduleControllerReadback()
    {
        if (_closed || !IsLoaded)
            return;
        if (_controllerArrivalTimer is null)
        {
            _controllerArrivalTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _controllerArrivalTimer.Tick += ReadArrivingControllers;
        }
        _controllerArrivalTimer.Stop();
        _controllerArrivalTimer.Start();
    }

    private void ReadArrivingControllers(object? sender, EventArgs e)
    {
        if (_capture is not null || IsGuidedLearning || _startingNative || _exportInProgress)
            return;
        _controllerArrivalTimer?.Stop();
        var previous = _connected.Select(device => (device.Id, device.Product)).ToHashSet();
        try { RefreshConnectedDevices(); }
        catch (Exception error)
        {
            Notify($"Controller detection failed. {error.Message}");
            return;
        }
        var layouts = PlannedLayouts();
        int paired = ControllerPlanInputs.PairAvailable(_plan, layouts, _connected);
        if (paired > 0 || !previous.SetEquals(_connected.Select(device => (device.Id, device.Product))))
        {
            _dcsProfiles.Clear();
            RenderDeviceList();
            RefreshNativePlay();
        }
        QueuePairedControllerReads(layouts, announce: paired > 0);
        _planSetup?.RefreshDetectedControllers();
    }

    private async Task RefreshControllerInputsBeforeUse()
    {
        StopLearning();
        QueuePairedControllerReads(PlannedLayouts(), announce: false);
        if (!_controllerProfileReads.Any(read => ReferenceEquals(read.Plan, _plan)))
            return;
        await _controllerProfileTransfer.WaitAsync();
        _controllerProfileTransfer.Release();
    }

    private void QueuePairedControllerReads(IReadOnlyList<HardwareDefinition> layouts, bool announce = true)
    {
        foreach (var layout in layouts)
            if (ConnectedDevice(layout) is { } device)
                QueueControllerProfileRead(layout, device, announce);
    }

    private void ReadSelectedControllerInputs(object sender, RoutedEventArgs e)
    {
        if (_hardware is { } layout && ConnectedDevice(layout) is { } device)
            QueueControllerProfileRead(layout, device);
    }

    private void RefreshControllerReadButton()
    {
        if (ReadControllerButton is null)
            return;
        var layout = _hardware;
        var device = layout is null ? null : ConnectedDevice(layout);
        bool supported = layout is not null && device is not null && ControllerInputMap.Supports(layout, device);
        ReadControllerButton.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        ReadControllerButton.IsEnabled = supported && !IsGuidedLearning && _capture is null &&
            !_controllerProfileReads.Contains((_plan, layout!.Id, device!.Id));
    }

    private async void QueueControllerProfileRead(HardwareDefinition layout, JoystickDevice device, bool announce = true)
    {
        if (!ControllerInputMap.Supports(layout, device))
            return;
        var plan = _plan;
        var read = (plan, layout.Id, device.Id);
        if (!_controllerProfileReads.Add(read))
            return;

        var original = plan.Learned.Where(item => item.Address.Device == layout.Id).ToArray();
        RefreshControllerReadButton();
        await _controllerProfileTransfer.WaitAsync();
        try
        {
            if (!StillPaired())
                return;
            var mappings = await Task.Run(() => ControllerInputMap.Read(layout, device));
            if (!StillPaired())
                return;
            if (_startingNative || _exportInProgress || _hardware?.Id == layout.Id && (_capture is not null || IsGuidedLearning) ||
                !original.SequenceEqual(plan.Learned.Where(item => item.Address.Device == layout.Id)))
            {
                if (announce)
                    Notify($"{layout.Name} · use Read controller when you're done editing inputs.");
                return;
            }
            var controls = layout.Controls.ToDictionary(control => control.Id, StringComparer.Ordinal);
            foreach (var address in mappings.Keys.ToArray())
                if (plan.UnlearnedSignal(address) is not null || !controls.TryGetValue(address.Control, out var control) ||
                    control.Kind.Equals("axis", StringComparison.OrdinalIgnoreCase) != (mappings[address].Kind == "axis"))
                    mappings.Remove(address);

            int available = mappings.Count;
            var (verified, updated) = ControllerPlanInputs.Apply(plan, layout.Id, HardwareLayers(layout)[0],
                ExistingControllerInputs(layout), mappings, out var replacements);
            if (updated > 0)
            {
                if (!_nativePlanDirty && _liveScope is { } scope &&
                    (plan.NativeSettings(scope).HasDeviceReferences(layout.Id) || plan.GetGremlinShift(scope)?.Address.Device == layout.Id))
                    _nativePlanDirty = _nativeEngine?.UpdatePhysicalInputs(layout.Id, device.Id, replacements) != true ||
                        replacements.Any(change => InputSignal.Parse(change.Key)?.IsButtonOffPosition == true &&
                            InputSignal.Parse(change.Value)?.IsButtonOffPosition != true);
                UpdateControl();
                RefreshNativePlay();
                QueuePatchBayRefresh();
            }
            string conflicts = available > verified ? $" {available - verified} left as configured because they share a routed input." : "";
            if (announce || updated > 0 || conflicts.Length > 0)
                Notify(verified > 0
                    ? $"{layout.Name} · read {verified} physical inputs.{conflicts}"
                    : $"{layout.Name} · no physical inputs to add from this profile.{conflicts}");
        }
        catch (Exception error)
        {
            if (announce && StillPaired())
                Notify($"{layout.Name} · could not read controller inputs. {error.Message}");
        }
        finally
        {
            _controllerProfileTransfer.Release();
            _controllerProfileReads.Remove(read);
            if (!_closed)
                RefreshControllerReadButton();
        }

        bool StillPaired() => !_closed && ReferenceEquals(plan, _plan) &&
            plan.Devices.Any(slot => slot.Id == layout.Id && slot.LayoutId == layout.ModelId &&
                slot.InstanceId == device.Id && slot.ProductId == device.Product) &&
            ConnectedDevice(layout) is not null;
    }

    private Dictionary<ControlAddress, InputSignal> ExistingControllerInputs(HardwareDefinition layout)
    {
        var previous = new Dictionary<ControlAddress, InputSignal>();
        foreach (string layer in HardwareLayers(layout))
            foreach (var control in layout.Controls)
            {
                var address = new ControlAddress(layout.Id, control.Id, layer);
                if ((_plan.GetPhysicalSignal(address) ?? _plan.UnlearnedSignal(address) ?? ReferenceSignal(address, layout)) is { } signal)
                    previous.Add(address, signal);
            }
        return previous;
    }

    private void RememberPhysicalInput(ControlAddress address, InputSignal signal)
    {
        if (_plan.UnlearnedSignal(address) is not null && FindPlannedLayout(address.Device) is { } layout)
        {
            var mappings = new Dictionary<ControlAddress, InputSignal> { [address] = signal };
            var (_, updated) = ControllerPlanInputs.Apply(_plan, address.Device, HardwareLayers(layout)[0],
                ExistingControllerInputs(layout), mappings, out _);
            if (updated > 0)
            {
                NativeReservationInputChanged(address, explicitRoute: true);
                return;
            }
        }
        _plan.Remember(address, signal);
        NativeReservationInputChanged(address, explicitRoute: true);
    }
}
