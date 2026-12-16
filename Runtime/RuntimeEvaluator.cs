using System.Globalization;
using System.Diagnostics;
using System.IO;
using VisualControlsBinder.Inputs;

namespace VisualControlsBinder.Runtime;

internal sealed class RuntimeJoystickState
{
    public double?[] Axes { get; } = new double?[8];
    public bool[] Buttons { get; } = new bool[128];
    public int[] Hats { get; } = [-1, -1, -1, -1];
    public int ButtonCount { get; set; }
    public int HatCount { get; set; }
}

internal readonly record struct RuntimeInputValue(string DeviceSlot, string Input, double Value);
internal readonly record struct RuntimeOutputValue(int DeviceId, RuntimeOutputKind Kind, int Index, double Value);

internal sealed record RuntimeSnapshot(
    string Mode,
    IReadOnlyList<RuntimeInputValue> Inputs,
    IReadOnlyList<RuntimeOutputValue> Outputs,
    IReadOnlyList<RuntimeKey> HeldKeys,
    IReadOnlyList<string> DisconnectedSlots,
    string? Error = null)
{
    public string? ScriptMessage { get; init; }
    public static RuntimeSnapshot Empty { get; } = new("", [], [], [], []);
}

internal sealed class RuntimeEvaluator
{
    private const double MinimumDigitalPulseSeconds = 0.024;
    private const int MaximumStackSteps = 128;
    private readonly string baseMode;
    private readonly Dictionary<string, string?> parents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CompiledRoute[]> modeRoutes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<CompiledShift>> modeShifts = new(StringComparer.Ordinal);
    private readonly CompiledRoute[] routes;
    private readonly CompiledShift[] shifts;
    private OutputAddress[] outputs;
    private readonly (RuntimeSource Source, SourceAddress Address)[] physicalInputs;
    private readonly Dictionary<SourceAddress, (RuntimeSource Source, SourceAddress Address)> remappedInputs = [];
    private readonly List<CompiledShift> heldShifts = [];
    private readonly Dictionary<OutputAddress, double> desired = [];
    private readonly Dictionary<OutputAddress, double> sent = [];
    private readonly Dictionary<OutputAddress, double> releaseAfter = [];
    private readonly HashSet<OutputAddress> stretchButtons = [];
    private readonly Dictionary<RuntimeOutput, MacroPlayback> macros = new(ReferenceEqualityComparer.Instance);
    private int frame;
    private readonly HashSet<RuntimeKey> desiredKeys = [];
    private readonly List<RuntimeKey> keyOrder = [];
    private readonly List<RuntimeKey> sentKeys = [];
    private readonly Dictionary<RuntimeKey, double> keyReleaseAfter = [];
    private readonly HashSet<RuntimeKey> stretchKeys = [];
    private string selectedMode;
    private bool initialFrame = true;
    private bool keyboardArmed;
    private CompiledRoute? previewStage;
    private double? previewValue;

    private readonly List<RuntimeScript> transforms = [];
    private readonly IReadOnlyList<RuntimeScript> scripts;
    private PythonWorker? python;
    internal IEnumerable<RuntimeScript> AllScripts => transforms.Concat(scripts);
    internal void StartScripts(PythonWorker worker)
    {
        int id = 0;
        foreach (var script in AllScripts)
        {
            worker.Load(id, script, id < transforms.Count);
            id++;
        }
        python = worker;
    }

    public RuntimeEvaluator(RuntimeProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.BaseMode) || profile.Modes is null || profile.Routes is null || profile.Shifts is null)
            throw new InvalidDataException("The input profile is incomplete.");

        baseMode = selectedMode = ActiveMode = profile.BaseMode;
        foreach (RuntimeMode mode in profile.Modes)
            if (mode is null || string.IsNullOrWhiteSpace(mode.Name) || !parents.TryAdd(mode.Name, mode.Parent))
                throw new InvalidDataException("Each input mode needs a unique name.");
        parents.TryAdd(baseMode, null);
        foreach (string mode in parents.Keys)
            _ = ModeChain(mode).ToArray();

        routes = profile.Routes.Select(Compile).ToArray();
        scripts = profile.Scripts ?? throw new InvalidDataException("Missing script list.");
        foreach (var script in AllScripts)
        {
            if (script is not { Code.Length: > 0 and <= 100000, Name.Length: > 0 and <= 100, Inputs: not null, Outputs: not null, Settings: not null })
                throw new InvalidDataException("Invalid Python script or script settings.");
            foreach (var source in script.Inputs.Values) PythonWorker.InputPort(source);
            foreach (var output in script.Outputs.Values)
                if (Validate(output).Kind == RuntimeOutputKind.Keyboard)
                    throw new InvalidDataException("Plan scripts need vJoy destinations.");
        }
        shifts = profile.Shifts.Select(Compile).ToArray();
        if (shifts.Select(shift => (shift.Source, shift.Setting.SourceMode)).Distinct().Count() != shifts.Length)
            throw new InvalidDataException("A physical input can switch modes once per input mode.");

        foreach (string mode in parents.Keys)
        {
            var sources = new HashSet<SourceAddress>();
            List<CompiledRoute> effective = [];
            var assignedShifts = new HashSet<SourceAddress>();
            var activeShifts = new HashSet<CompiledShift>();
            foreach (string inherited in ModeChain(mode))
            {
                foreach (var group in routes.Where(route => (route.Setting.Mode ?? baseMode) == inherited).GroupBy(route => route.Source))
                    if (sources.Add(group.Key))
                        effective.AddRange(group);
                foreach (CompiledShift shift in shifts)
                    if (shift.Setting.SourceMode == inherited && assignedShifts.Add(shift.Source))
                        activeShifts.Add(shift);
            }
            foreach (CompiledShift shift in shifts)
                if (shift.Setting.SourceMode is null && assignedShifts.Add(shift.Source))
                    activeShifts.Add(shift);
            modeRoutes.Add(mode, effective.ToArray());
            modeShifts.Add(mode, activeShifts);
        }

        physicalInputs = profile.Routes.SelectMany(RuntimeStack.Sources)
            .Concat(scripts.SelectMany(s => s.Inputs.Values))
            .Concat(profile.Shifts.Select(shift => shift.Source)).Distinct()
            .Select(source => (source, SourceAddress.Parse(source))).ToArray();
        SourceSlots = physicalInputs.Select(input => input.Address.DeviceSlot).Distinct(StringComparer.Ordinal).ToArray();
        outputs = profile.Routes.SelectMany(RuntimeStack.Outputs)
            .Concat(scripts.SelectMany(s => s.Outputs.Values))
            .Where(output => output.Kind != RuntimeOutputKind.Keyboard).Select(Address).Distinct().ToArray();
        VirtualDevices = outputs.Select(output => output.Device).Distinct().Order().ToArray();
    }

    // Called on the input worker between frames. Keep shift, macro and curve state intact.
    internal bool RetargetAxes(string mode, IReadOnlyDictionary<RuntimeOutput, RuntimeOutput> replacements)
    {
        var pending = new Dictionary<CompiledRoute, RuntimeOutput>();
        foreach (var root in routes.Where(r => (r.Setting.Mode ?? baseMode) == mode))
        {
            var end = root;
            while (end.Next != null) end = end.Next;
            if (end.Output is { Kind: RuntimeOutputKind.Axis } old && replacements.TryGetValue(old, out var target))
            {
                if (target.Kind != RuntimeOutputKind.Axis || !VirtualDevices.Contains(target.DeviceId)) return false;
                pending[end] = target;
            }
        }
        if (pending.Count != replacements.Count || pending.Keys.Select(r => r.Output).Distinct().Count() != replacements.Count)
            return false;
        foreach (var (route, output) in pending) route.Output = output;
        // Keep sending neutral to vacated axes until this controller is released.
        outputs = outputs.Concat(pending.Values.Select(Address)).Distinct().ToArray();
        return true;
    }

    public string ActiveMode { get; private set; }
    // Pulse timing needs a finer system timer than the default 15.6 ms tick.
    public bool NeedsFineTiming => routes.Any(UsesPulses);

    private static bool UsesPulses(CompiledRoute? route) => route is not null &&
        (route.Setting.Kind == RuntimeRouteKind.PulsedAxis || UsesPulses(route.Next) || UsesPulses(route.Branch));
    public IReadOnlyList<string> SourceSlots { get; }
    public IReadOnlyList<int> VirtualDevices { get; }

    public void Step(IReadOnlyDictionary<string, RuntimeJoystickState> inputs, IRuntimeOutputSink sink,
        TimeSpan time, TimeSpan elapsed, bool forceRelease = false)
    {
        string previousMode = ActiveMode;
        UpdateMode(inputs);
        forceRelease |= previousMode != ActiveMode;
        desired.Clear();
        frame++;
        if (forceRelease)
            macros.Clear();
        desiredKeys.Clear();
        keyOrder.Clear();
        stretchButtons.Clear();
        stretchKeys.Clear();
        foreach (CompiledRoute route in routes)
            route.Evaluated = false;
        foreach (CompiledRoute route in modeRoutes[ActiveMode])
        {
            route.Evaluated = true;
            Evaluate(route, inputs, time.TotalSeconds, elapsed.TotalSeconds);
        }
        foreach (CompiledRoute route in routes)
            if (!route.Evaluated)
                route.Reset();

        if (python != null)
        {
            for (int i = 0; i < scripts.Count; i++)
            {
                var script = scripts[i];
                var values = new Dictionary<string, double>();
                foreach (var (key, input) in script.Inputs)
                    if (TryRead(inputs, SourceAddress.Parse(input), out var reading)) values[key] = reading;
                var result = python.Send(new { id = i + transforms.Count, mode = ActiveMode, dt = elapsed.TotalSeconds,
                    values = values.Count == script.Inputs.Count ? values : null }, script.Name);
                foreach (var item in result.EnumerateObject())
                {
                    var output = script.Outputs[item.Name];
                    double reading = item.Value.GetDouble();
                    if (!double.IsFinite(reading)) throw new InvalidDataException("Invalid script output.");
                    if (output.Kind == RuntimeOutputKind.Button) EmitDigital(output, reading > 0, true);
                    else if (output.Kind != RuntimeOutputKind.Hat || reading >= 0) Emit(output, reading);
                }
            }
        }

        foreach (OutputAddress output in outputs)
        {
            double value = desired.GetValueOrDefault(output, output.Kind == RuntimeOutputKind.Hat ? -1 :
                output.Kind == RuntimeOutputKind.Axis ? sink.NeutralAxis(output.Index) : 0);
            if (output.Kind == RuntimeOutputKind.Button)
            {
                if (value > 0 && sent.GetValueOrDefault(output) == 0 && stretchButtons.Contains(output))
                    releaseAfter[output] = time.TotalSeconds + MinimumDigitalPulseSeconds;
                if (value == 0 && !forceRelease && time.TotalSeconds < releaseAfter.GetValueOrDefault(output))
                    value = 1;
                if (value == 0)
                    releaseAfter.Remove(output);
            }
            Write(sink, output, value);
        }

        if (macros.Count > 0)
            foreach (var pair in macros)
                if (pair.Value.Frame != frame)
                    macros.Remove(pair.Key);

        // Require a neutral frame before sending the first key after activation.
        keyboardArmed |= desiredKeys.Count == 0;
        if (keyboardArmed)
            SyncKeyboard(sink, time.TotalSeconds, forceRelease);
        sink.Flush();
    }

    public RuntimeSnapshot Snapshot(IReadOnlyDictionary<string, RuntimeJoystickState> inputs, IReadOnlyList<string> disconnected)
    {
        List<RuntimeInputValue> source = [];
        foreach (var (slot, state) in inputs)
        {
            for (int i = 0; i < state.Axes.Length; i++)
                if (state.Axes[i] is { } value)
                    source.Add(new RuntimeInputValue(slot, InputSignal.Axis(i + 1).Token, value));
            for (int i = 0; i < state.ButtonCount; i++)
                source.Add(new RuntimeInputValue(slot, $"button{i + 1}", state.Buttons[i] ? 1 : 0));
            for (int i = 0; i < state.HatCount; i++)
                source.Add(new RuntimeInputValue(slot, $"hat{i + 1}", state.Hats[i]));
        }
        RuntimeOutputValue[] output = sent.Select(pair =>
            new RuntimeOutputValue(pair.Key.Device, pair.Key.Kind, pair.Key.Index, pair.Value)).ToArray();
        return new RuntimeSnapshot(ActiveMode, source, output, sentKeys.ToArray(), disconnected) { ScriptMessage = python?.LastMessage };
    }

    public void RequireSources(IReadOnlyDictionary<string, RuntimeJoystickState> inputs)
    {
        foreach (var (source, address) in physicalInputs)
            if (!TryRead(inputs, address, out _))
                throw new InvalidOperationException($"Controller slot {source.DeviceSlot} does not report {source.Input}.");
    }

    public void UpdatePhysicalInputs(string slot, IReadOnlyDictionary<string, string> replacements)
    {
        foreach (var (source, address) in physicalInputs)
        {
            if (source.DeviceSlot != slot)
                continue;
            var current = remappedInputs.TryGetValue(address, out var remapped) ? remapped.Source : source;
            if (!replacements.TryGetValue(current.Input, out string? input))
                continue;
            var updated = current with { Input = input };
            var target = SourceAddress.Parse(updated);
            if (address.IsDigital != target.IsDigital || (address.Kind == SignalKind.Axis) != (target.Kind == SignalKind.Axis))
                continue;
            if (target == address)
                remappedInputs.Remove(address);
            else
                remappedInputs[address] = (updated, target);
        }
    }

    private void UpdateMode(IReadOnlyDictionary<string, RuntimeJoystickState> inputs)
    {
        var activeShifts = modeShifts[ActiveMode];
        foreach (CompiledShift shift in shifts)
        {
            bool available = TryRead(inputs, shift.Source, out double input);
            bool pressed = available && input > 0;
            bool canActivate = activeShifts.Contains(shift);
            if (!pressed && shift.Pressed)
                heldShifts.Remove(shift);
            if (!initialFrame && shift.Available && pressed && !shift.Pressed && canActivate)
            {
                switch (shift.Setting.Kind)
                {
                    case RuntimeShiftKind.Hold:
                        heldShifts.Add(shift);
                        break;
                    case RuntimeShiftKind.Toggle:
                        selectedMode = selectedMode == shift.Setting.TargetMode
                            ? parents[shift.Setting.TargetMode] ?? baseMode : shift.Setting.TargetMode;
                        break;
                    case RuntimeShiftKind.Switch:
                        selectedMode = shift.Setting.TargetMode;
                        break;
                }
            }
            shift.Pressed = pressed;
            shift.Available = available;
        }
        ActiveMode = heldShifts.Count > 0 ? heldShifts[^1].Setting.TargetMode : selectedMode;
        initialFrame = false;
    }

    private void Evaluate(CompiledRoute route, IReadOnlyDictionary<string, RuntimeJoystickState> inputs, double time, double elapsed)
    {
        if (!TryRead(inputs, route.Source, out double source))
        {
            route.Reset();
            return;
        }
        EvaluateStage(route, source, inputs, time, elapsed, route.Source.IsDigital);
    }

    private void EvaluateStage(CompiledRoute route, double source, IReadOnlyDictionary<string, RuntimeJoystickState> inputs,
        double time, double elapsed, bool hardwarePulse)
    {
        if (ReferenceEquals(route, previewStage))
        {
            previewValue = source;
            return;
        }

        double second = 0;
        if (route.Secondary is { } secondary && !TryRead(inputs, secondary, out second))
        {
            route.Reset();
            return;
        }

        RuntimeRoute setting = route.Setting;
        double value = route.Curve?.Apply(source) ?? source;
        if (python != null && setting.Script is { } script)
        {
            value = python.Send(new { id = route.ScriptId, mode = ActiveMode, dt = elapsed, value }, script.Name).GetDouble();
            if (!double.IsFinite(value) || route.OutputSignal == SignalKind.Hat && (value < -1 || value >= 36000 || value != Math.Truncate(value)))
                throw new InvalidDataException($"Invalid return value from {script.Name}.");
            if (route.OutputSignal == SignalKind.Axis) value = Math.Clamp(value, -1, 1);
        }
        if (!route.Available)
        {
            route.Available = true;
            route.Axis = setting.InitialValue;
            route.LastAxis = value;
            route.SuppressUntilRelease = hardwarePulse && (source > 0 || second > 0);
        }
        if (route.SuppressUntilRelease)
        {
            route.SuppressUntilRelease = source > 0 || second > 0;
            if (route.SuppressUntilRelease)
                return;
        }

        var (primary, alternate) = Transform(route, value, source, second, time, elapsed);
        bool stretch = hardwarePulse && setting.Kind == RuntimeRouteKind.PassThrough;
        SendStageValue(route.Next, route.Output, route.OutputSignal, primary, inputs, time, elapsed, stretch);
        SendStageValue(route.Branch, route.Alternate, route.OutputSignal, alternate, inputs, time, elapsed, false);
    }

    private void SendStageValue(CompiledRoute? next, RuntimeOutput? terminal, SignalKind signal, double value,
        IReadOnlyDictionary<string, RuntimeJoystickState> inputs, double time, double elapsed, bool stretch)
    {
        if (signal == SignalKind.Axis)
            value = Math.Clamp(value, -1, 1);
        if (next is not null)
            EvaluateStage(next, value, inputs, time, elapsed, stretch);
        else if (terminal is not null)
        {
            if (signal is SignalKind.Button or SignalKind.HatDirection)
            {
                if (terminal.Macro is { } macro)
                {
                    if (!macros.TryGetValue(terminal, out var playback))
                        macros.Add(terminal, playback = new MacroPlayback());
                    playback.Frame = frame;
                    foreach (var key in playback.Tick(macro, value > 0, time, keyboardArmed))
                        if (desiredKeys.Add(key))
                            keyOrder.Add(key);
                }
                else
                    EmitDigital(terminal, value > 0, stretch);
            }
            else
                Emit(terminal, value);
        }
    }

    private static (double Primary, double Alternate) Transform(CompiledRoute route, double value, double source, double second,
        double time, double elapsed)
    {
        RuntimeRoute setting = route.Setting;
        switch (setting.Kind)
        {
            case RuntimeRouteKind.PassThrough:
                return (value, 0);
            case RuntimeRouteKind.MergeAxes:
                double merged = Merge(setting.Merge, source, second);
                return (route.Curve?.Apply(merged) ?? merged, 0);
            case RuntimeRouteKind.SplitAxis:
                return (value <= setting.SplitPoint ? -1 : 2 * (value - setting.SplitPoint) / (1 - setting.SplitPoint) - 1,
                    value >= setting.SplitPoint ? -1 : 2 * (setting.SplitPoint - value) / (setting.SplitPoint + 1) - 1);
            case RuntimeRouteKind.AxisToButtons:
                EvaluateAxisButtons(route, value);
                return (route.High ? 1 : 0, route.Low ? 1 : 0);
            case RuntimeRouteKind.AxisDeltaToButtons:
                EvaluateAxisDelta(route, value, time);
                return (route.Pulse > 0 ? 1 : 0, route.Pulse < 0 ? 1 : 0);
            case RuntimeRouteKind.ButtonsToAxis:
                EvaluateButtonsToAxis(route, source > 0, second > 0, time, elapsed);
                return (route.Axis, 0);
            case RuntimeRouteKind.RelativeAxis:
                return (AdvanceRelativeAxis(route, value, elapsed), 0);
            case RuntimeRouteKind.AxesToRelativeAxis:
                double increase = AxisTravel(value, setting.AxisActivation);
                double decrease = AxisTravel(second, setting.SecondaryAxisActivation);
                UpdateAxisThresholds(route, increase, decrease);
                int direction = (route.High ? 1 : 0) - (route.Low ? 1 : 0);
                return (AdvanceRelativeAxis(route, direction, elapsed), 0);
            case RuntimeRouteKind.TapHold:
                return EvaluateTapHold(route, source > 0, time);
            case RuntimeRouteKind.PulsedAxis:
                return (EvaluatePulsedAxis(route, value, time), 0);
            default:
                throw new InvalidOperationException("The input route contains an unsupported transform.");
        }
    }

    private static void EvaluateAxisButtons(CompiledRoute route, double value)
    {
        RuntimeRoute setting = route.Setting;
        bool highFirst = setting.AxisButtonDirection == RuntimeAxisButtonDirection.High;
        double high = AxisTravel(value, setting.AxisCenter, 1);
        double low = AxisTravel(value, setting.AxisCenter, -1);
        UpdateAxisThresholds(route, highFirst ? high : low, highFirst ? low : high);
    }

    private static void UpdateAxisThresholds(CompiledRoute route, double primary, double secondary)
    {
        RuntimeRoute setting = route.Setting;
        route.High = primary > 0 && primary >= (route.High ? setting.ReleaseThreshold : setting.Threshold);
        double press = setting.SecondaryThreshold ?? setting.Threshold;
        double release = setting.SecondaryReleaseThreshold ?? setting.ReleaseThreshold;
        route.Low = secondary > 0 && secondary >= (route.Low ? release : press);
    }

    private static double AxisTravel(double value, RuntimeAxisActivation activation) => activation switch
    {
        RuntimeAxisActivation.FromMinimum => AxisTravel(value, -1, 1),
        RuntimeAxisActivation.FromMaximum => AxisTravel(value, 1, -1),
        RuntimeAxisActivation.FromCenterHigh => AxisTravel(value, 0, 1),
        _ => AxisTravel(value, 0, -1)
    };

    private static double AxisTravel(double value, double rest, int direction)
    {
        double travel = (value - rest) * direction;
        return travel > 0 ? travel / (1 - rest * direction) : 0;
    }

    private static double AdvanceRelativeAxis(CompiledRoute route, double direction, double elapsed)
    {
        route.Axis = Math.Clamp(route.Axis + direction * route.Setting.Rate * elapsed, -1, 1);
        return route.Axis;
    }

    private static void EvaluateAxisDelta(CompiledRoute route, double value, double time)
    {
        RuntimeRoute setting = route.Setting;
        route.PendingMovement += value - route.LastAxis;
        route.LastAxis = value;
        int count = (int)(route.PendingMovement / setting.Threshold);
        route.PendingMovement -= count * setting.Threshold;
        for (int i = 0; i < Math.Abs(count) && route.PendingPulses.Count < 32; i++)
            route.PendingPulses.Enqueue(Math.Sign(count));

        if (route.Pulse != 0 && time >= route.PulseEnds)
        {
            route.Pulse = 0;
            route.CanPulseAt = time + 0.01;
        }
        while (route.Pulse == 0 && time >= route.CanPulseAt && route.PendingPulses.TryDequeue(out int direction))
        {
            if (direction < 0 && !route.HasAlternate) continue;
            route.Pulse = direction;
            route.PulseEnds = time + Math.Max(MinimumDigitalPulseSeconds, setting.PulseMilliseconds / 1000d);
        }
    }

    private static void EvaluateButtonsToAxis(CompiledRoute route, bool up, bool down, double time, double elapsed)
    {
        RuntimeRoute setting = route.Setting;
        int direction = (up ? 1 : 0) - (down ? 1 : 0);
        if (direction != route.Direction)
        {
            bool newPress = direction > 0 ? !route.High : !route.Low;
            if (newPress)
                route.Axis += direction * setting.Step;
            route.Direction = direction;
            route.PressedAt = time;
        }
        else if (time - route.PressedAt >= setting.HoldMilliseconds / 1000d)
        {
            route.Axis += direction * setting.Rate * elapsed;
        }
        route.High = up;
        route.Low = down;
        route.Axis = Math.Clamp(route.Axis, -1, 1);
    }

    private static (double Primary, double Alternate) EvaluateTapHold(CompiledRoute route, bool pressed, double time)
    {
        RuntimeRoute setting = route.Setting;
        if (pressed && !route.High)
            route.PressedAt = time;
        bool longPress = time - route.PressedAt >= setting.HoldMilliseconds / 1000d;
        if (!pressed && route.High && !longPress)
            route.PulseEnds = time + Math.Max(MinimumDigitalPulseSeconds, setting.PulseMilliseconds / 1000d);
        route.High = pressed;
        return (time < route.PulseEnds ? 1 : 0, pressed && longPress ? 1 : 0);
    }

    private sealed class MacroPlayback
    {
        public int Frame;
        private bool neutral, down, paused;
        private int step = -1, repeats;
        private double deadline;

        public IReadOnlyList<RuntimeKey> Tick(KeyboardMacro macro, bool pressed, double now, bool armed)
        {
            neutral |= !pressed;
            if (armed && neutral && pressed && !down && step < 0)
            {
                step = repeats = 0;
                paused = false;
                deadline = now + macro.Steps[0].HoldMs / 1000d;
            }
            down = pressed;
            if (!pressed && macro.Repetitions == 0)
                step = -1;
            if (step < 0)
                return [];
            if (now >= deadline)
            {
                if (!paused)
                {
                    paused = true;
                    deadline = now + macro.Steps[step].PauseMs / 1000d;
                    return [];
                }
                if (++step == macro.Steps.Count)
                {
                    step = 0;
                    if (macro.Repetitions > 0 && ++repeats >= macro.Repetitions)
                    {
                        step = -1;
                        return [];
                    }
                }
                paused = false;
                deadline = now + macro.Steps[step].HoldMs / 1000d;
            }
            return paused ? [] : macro.Steps[step].Keys;
        }
    }

    // Drives a game control that only reads full deflection: the output jumps to the end in the axis
    // direction for a share of each period that grows with deflection. Pulses shorter than the minimum
    // keep the minimum length and come less often, and a new deflection starts a pulse at once.
    private static double EvaluatePulsedAxis(CompiledRoute route, double value, double time)
    {
        RuntimeRoute setting = route.Setting;
        int direction = Math.Sign(value);
        double duty = Math.Min(1, Math.Abs(value) / setting.Threshold);
        if (direction == 0 || duty <= 0)
        {
            route.Direction = 0;
            return 0;
        }
        if (direction != route.Direction)
        {
            route.Direction = direction;
            route.PressedAt = time;
        }
        double minimum = Math.Max(MinimumDigitalPulseSeconds, setting.PulseMilliseconds / 1000d);
        double on = duty * setting.PulsePeriodMilliseconds / 1000d;
        double cycle = setting.PulsePeriodMilliseconds / 1000d;
        if (on < minimum)
            (on, cycle) = (minimum, Math.Min(RuntimePulsedAxis.MaximumCycleSeconds, minimum / duty));
        if (duty >= 1 || cycle - on < minimum / 2)
            return direction;
        if (time - route.PressedAt >= cycle)
            route.PressedAt += cycle * Math.Floor((time - route.PressedAt) / cycle);
        return time - route.PressedAt < on ? direction : 0;
    }

    private void EmitDigital(RuntimeOutput output, bool pressed, bool stretch = false)
    {
        if (!pressed) return;
        if (output.Kind == RuntimeOutputKind.Keyboard)
        {
            foreach (RuntimeKey key in output.Keys)
            {
                if (desiredKeys.Add(key))
                    keyOrder.Add(key);
                if (stretch)
                    stretchKeys.Add(key);
            }
        }
        else
        {
            Emit(output, output.Kind == RuntimeOutputKind.Hat ? output.HatAngle : 1);
            if (stretch && output.Kind == RuntimeOutputKind.Button)
                stretchButtons.Add(Address(output));
        }
    }

    private void Emit(RuntimeOutput output, double value)
    {
        var address = new OutputAddress(output.DeviceId, output.Kind, output.Index);
        if (output.Kind == RuntimeOutputKind.Hat && desired.TryGetValue(address, out double angle))
            value = MergeHat((int)angle, (int)value);
        // Mode order and route order choose the first writer for an absolute axis.
        if (output.Kind != RuntimeOutputKind.Axis || !desired.ContainsKey(address))
            desired[address] = output.Kind == RuntimeOutputKind.Axis ? Math.Clamp(value, -1, 1) : value;
    }

    private void Write(IRuntimeOutputSink sink, OutputAddress output, double value)
    {
        if (sent.TryGetValue(output, out double previous) && value == previous)
            return;
        switch (output.Kind)
        {
            case RuntimeOutputKind.Axis: sink.SetAxis(output.Device, output.Index, value); break;
            case RuntimeOutputKind.Button: sink.SetButton(output.Device, output.Index, value > 0); break;
            case RuntimeOutputKind.Hat: sink.SetHat(output.Device, output.Index, (int)value); break;
        }
        sent[output] = value;
    }

    private void SyncKeyboard(IRuntimeOutputSink sink, double time, bool forceRelease)
    {
        for (int i = sentKeys.Count - 1; i >= 0; i--)
        {
            RuntimeKey key = sentKeys[i];
            if (desiredKeys.Contains(key) || (!forceRelease && time < keyReleaseAfter.GetValueOrDefault(key))) continue;
            sink.SetKey(key, false);
            sentKeys.RemoveAt(i);
            keyReleaseAfter.Remove(key);
        }
        foreach (RuntimeKey key in keyOrder)
        {
            if (sentKeys.Contains(key)) continue;
            sink.SetKey(key, true);
            sentKeys.Add(key);
            if (stretchKeys.Contains(key))
                keyReleaseAfter[key] = time + MinimumDigitalPulseSeconds;
        }
    }

    private IEnumerable<string> ModeChain(string mode)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (string? current = mode; current is not null; current = parents[current])
        {
            if (!parents.ContainsKey(current) || !visited.Add(current))
                throw new InvalidDataException($"The input mode {mode} has an invalid parent chain.");
            yield return current;
        }
    }

    private CompiledRoute Compile(RuntimeRoute route)
    {
        if (route is null || !parents.ContainsKey(route.Mode ?? baseMode))
            throw new InvalidDataException("An input route references an unknown mode.");
        SourceAddress source = SourceAddress.Parse(route.Source);
        if (route.Stack is null)
            throw new InvalidDataException("The input route has an incomplete stack.");
        if (route.Stack.Count == 0)
            return CompileStage(route, source);

        int steps = 0;
        return CompileStack(route.Stack, 0, source, route.Mode, ref steps);
    }

    private CompiledRoute CompileStack(IReadOnlyList<RuntimeStackStep> stack, int index, SourceAddress source,
        string? mode, ref int steps)
    {
        if (++steps > MaximumStackSteps)
            throw new InvalidDataException($"An input stack can contain up to {MaximumStackSteps} stages.");
        RuntimeStackStep step = stack[index];
        if (step?.Transform is not { Stack.Count: 0 } transform || step.SecondaryBranch is null)
            throw new InvalidDataException("The input stack contains an incomplete stage.");

        var continuation = new SourceAddress("", OutputSignal(transform.Kind, source.Kind), 0);
        var next = index + 1 < stack.Count ? CompileStack(stack, index + 1, continuation, mode, ref steps) : null;
        var branch = step.SecondaryBranch.Count > 0 ? CompileStack(step.SecondaryBranch, 0, continuation, mode, ref steps) : null;
        return CompileStage(transform with { Mode = mode }, source, next, branch);
    }

    private CompiledRoute CompileStage(RuntimeRoute route, SourceAddress source, CompiledRoute? next = null, CompiledRoute? branch = null)
    {
        var output = next is null ? Validate(route.Output) : null;
        var alternate = branch is null && route.SecondaryOutput is { } destination ? Validate(destination) : null;
        var signal = OutputSignal(route.Kind, source.Kind);
        bool hasAlternate = alternate is not null || branch is not null;
        SourceAddress? secondary = route.Secondary is null ? null : SourceAddress.Parse(route.Secondary);
        if (source == secondary || route.HoldMilliseconds is < 0 or > 10_000 || route.PulseMilliseconds is < 10 or > 10_000 ||
            route.Step is not (>= 0 and <= 2) || route.Rate is not (>= 0 and <= 100) ||
            route.InitialValue is not (>= -1 and <= 1))
            throw new InvalidDataException("An input route has invalid timing or step settings.");

        bool axisSource = source.Kind == SignalKind.Axis;
        bool valid = route.Kind switch
        {
            RuntimeRouteKind.PassThrough => secondary is null && !hasAlternate,
            RuntimeRouteKind.MergeAxes => axisSource && secondary?.Kind == SignalKind.Axis && !hasAlternate &&
                Enum.IsDefined(route.Merge),
            RuntimeRouteKind.SplitAxis => axisSource && secondary is null && hasAlternate &&
                (output is null || alternate is null || Address(output) != Address(alternate)) && route.SplitPoint is > -1 and < 1,
            RuntimeRouteKind.AxisToButtons => axisSource && secondary is null &&
                Enum.IsDefined(route.AxisButtonDirection) && route.AxisCenter is >= -1 and <= 1 &&
                ValidThresholds(route.Threshold, route.ReleaseThreshold) &&
                (!hasAlternate || ValidSecondaryThresholds(route)),
            RuntimeRouteKind.AxisDeltaToButtons => axisSource && secondary is null &&
                route.Threshold is >= 0.001 and <= 2,
            RuntimeRouteKind.ButtonsToAxis => source.IsDigital && (secondary is null || secondary.Value.IsDigital) && !hasAlternate,
            RuntimeRouteKind.RelativeAxis => axisSource && secondary is null && !hasAlternate,
            RuntimeRouteKind.AxesToRelativeAxis => axisSource && secondary?.Kind == SignalKind.Axis && !hasAlternate &&
                Enum.IsDefined(route.AxisActivation) && Enum.IsDefined(route.SecondaryAxisActivation) && route.Rate > 0 &&
                ValidThresholds(route.Threshold, route.ReleaseThreshold) && ValidSecondaryThresholds(route),
            RuntimeRouteKind.TapHold => source.IsDigital && secondary is null && hasAlternate,
            RuntimeRouteKind.PulsedAxis => axisSource && secondary is null && !hasAlternate && route.Threshold is > 0 and <= 1 &&
                route.PulsePeriodMilliseconds is >= RuntimePulsedAxis.MinimumPeriodMilliseconds and <= 10_000,
            _ => false
        };
        if (!valid || (route.Curve is not null && !axisSource) || !OutputFitsSignal(output, signal) || !OutputFitsSignal(alternate, signal))
        {
            string label = route.Label ?? route.Source?.Input ?? route.Kind.ToString();
            throw new InvalidDataException($"The inputs and outputs for {label} do not match the selected route.");
        }

        var transfer = route.Curve is { } curve ? new RuntimeAxisTransfer(curve) : null;
        var stage = new CompiledRoute(route, source, secondary, transfer, signal, output, alternate, next, branch);
        if (route.Script is { } script)
        {
            if (route.Kind != RuntimeRouteKind.PassThrough || script.Inputs?.Count != 0 || script.Outputs?.Count != 0)
                throw new InvalidDataException("A Python step transforms only its incoming value.");
            stage.ScriptId = transforms.Count;
            transforms.Add(script);
        }
        return stage;
    }

    private static SignalKind OutputSignal(RuntimeRouteKind kind, SignalKind input) => kind switch
    {
        RuntimeRouteKind.PassThrough => input,
        RuntimeRouteKind.AxisToButtons or RuntimeRouteKind.AxisDeltaToButtons or RuntimeRouteKind.TapHold => SignalKind.Button,
        _ => SignalKind.Axis
    };

    private static bool OutputFitsSignal(RuntimeOutput? output, SignalKind signal)
    {
        if (output is null) return true;
        return signal switch
        {
            SignalKind.Axis => output.Kind == RuntimeOutputKind.Axis,
            SignalKind.Hat => output.Kind == RuntimeOutputKind.Hat,
            _ => output.Kind != RuntimeOutputKind.Axis
        };
    }

    private static bool ValidThresholds(double press, double release) => press is > 0 and <= 1 && release >= 0 && release <= press;

    private static bool ValidSecondaryThresholds(RuntimeRoute route) =>
        ValidThresholds(route.SecondaryThreshold ?? route.Threshold, route.SecondaryReleaseThreshold ?? route.ReleaseThreshold);

    private CompiledShift Compile(RuntimeShift shift)
    {
        if (shift is null || !Enum.IsDefined(shift.Kind) || string.IsNullOrWhiteSpace(shift.TargetMode) ||
            !parents.ContainsKey(shift.TargetMode) || (shift.SourceMode is { } mode && !parents.ContainsKey(mode)))
            throw new InvalidDataException("A mode switch has an unknown mode or behavior.");
        SourceAddress source = SourceAddress.Parse(shift.Source);
        if (!source.IsDigital)
            throw new InvalidDataException("Mode switches need a button or hat direction.");
        return new CompiledShift(shift, source);
    }

    private static RuntimeOutput Validate(RuntimeOutput output)
    {
        bool valid = output is not null && (output.Kind switch
        {
            RuntimeOutputKind.Keyboard => output.Macro is { } macro ? macro.Valid : output.Keys is { Count: > 0 and <= 16 } && output.Keys.All(key => key.Code is > 0 and <= 255),
            RuntimeOutputKind.Axis => output.DeviceId is >= 1 and <= 16 && output.Index is >= 1 and <= 8,
            RuntimeOutputKind.Button => output.DeviceId is >= 1 and <= 16 && output.Index is >= 1 and <= 128,
            RuntimeOutputKind.Hat => output.DeviceId is >= 1 and <= 16 && output.Index is >= 1 and <= 4 &&
                output.HatAngle is >= 0 and < 36000,
            _ => false
        });
        if (!valid || output is null || output.Macro is not null && output.Kind != RuntimeOutputKind.Keyboard)
            throw new InvalidDataException("An input route has an invalid output.");
        return output.Kind == RuntimeOutputKind.Keyboard ? output with { Keys = output.Keys.Distinct().ToArray() } : output;
    }

    private static OutputAddress Address(RuntimeOutput output) => new(output.DeviceId, output.Kind, output.Index);

    private bool TryRead(IReadOnlyDictionary<string, RuntimeJoystickState> inputs, SourceAddress source, out double value)
    {
        value = 0;
        if (remappedInputs.Count > 0 && remappedInputs.TryGetValue(source, out var remapped))
            source = remapped.Address;
        if (!inputs.TryGetValue(source.DeviceSlot, out var state))
            return false;
        int index = source.Index - 1;
        switch (source.Kind)
        {
            case SignalKind.Axis when state.Axes[index] is { } axis:
                value = axis;
                return true;
            case SignalKind.Button when index < state.ButtonCount:
                value = state.Buttons[index] ? 1 : 0;
                return true;
            case SignalKind.Hat when index < state.HatCount:
                value = state.Hats[index];
                return true;
            case SignalKind.HatDirection when index < state.HatCount:
                int angle = state.Hats[index];
                value = angle >= 0 && (Math.Abs(angle - source.Angle) + 4500) % 36000 <= 9000 ? 1 : 0;
                return true;
            default:
                return false;
        }
    }

    private static double Merge(RuntimeAxisMerge merge, double left, double right) => merge switch
    {
        RuntimeAxisMerge.Difference => (left - right) / 2,
        RuntimeAxisMerge.Sum => left + right,
        RuntimeAxisMerge.Minimum => Math.Min(left, right),
        RuntimeAxisMerge.Maximum => Math.Max(left, right),
        RuntimeAxisMerge.MaximumDeflection => Math.Abs(left) >= Math.Abs(right) ? left : right,
        RuntimeAxisMerge.ClosestToCenter => Math.Abs(left) <= Math.Abs(right) ? left : right,
        _ => (left + right) / 2
    };

    private static int MergeHat(int left, int right)
    {
        if (left < 0) return right;
        if (right < 0) return left;
        int delta = (right - left + 54000) % 36000 - 18000;
        return Math.Abs(delta) == 18000 ? -1 : (left + delta / 2 + 36000) % 36000;
    }

    private enum SignalKind { Axis, Button, Hat, HatDirection, UnavailableButton }

    internal sealed class AxisPreview
    {
        private readonly RuntimeEvaluator _evaluator;
        private readonly CompiledRoute _root;
        private readonly HashSet<string> _slots;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private RuntimeSnapshot? _previous;
        private double _lastFrame;

        public AxisPreview(RuntimeRoute route, IReadOnlyList<bool> path)
        {
            _evaluator = new RuntimeEvaluator(new RuntimeProfile { Routes = [route] });
            _root = _evaluator.routes[0];
            _slots = _evaluator.SourceSlots.ToHashSet(StringComparer.Ordinal);
            var stage = _root;
            foreach (bool branch in path)
                stage = (branch ? stage.Branch : stage.Next) ??
                    throw new InvalidDataException("The curve preview input was not found in the route.");
            _evaluator.previewStage = stage;
        }

        public double? Read(RuntimeSnapshot snapshot)
        {
            if (ReferenceEquals(snapshot, _previous))
                return _evaluator.previewValue;
            _previous = snapshot;
            var samples = new Dictionary<string, RuntimeJoystickState>(StringComparer.Ordinal);
            foreach (var input in snapshot.Inputs)
            {
                if (!_slots.Contains(input.DeviceSlot))
                    continue;
                if (!samples.TryGetValue(input.DeviceSlot, out var state))
                    samples.Add(input.DeviceSlot, state = new RuntimeJoystickState());
                var address = SourceAddress.Parse(new RuntimeSource(input.DeviceSlot, input.Input));
                int index = address.Index - 1;
                switch (address.Kind)
                {
                    case SignalKind.Axis:
                        state.Axes[index] = input.Value;
                        break;
                    case SignalKind.Button:
                        state.Buttons[index] = input.Value > 0;
                        state.ButtonCount = Math.Max(state.ButtonCount, address.Index);
                        break;
                    case SignalKind.Hat:
                        state.Hats[index] = (int)input.Value;
                        state.HatCount = Math.Max(state.HatCount, address.Index);
                        break;
                }
            }

            // Evaluate only against a snapshot. The preview never acquires or writes outputs.
            double now = _clock.Elapsed.TotalSeconds;
            _evaluator.desired.Clear();
            _evaluator.desiredKeys.Clear();
            _evaluator.keyOrder.Clear();
            _evaluator.previewValue = null;
            _evaluator.Evaluate(_root, samples, now, Math.Min(now - _lastFrame, 0.1));
            _lastFrame = now;
            return _evaluator.previewValue;
        }
    }

    private readonly record struct OutputAddress(int Device, RuntimeOutputKind Kind, int Index);

    private readonly record struct SourceAddress(string DeviceSlot, SignalKind Kind, int Index, int Angle = 0)
    {
        public bool IsDigital => Kind is SignalKind.Button or SignalKind.HatDirection or SignalKind.UnavailableButton;

        public static SourceAddress Parse(RuntimeSource source)
        {
            if (source is null || string.IsNullOrWhiteSpace(source.DeviceSlot) || string.IsNullOrWhiteSpace(source.Input))
                throw new InvalidDataException("Choose a source controller and input for each route.");
            if (InputSignal.Parse(source.Input) is { } signal)
            {
                return signal.Kind switch
                {
                    "axis" => new SourceAddress(source.DeviceSlot, SignalKind.Axis, signal.Index),
                    "button" => new SourceAddress(source.DeviceSlot, SignalKind.Button, signal.Index),
                    "button-release" or "button-off" => new SourceAddress(source.DeviceSlot, SignalKind.UnavailableButton, signal.Index),
                    _ => new SourceAddress(source.DeviceSlot, SignalKind.HatDirection, signal.Index, signal.Direction switch
                    {
                        "right" => 9000, "down" => 18000, "left" => 27000, _ => 0
                    })
                };
            }
            if (source.Input.StartsWith("hat", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(source.Input.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out int hat) &&
                hat is >= 1 and <= 4)
                return new SourceAddress(source.DeviceSlot, SignalKind.Hat, hat);
            throw new InvalidDataException($"The input {source.Input} is not a supported axis, button, hat or hat direction.");
        }
    }

    private sealed class CompiledRoute(RuntimeRoute setting, SourceAddress source, SourceAddress? secondary, RuntimeAxisTransfer? curve,
        SignalKind outputSignal, RuntimeOutput? output, RuntimeOutput? alternate, CompiledRoute? next, CompiledRoute? branch)
    {
        public RuntimeRoute Setting { get; } = setting;
        public SourceAddress Source { get; } = source;
        public SourceAddress? Secondary { get; } = secondary;
        public RuntimeAxisTransfer? Curve { get; } = curve;
        public SignalKind OutputSignal { get; } = outputSignal;
        public RuntimeOutput? Output { get; set; } = output;
        public RuntimeOutput? Alternate { get; } = alternate;
        public int ScriptId { get; set; }
        public CompiledRoute? Next { get; } = next;
        public CompiledRoute? Branch { get; } = branch;
        public bool HasAlternate => Alternate is not null || Branch is not null;
        public bool Available { get; set; }
        public bool Evaluated { get; set; }
        public bool SuppressUntilRelease { get; set; }
        public bool High { get; set; }
        public bool Low { get; set; }
        public double Axis { get; set; }
        public double PressedAt { get; set; }
        public int Direction { get; set; }
        public double LastAxis { get; set; }
        public double PendingMovement { get; set; }
        public Queue<int> PendingPulses { get; } = new();
        public int Pulse { get; set; }
        public double PulseEnds { get; set; }
        public double CanPulseAt { get; set; }

        public void Reset()
        {
            if (!Available) return;
            Available = false;
            High = Low = SuppressUntilRelease = false;
            Direction = Pulse = 0;
            PulseEnds = CanPulseAt = PressedAt = PendingMovement = 0;
            PendingPulses.Clear();
            Next?.Reset();
            Branch?.Reset();
        }
    }

    private sealed class CompiledShift(RuntimeShift setting, SourceAddress source)
    {
        public RuntimeShift Setting { get; } = setting;
        public SourceAddress Source { get; } = source;
        public bool Pressed { get; set; }
        public bool Available { get; set; }
    }
}
