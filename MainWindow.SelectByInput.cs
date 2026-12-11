using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using VisualControlsBinder.Hardware;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private JoystickCapture? _selectByInputCapture;
    private DispatcherTimer? _selectByInputTimer;
    private bool _selectByInputNeedsBaseline;

    private void ToggleSelectByInput(object sender, RoutedEventArgs e)
    {
        if (_selectByInputCapture is not null)
        {
            StopSelectByInput();
            Notify("Select by input is off.");
            return;
        }
        if (_hardware is not { } hardware || _input is null || ConnectedDevice(hardware) is not { } device)
            return;

        StopLearning();
        UpdateControl();
        try
        {
            _selectByInputCapture = _input.Open(device, new WindowInteropHelper(this).Handle, axes: false);
            _selectByInputTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            _selectByInputTimer.Tick += ReadSelectionInput;
            _selectByInputTimer.Start();
            RefreshSelectByInputButton();
            Notify("Press a button, move a switch or hat, or move an axis deliberately.");
        }
        catch (Exception error)
        {
            StopSelectByInput();
            Notify($"Select by input could not start. {error.Message}");
        }
    }

    private void ReadSelectionInput(object? sender, EventArgs e)
    {
        if (_selectByInputCapture is not { } capture)
            return;
        if (!IsActive)
        {
            _selectByInputNeedsBaseline = true;
            return;
        }
        try
        {
            if (_selectByInputNeedsBaseline)
            {
                if (capture.TryResetBaseline([]))
                    _selectByInputNeedsBaseline = false;
                return;
            }
            if (!capture.TryReadControlChanges(out var changes, TracksButtonRelease))
            {
                StopSelectByInput();
                Notify("Select by input stopped because the controller could not be read.");
                return;
            }
            if (changes.Count > 0)
                SelectFromInput(changes);
        }
        catch (Exception error)
        {
            StopSelectByInput();
            Notify($"Select by input stopped. {error.Message}");
        }
    }

    private bool TracksButtonRelease(int button)
    {
        if (_hardware is not { } hardware)
            return false;
        string layer = Layer == GremlinShiftLayer ? HardwareLayers(hardware)[0] : Layer;
        string token = InputSignal.ButtonRelease(button).Token;
        return _plan.Learned.Any(item => item.Address.Device == hardware.Id && item.Address.Layer == layer && item.Token == token);
    }

    private void SelectFromInput(IReadOnlyList<InputSignal> signals)
    {
        if (_hardware is not { } hardware)
            return;

        var controls = hardware.Controls.Select(control =>
        {
            var address = new ControlAddress(hardware.Id, control.Id, Layer);
            var learned = _plan.GetPhysicalSignal(PhysicalAddress(address, hardware));
            return (Control: control, Address: address, Learned: learned);
        }).ToArray();
        var matches = new HashSet<HardwareControl>();
        foreach (var signal in signals)
        {
            var learned = controls.Where(item => item.Learned == signal).Select(item => item.Control).ToArray();
            matches.UnionWith(learned.Length > 0 ? learned : controls
                .Where(item => item.Learned is null && ReferenceSignal(item.Address, hardware) == signal)
                .Select(item => item.Control));
        }

        if (matches.Count == 1)
        {
            var control = matches.Single();
            if (_control != control)
                RevealControl(control, stopLearning: false);
            Notify($"Selected {control.Name} · {Layer}");
        }
        else
        {
            Notify(matches.Count == 0 ? "That input has no matching control on this layer."
                : "More than one control matched. Use one control at a time, or select it on the photo.");
        }
    }

    private void RefreshSelectByInputButton()
    {
        if (SelectByInputButton is not { } button)
            return;
        bool connected = _input is not null && _hardware is { } hardware && ConnectedDevice(hardware) is not null;
        bool active = _selectByInputCapture is not null;
        button.IsEnabled = connected && !IsGuidedLearning && _capture is null;
        button.ToolTip = !connected ? "Connect the selected controller to select its controls by input."
            : active ? "Click to turn off selecting by input." : "Press or move a mapped control on the selected controller to open it here.";
        MarkCurrent(button, active);
    }

    private void StopSelectByInput()
    {
        _selectByInputTimer?.Stop();
        _selectByInputTimer = null;
        _selectByInputCapture?.Dispose();
        _selectByInputCapture = null;
        _selectByInputNeedsBaseline = false;
        RefreshSelectByInputButton();
    }
}
