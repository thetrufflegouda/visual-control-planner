using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using VisualControlsBinder.Hardware;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private enum GuidedPhase { AwaitingArm, Listening, Collecting, Recovering, Suspended }

    private static readonly TimeSpan CollectInterval = TimeSpan.FromMilliseconds(90);
    private const string PrepareLatchingInput = "Move one position away, then click Arm.";
    private const string MoveIntoLatchingPosition = "Move to the highlighted position and hold it until learned.";
    private GuidedInputSweep? _guidedSweep;
    private JoystickCapture? _guidedCapture;
    private DispatcherTimer? _guidedTimer;
    private GuidedPhase _guidedPhase;
    private long _guidedPhaseStarted;
    private string _guidedPrompt = "";

    private bool IsGuidedLearning => _guidedSweep is not null;

    private void ToggleGuidedLearn(object sender, RoutedEventArgs e)
    {
        if (_guidedSweep is { } running)
        {
            StopGuidedLearn();
            UpdateControl();
            Notify(running.Current is null ? CompletionNote(running)
                : $"Guided learn paused · {InputConfigurationCounts(running)}");
            return;
        }
        if (_hardware is not { } layout || _input is null || ConnectedDevice(layout) is not { } device)
            return;
        if (Layer == GremlinShiftLayer)
            LayerPicker.SelectedItem = HardwareLayers(layout)[0];

        var learned = _plan.Learned.Where(item => item.Address.Device == layout.Id && item.Address.Layer == Layer)
            .Where(item => InputSignal.Parse(item.Token) is not null).ToArray();
        var learnedIds = learned.Select(item => item.Address.Control).ToHashSet(StringComparer.Ordinal);
        // Learn the CM3 mode dial once, after the rest of the Mode 1 bank.
        bool cm3 = layout.ModelId == "virpil-cm3";
        var steps = layout.Controls.Where(control => !learnedIds.Contains(control.Id) &&
            !_plan.IsHardwareShift(new ControlAddress(layout.Id, control.Id, Layer)) &&
            (!cm3 || control.Location != "mode" || Layer == "Mode 1"))
            .OrderBy(control => cm3 && control.Location == "mode").ToArray();
        if (steps.Length == 0)
        {
            Notify($"All controls for {Layer} are configured.");
            return;
        }

        StopSelectByInput();
        StopLearning();
        try
        {
            _guidedCapture = _input.Open(device, new WindowInteropHelper(this).Handle, axes: false);
            _guidedSweep = new GuidedInputSweep(steps, learned.Select(item => InputSignal.Parse(item.Token)!.Token));
            _guidedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            _guidedTimer.Tick += ReadGuidedInput;
            ShowGuidedStep();
        }
        catch (Exception error)
        {
            FailGuidedLearn(error);
        }
    }

    private void SkipGuidedInput(object sender, RoutedEventArgs e)
    {
        if (_guidedSweep is not { Current: not null } sweep)
            return;
        sweep.Advance(null);
        ShowGuidedStep(discardPending: true);
    }

    private void ArmInput(object sender, RoutedEventArgs e)
    {
        if (_guidedSweep?.Current is { IsLatchingSwitch: true } && _guidedPhase == GuidedPhase.AwaitingArm)
        {
            if (_guidedCapture?.TryResetBaseline([]) != true)
            {
                SetGuidedPrompt("Could not read the controller. Reconnect it and click Arm again.");
                return;
            }
            _guidedSweep.ClearCandidates();
            SetGuidedPhase(GuidedPhase.Listening);
            SetGuidedPrompt(MoveIntoLatchingPosition);
        }
        else if (_awaitingLearnArm)
        {
            if (_capture?.TryResetBaseline([]) != true)
            {
                InputSummary.Text = "Could not read the controller. Reconnect it and click Arm again.";
                return;
            }
            _awaitingLearnArm = false;
            StartSingleInputTimer(MoveIntoLatchingPosition);
        }
        RefreshGuidedLearnControls();
    }

    private void BackGuidedInput(object sender, RoutedEventArgs e)
    {
        if (_hardware is not { } hardware || _guidedSweep?.Back() is not { } step)
            return;
        if (step.Signal is not null)
        {
            var address = new ControlAddress(hardware.Id, step.Control.Id, Layer);
            if (InputSignal.Parse(step.PreviousToken) is { } previous)
            {
                RememberPhysicalInput(address, previous);
                if (step.WasUnlearned)
                    _plan.Unlearn(address);
            }
            else
                _plan.Learned.RemoveAll(item => item.Address == address);
            NativeReservationInputChanged(address, explicitRoute: true);
        }
        if (step.HardwareShift)
            _plan.SetHardwareShift(new ControlAddress(hardware.Id, step.Control.Id, Layer), false);
        ShowGuidedStep(discardPending: true);
    }

    private void ShowGuidedStep(bool discardPending = false)
    {
        if (_guidedSweep is not { } sweep)
            return;
        if (sweep.Current is not { } control)
        {
            _guidedTimer?.Stop();
            SetGuidedPrompt("Use Back to review the last input, or Done to finish.");
            RefreshGuidedLearnControls();
            Notify(CompletionNote(sweep));
            return;
        }

        // Flush only before manual navigation. A normal advance keeps any fresh buffered
        // presses made as soon as the next control is highlighted.
        if (control.IsLatchingSwitch)
        {
            SetGuidedPhase(GuidedPhase.AwaitingArm);
            _guidedPrompt = PrepareLatchingInput;
        }
        else if (discardPending && _guidedCapture?.TryResetBaseline([]) != true)
        {
            SetGuidedPhase(GuidedPhase.Recovering);
            _guidedPrompt = "Waiting for the controller.";
        }
        else
        {
            SetGuidedPhase(GuidedPhase.Listening);
            _guidedPrompt = GuidedInstruction(control);
        }

        RevealControl(control, stopLearning: false);
        _guidedTimer?.Start();
        RefreshGuidedLearnControls();
        Notify($"Guided learn · {Layer} · {sweep.Number} of {sweep.Count} · {InputConfigurationCounts(sweep)}");
    }

    private void ReadGuidedInput(object? sender, EventArgs e)
    {
        if (_guidedCapture is not { } capture || _guidedSweep is not { Current: { } control } sweep)
            return;
        if (_guidedPhase == GuidedPhase.AwaitingArm)
            return;
        try
        {
            if (!IsActive)
            {
                if (_guidedPhase != GuidedPhase.Suspended)
                {
                    sweep.ClearCandidates();
                    SetGuidedPhase(control.IsLatchingSwitch ? GuidedPhase.AwaitingArm : GuidedPhase.Suspended);
                    SetGuidedPrompt(control.IsLatchingSwitch ? PrepareLatchingInput : "Return to this window to continue.");
                    RefreshGuidedLearnControls();
                }
                return;
            }
            if (_guidedPhase is GuidedPhase.Suspended or GuidedPhase.Recovering)
            {
                if (!capture.TryResetBaseline([]))
                    return;
                SetGuidedPhase(GuidedPhase.Listening);
                SetGuidedPrompt(GuidedInstruction(control));
                return;
            }

            bool axesOnly = control.Kind.Equals("Axis", StringComparison.OrdinalIgnoreCase);
            if (!capture.TryReadChanges(axesOnly, out var changes, axesOnly ? sweep.IsLearned : null))
            {
                sweep.ClearCandidates();
                SetGuidedPhase(control.IsLatchingSwitch ? GuidedPhase.AwaitingArm : GuidedPhase.Recovering);
                SetGuidedPrompt("Waiting for the controller. Reconnect it or cancel and rescan.");
                RefreshGuidedLearnControls();
                return;
            }
            if (axesOnly)
            {
                if (changes.Count == 1)
                    SaveGuidedInput(sweep, control, changes[0]);
                return;
            }
            sweep.Observe(changes, includeLearned: control.IsLatchingSwitch);
            if (_guidedPhase == GuidedPhase.Listening)
            {
                if (sweep.Candidates.Count > 0)
                    SetGuidedPhase(GuidedPhase.Collecting);
                else if (changes.Count > 0 && !IsSecondDetent(control))
                    SetGuidedPrompt("That input is already learned. Try the highlighted gesture.");
                return;
            }
            if (control.IsLatchingSwitch && changes.Count > 0)
                _guidedPhaseStarted = Stopwatch.GetTimestamp();
            var interval = control.IsLatchingSwitch ? LatchingInput.SettleInterval : CollectInterval;
            if (Stopwatch.GetElapsedTime(_guidedPhaseStarted) < interval)
                return;

            var candidates = control.IsLatchingSwitch
                ? LatchingInput.CandidatesAtRest(sweep.Candidates, capture.IsHeld) : sweep.Candidates;
            if (candidates.Count != 1)
            {
                sweep.ClearCandidates();
                SetGuidedPhase(control.IsLatchingSwitch ? GuidedPhase.AwaitingArm : GuidedPhase.Listening);
                SetGuidedPrompt(control.IsLatchingSwitch ? $"Multiple inputs changed. {PrepareLatchingInput}"
                    : "Multiple inputs detected. Release them and try that gesture again.");
                RefreshGuidedLearnControls();
                return;
            }

            var signal = candidates.Single();
            if (sweep.IsLearned(signal))
            {
                sweep.ClearCandidates();
                SetGuidedPhase(GuidedPhase.AwaitingArm);
                SetGuidedPrompt($"That input is already learned. {PrepareLatchingInput}");
                RefreshGuidedLearnControls();
                return;
            }
            SaveGuidedInput(sweep, control, signal);
        }
        catch (Exception error)
        {
            FailGuidedLearn(error);
        }
    }

    private void SaveGuidedInput(GuidedInputSweep sweep, HardwareControl control, InputSignal signal)
    {
        var address = new ControlAddress(_hardware!.Id, control.Id, Layer);
        var unlearned = _plan.UnlearnedSignal(address);
        var previous = _plan.GetSignal(address) ?? unlearned;
        sweep.Advance(signal, previous?.Token, wasUnlearned: unlearned is not null);
        RememberPhysicalInput(address, signal);
        ShowGuidedStep();
    }

    private void SetGuidedPhase(GuidedPhase phase)
    {
        _guidedPhase = phase;
        _guidedPhaseStarted = Stopwatch.GetTimestamp();
    }

    private void SetGuidedPrompt(string prompt)
    {
        _guidedPrompt = prompt;
        InputSummary.Text = prompt;
    }

    private string GuidedInstruction(HardwareControl control)
    {
        if (control.IsLatchingSwitch)
            return MoveIntoLatchingPosition;
        string gesture = IsSecondDetent(control) ? "Pull through to the second detent."
            : control.Id == "trigger-first" ? "Squeeze only to the first detent."
            : control.Kind.Equals("Axis", StringComparison.OrdinalIgnoreCase) ? AxisLearnPrompt
            : "Use the highlighted control and direction.";
        return Layer switch
        {
            "Shift" => $"Keep your shift held. {gesture}",
            _ when Layer.StartsWith("Mode ", StringComparison.Ordinal) => $"Keep the dial on {Layer}. {gesture}",
            _ => gesture
        };
    }

    private static bool IsSecondDetent(HardwareControl control) =>
        control.Id == "trigger-second" || control.Id.EndsWith("stage-2", StringComparison.Ordinal);

    private string CompletionNote(GuidedInputSweep sweep) =>
        $"Guided learn complete · {Layer} · {InputConfigurationCounts(sweep)}";

    private static string InputConfigurationCounts(GuidedInputSweep sweep) => sweep.HardwareShifts == 0
        ? $"{sweep.Learned} learned · {sweep.Skipped} skipped"
        : $"{sweep.Learned} learned · {sweep.HardwareShifts} hardware shift · {sweep.Skipped} skipped";

    private void RefreshGuidedLearnControls()
    {
        if (GuidedLearnButton is null || SkipGuidedInputButton is null || BackGuidedInputButton is null || ArmInputButton is null)
            return;
        GuidedLearnButton.Content = _guidedSweep is null ? "Learn all inputs" : _guidedSweep.Current is null ? "Done" : "Cancel learning";
        GuidedLearnButton.IsEnabled = IsGuidedLearning || (_hardware is { } layout && ConnectedDevice(layout) is not null);
        GuidedLearnButton.ToolTip = _guidedSweep is { } sweep
            ? sweep.Current is null ? "Return to binding with the inputs you just learned." : "End the walkthrough and keep the inputs already learned."
            : GuidedLearnButton.IsEnabled ? "Walk through the unlearned controls on this controller and layer."
            : "Connect and pair the selected controller to learn its inputs.";
        BackGuidedInputButton.Visibility = IsGuidedLearning ? Visibility.Visible : Visibility.Collapsed;
        BackGuidedInputButton.IsEnabled = _guidedSweep?.CanGoBack == true;
        SkipGuidedInputButton.Visibility = _guidedSweep?.Current is not null ? Visibility.Visible : Visibility.Collapsed;
        ArmInputButton.Visibility = _awaitingLearnArm ||
            (_guidedSweep?.Current is not null && _guidedPhase == GuidedPhase.AwaitingArm)
            ? Visibility.Visible : Visibility.Collapsed;
        if (IsGuidedLearning)
        {
            LearnButton.IsEnabled = false;
            LearnButton.ToolTip = "Finish the guided walkthrough to learn a single control.";
            ManualInputButton.IsEnabled = false;
            InputSummary.Text = _guidedPrompt;
        }
    }

    private void FailGuidedLearn(Exception error)
    {
        StopGuidedLearn();
        UpdateControl();
        Notify($"Guided learn stopped. {error.Message}");
    }

    private void StopGuidedLearn()
    {
        _guidedTimer?.Stop();
        _guidedTimer = null;
        _guidedCapture?.Dispose();
        _guidedCapture = null;
        _guidedSweep = null;
        RefreshGuidedLearnControls();
    }
}
