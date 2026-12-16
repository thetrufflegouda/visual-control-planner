using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using SharpGen.Runtime;
using Vortice.DirectInput;

namespace VisualControlsBinder.Inputs;

internal sealed record JoystickDevice(Guid Id, Guid Product, string Name)
{
    public string? NativeName { get; init; }
    public string? InstanceName { get; init; }
    public bool Matches(int vid, int pid)
    {
        Span<byte> bytes = stackalloc byte[16];
        Product.TryWriteBytes(bytes);
        uint id = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        return (vid == 0 || (id & 0xffff) == vid) && (pid == 0 || (id >> 16) == pid);
    }
}

internal sealed record RewiredPhysicalInput(Guid Instance, string Kind, int Index, string Hardware = "");

internal sealed record InputSignal(string Token, string Kind, int Index, string? Direction = null)
{
    private static readonly string[] AxisTokens = ["x", "y", "z", "rotx", "roty", "rotz", "slider1", "slider2"];

    public static InputSignal Axis(int index) => new(AxisTokens[index - 1], "axis", index);
    public static InputSignal Button(int index) => new($"button{index}", "button", index);
    public static InputSignal ButtonRelease(int index) => new($"release_button{index}", "button-release", index);
    public static InputSignal ButtonOffPosition(int pairedButton) => new($"off_button{pairedButton}", "button-off", pairedButton);
    public static InputSignal Hat(int index, string direction) => new($"hat{index}_{direction}", "hat", index, direction);
    public bool IsButtonOffPosition => Kind is "button-release" or "button-off";

    internal static int KindOrder(string? kind) => kind?.ToLowerInvariant() switch
    {
        "axis" => 0,
        "button" or "button-release" or "button-off" => 1,
        "hat" => 2,
        _ => 3
    };

    public static InputSignal? Parse(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        token = token.Trim().ToLowerInvariant();
        var axis = Array.IndexOf(AxisTokens, token);
        if (axis >= 0)
            return Axis(axis + 1);
        if (token.StartsWith("button", StringComparison.Ordinal) &&
            int.TryParse(token.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var button) &&
            button is >= 1 and <= 128)
            return Button(button);
        if (token.StartsWith("release_button", StringComparison.Ordinal) &&
            int.TryParse(token.AsSpan(14), NumberStyles.None, CultureInfo.InvariantCulture, out int released) &&
            released is >= 1 and <= 128)
            return ButtonRelease(released);
        if (token.StartsWith("off_button", StringComparison.Ordinal) &&
            int.TryParse(token.AsSpan(10), NumberStyles.None, CultureInfo.InvariantCulture, out int paired) &&
            paired is >= 1 and <= 128)
            return ButtonOffPosition(paired);
        var parts = token.Split('_');
        if (parts.Length == 2 && parts[0].StartsWith("hat", StringComparison.Ordinal) &&
            int.TryParse(parts[0].AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var hat) &&
            hat is >= 1 and <= 4 &&
            parts[1] is "up" or "right" or "down" or "left")
            return Hat(hat, parts[1]);
        return null;
    }

    public override string ToString() => Kind switch
    {
        "axis" => $"Axis {Token.ToUpperInvariant()}",
        "hat" => $"POV {Index} {Direction}",
        "button-release" => $"Releases Button {Index}",
        "button-off" => "No Windows button",
        _ => $"Button {Index}"
    };
}

internal sealed class DirectInputReader : IDisposable
{
    private const int BufferedEvents = 256;
    private readonly IDirectInput8 _input = DInput.DirectInput8Create();

    public IReadOnlyList<JoystickDevice> Enumerate() => _input
        .GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly)
        // 3DxWare's virtual "KMJ Emulator" joystick only mirrors a SpaceMouse. Pair the SpaceMouse itself.
        .Where(device => !device.ProductName.Contains("KMJ Emulator", StringComparison.OrdinalIgnoreCase))
        .Select(device => new JoystickDevice(device.InstanceGuid, device.ProductGuid, device.ProductName.Trim())
        {
            NativeName = device.ProductName,
            InstanceName = device.InstanceName
        })
        .ToArray();

    public (int[] Axes, int Buttons, int Hats) ReportLayout(JoystickDevice device)
    {
        using var controller = _input.CreateDevice(device.Id);
        controller.SetDataFormat<RawJoystickState>().CheckError();
        var caps = controller.Capabilities;
        var axes = controller.GetObjects().Where(item => item.UsagePage == 1 && item.Usage is >= 0x30 and <= 0x37)
            .Select(item => item.Usage - 0x30 + 1).ToArray();
        if (axes.Length != caps.AxeCount || axes.Distinct().Count() != axes.Length)
            throw new InvalidOperationException($"Windows reports a nonstandard axis layout for {device.Name}.");
        return (axes, caps.ButtonCount, caps.PovCount);
    }

    public Guid RawInputInstance(JoystickDevice device)
    {
        using var controller = _input.CreateDevice(device.Id);
        return RewiredVJoyDevices.InstanceGuid(controller.Properties.InterfacePath);
    }

    public IReadOnlyDictionary<string, RewiredPhysicalInput> RewiredInputs(JoystickDevice device)
    {
        using var controller = _input.CreateDevice(device.Id);
        controller.SetDataFormat<RawJoystickState>().CheckError();
        Guid instance = RewiredVJoyDevices.InstanceGuid(controller.Properties.InterfacePath);
        var controls = new Dictionary<string, RewiredPhysicalInput>(StringComparer.Ordinal);
        if (instance == Guid.Empty)
            return controls;
        string name = string.Concat(controller.Properties.ProductName.Where(character => !char.IsWhiteSpace(character) && character != '\x1a'));
        string hardware = FormattableString.Invariant($"WindowsRawInput{name}{controller.Properties.ProductId:X4}{controller.Properties.VendorId:X4}");
        foreach (var item in controller.GetObjects())
        {
            if (item.UsagePage == 9 && item.Usage is >= 1 and <= 128 &&
                item.Offset == DigitalInputTracker.ButtonOffset + item.Usage - 1)
                controls.TryAdd(InputSignal.Button(item.Usage).Token, new RewiredPhysicalInput(instance, "button", item.Usage, hardware));
            else if (item.UsagePage == 1 && item.Usage is >= 0x30 and <= 0x35 &&
                item.Offset == (item.Usage - 0x30) * sizeof(int))
            {
                int axis = item.Usage - 0x30 + 1;
                controls.TryAdd(InputSignal.Axis(axis).Token, new RewiredPhysicalInput(instance, "axis", axis, hardware));
            }
        }
        return controls;
    }

    public JoystickCapture Open(JoystickDevice device, IntPtr window, bool axes)
    {
        var controller = _input.CreateDevice(device.Id);
        try
        {
            controller.SetCooperativeLevel(window, CooperativeLevel.NonExclusive | CooperativeLevel.Foreground).CheckError();
            controller.SetDataFormat<RawJoystickState>().CheckError();
            var bufferSize = EnableBuffer(controller);
            controller.Acquire().CheckError();
            return new JoystickCapture(controller, axes, bufferSize);
        }
        catch
        {
            controller.Dispose();
            throw;
        }
    }

    private static int EnableBuffer(IDirectInputDevice8 controller)
    {
        try
        {
            controller.Properties.BufferSize = BufferedEvents;
            return BufferedEvents;
        }
        catch (SharpGenException)
        {
            // Fall back to state polling when the driver does not support buffered events.
            return 0;
        }
    }

    public void Dispose() => _input.Dispose();
}

internal sealed class JoystickCapture : IDisposable
{
    // Vortice's public state reader omits the HRESULT. Check it before using the data.
    private const int GetDeviceStateSlot = 9;
    private const int GetDeviceDataSlot = 10;
    private readonly IDirectInputDevice8 _device;
    private readonly bool _axes;
    private readonly BufferedInputEvent[] _events;
    private readonly DigitalInputTracker _digital;
    private readonly SpaceMouseAxes? _spaceMouse;
    private AxisInputTracker? _analog;

    public JoystickCapture(IDirectInputDevice8 device, bool axes, int bufferSize)
    {
        _device = device;
        // Guided learn opens without axes but still reads them, so always take SpaceMouse axes from HID.
        _spaceMouse = SpaceMouseAxes.TryOpen(device);
        _axes = axes;
        _events = new BufferedInputEvent[bufferSize];
        var capabilities = device.Capabilities;
        _digital = new DigitalInputTracker(capabilities.ButtonCount, capabilities.PovCount);
        if (!TryRead(out var initial, out _))
            throw new InvalidOperationException("Could not read the controller. Focus this window and try again.");
        Reset(initial);
    }

    public bool TryReadChanges(out IReadOnlyList<InputSignal> changes) => TryReadChanges(_axes, out changes);

    public bool TryReadControlChanges(out IReadOnlyList<InputSignal> changes, Predicate<int>? includeRelease = null) =>
        TryReadChanges(readAxes: true, readDigital: true, out changes, ignoreAxis: null, includeRelease);

    public bool IsHeld(InputSignal signal) => _digital.IsHeld(signal);

    public bool TryResetBaseline(IReadOnlyList<InputSignal> waitForRelease)
    {
        if (!TryRead(out var current, out _) || waitForRelease.Any(signal => _digital.IsActive(current, signal)))
            return false;
        Reset(current);
        return true;
    }

    public bool TryReadChanges(bool axesOnly, out IReadOnlyList<InputSignal> changes, Predicate<InputSignal>? ignoreAxis = null) =>
        TryReadChanges(readAxes: axesOnly, readDigital: !axesOnly, out changes, ignoreAxis);

    private bool TryReadChanges(bool readAxes, bool readDigital, out IReadOnlyList<InputSignal> changes,
        Predicate<InputSignal>? ignoreAxis, Predicate<int>? includeRelease = null)
    {
        changes = [];
        if (!TryRead(out var current, out bool reacquired))
            return false;
        if (reacquired)
        {
            Reset(current);
            return true;
        }

        // Follow button state even during an axis step, so old button pulses do not spill into the next step.
        changes = _digital.Read(current, ReadBuffered(), report: readDigital, includeRelease);
        // A button press takes priority over any axis movement during the same selection gesture.
        if (readAxes && changes.Count == 0)
        {
            long now = Stopwatch.GetTimestamp();
            if (_analog is null)
            {
                _analog = _spaceMouse is { } spaceMouse
                    ? new AxisInputTracker(spaceMouse.Ranges, AxisLearnThresholds.SpaceMouse)
                    : new AxisInputTracker(DirectInputAxes.ReadRanges(_device));
                _analog.Arm(current, now);
            }
            changes = _analog.Read(current, now, ignoreAxis);
            if (changes.Count > 0)
                _analog.Reset(current);
        }
        else
            _analog?.Reset(current);
        return true;
    }

    private unsafe void Reset(RawJoystickState current)
    {
        if (_events.Length != 0)
        {
            int discardAll = -1;
            GetDeviceData(null, &discardAll);
        }
        _digital.Reset(current);
        _analog?.Arm(current, Stopwatch.GetTimestamp());
    }

    private unsafe ReadOnlySpan<BufferedInputEvent> ReadBuffered()
    {
        if (_events.Length == 0)
            return [];
        int count = _events.Length;
        fixed (BufferedInputEvent* data = _events)
            if (GetDeviceData(data, &count) < 0 || (uint)count > (uint)_events.Length)
                return [];
        return _events.AsSpan(0, count);
    }

    private unsafe int GetDeviceData(BufferedInputEvent* data, int* count)
    {
        nint device = _device.NativePointer;
        var vtable = *(nint**)device;
        var read = (delegate* unmanaged[Stdcall]<nint, int, BufferedInputEvent*, int*, int, int>)vtable[GetDeviceDataSlot];
        return read(device, sizeof(BufferedInputEvent), data, count, 0);
    }

    private bool TryRead(out RawJoystickState state, out bool reacquired)
    {
        reacquired = false;
        if (_device.Poll().Success && ReadDeviceState(out state))
            return true;
        if (_device.Acquire().Failure || _device.Poll().Failure)
        {
            state = default;
            return false;
        }
        reacquired = true;
        return ReadDeviceState(out state);
    }

    private unsafe bool ReadDeviceState(out RawJoystickState state)
    {
        state = default;
        nint device = _device.NativePointer;
        var vtable = *(nint**)device;
        var getDeviceState = (delegate* unmanaged[Stdcall]<nint, int, RawJoystickState*, int>)vtable[GetDeviceStateSlot];
        fixed (RawJoystickState* pointer = &state)
            if (getDeviceState(device, sizeof(RawJoystickState), pointer) < 0)
                return false;
        _spaceMouse?.Apply(ref state);
        return true;
    }

    public void Dispose()
    {
        _spaceMouse?.Dispose();
        _device.Unacquire();
        _device.Dispose();
    }
}

// Native DIDEVICEOBJECTDATA. Vortice's corresponding type is internal.
internal struct BufferedInputEvent
{
    public int Offset;
    public int Data;
    public int Timestamp;
    public int Sequence;
    public nuint ApplicationData;
}

internal sealed class DigitalInputTracker(int buttonCount, int povCount)
{
    // Offsets in the DIJOYSTATE2 data format used for both the native snapshot and buffered updates.
    private const int PovOffset = 32;
    internal const int ButtonOffset = 48;
    private const int MaxButtons = 128;
    private const int MaxPovs = 4;
    private static readonly string[] HatDirections = ["up", "right", "down", "left"];
    private readonly int _buttonCount = Math.Clamp(buttonCount, 0, MaxButtons);
    private readonly int _povCount = Math.Clamp(povCount, 0, MaxPovs);
    private RawJoystickState _previous;

    public void Reset(RawJoystickState state) => _previous = state;

    public bool IsHeld(InputSignal signal) => IsActive(_previous, signal);

    public unsafe IReadOnlyList<InputSignal> Read(RawJoystickState current, ReadOnlySpan<BufferedInputEvent> events,
        bool report = true, Predicate<int>? includeRelease = null)
    {
        List<InputSignal>? changes = report ? [] : null;
        var next = _previous;
        Span<bool> buttonEvents = stackalloc bool[MaxButtons];
        Span<bool> povEvents = stackalloc bool[MaxPovs];
        buttonEvents.Clear();
        povEvents.Clear();

        // Preserve the order of short pulses and remember their last reported state even if the snapshot is older.
        foreach (var update in events)
        {
            int offset = update.Offset;
            if (offset >= ButtonOffset && offset < ButtonOffset + MaxButtons)
            {
                int button = offset - ButtonOffset;
                byte value = (byte)update.Data;
                AddButton(changes, button, next.Buttons[button], value, includeRelease);
                next.Buttons[button] = value;
                buttonEvents[button] = true;
            }
            else if (offset >= PovOffset && offset < ButtonOffset && (offset - PovOffset) % sizeof(int) == 0)
            {
                int hat = (offset - PovOffset) / sizeof(int);
                int value = update.Data;
                AddPov(changes, hat, next.PointOfViewControllers[hat], value);
                next.PointOfViewControllers[hat] = value;
                povEvents[hat] = true;
            }
        }

        for (int i = 0; i < _buttonCount; i++)
        {
            if (buttonEvents[i]) continue;
            AddButton(changes, i, next.Buttons[i], current.Buttons[i], includeRelease);
            next.Buttons[i] = current.Buttons[i];
        }
        for (int i = 0; i < _povCount; i++)
        {
            if (povEvents[i]) continue;
            AddPov(changes, i, next.PointOfViewControllers[i], current.PointOfViewControllers[i]);
            next.PointOfViewControllers[i] = current.PointOfViewControllers[i];
        }
        _previous = next;
        return changes is null ? [] : changes;
    }

    public unsafe bool IsActive(RawJoystickState current, InputSignal signal) => signal.Kind switch
    {
        "button" when signal.Index is > 0 and <= MaxButtons => (current.Buttons[signal.Index - 1] & 0x80) != 0,
        "hat" when signal.Index is > 0 and <= MaxPovs =>
            (PovDirections(current.PointOfViewControllers[signal.Index - 1]) &
                (1 << Array.IndexOf(HatDirections, signal.Direction))) != 0,
        _ => false
    };

    private static void AddButton(List<InputSignal>? changes, int index, byte previous, byte current, Predicate<int>? includeRelease)
    {
        if (changes is null || ((previous ^ current) & 0x80) == 0)
            return;
        if ((current & 0x80) != 0)
            AddUnique(changes, InputSignal.Button(index + 1));
        else if (includeRelease?.Invoke(index + 1) == true)
            AddUnique(changes, InputSignal.ButtonRelease(index + 1));
    }

    private static void AddPov(List<InputSignal>? changes, int index, int previous, int current)
    {
        if (changes is null || previous == current)
            return;
        int directions = PovDirections(current) & ~PovDirections(previous);
        for (int direction = 0; direction < HatDirections.Length; direction++)
            if ((directions & (1 << direction)) != 0)
                AddUnique(changes, InputSignal.Hat(index + 1, HatDirections[direction]));
    }

    private static void AddUnique(List<InputSignal> changes, InputSignal signal)
    {
        if (!changes.Contains(signal)) changes.Add(signal);
    }

    private static int PovDirections(int value) => (value & 0xffff) switch
    {
        0 => 0b0001,
        4500 => 0b0011,
        9000 => 0b0010,
        13500 => 0b0110,
        18000 => 0b0100,
        22500 => 0b1100,
        27000 => 0b1000,
        31500 => 0b1001,
        _ => 0
    };
}

// Travel and lead are shares of the full axis span, so 0.5 is a full deflection from centre.
internal sealed record AxisLearnThresholds(double Travel, double Lead, TimeSpan Hold)
{
    public static AxisLearnThresholds Standard { get; } = new(0.38, 0.15, TimeSpan.FromMilliseconds(180));

    // A SpaceMouse cap springs back to centre and every push leaks into the other five axes.
    // Ask for a near-full deflection that clearly leads the others, held a little longer.
    public static AxisLearnThresholds SpaceMouse { get; } = new(0.4, 0.25, TimeSpan.FromMilliseconds(250));
}

internal static class DirectInputAxes
{
    public const int Count = 8;
    private const int ObjectNotFound = unchecked((int)0x80070002);
    private static readonly string[] PositionFields =
    [
        nameof(RawJoystickState.X), nameof(RawJoystickState.Y), nameof(RawJoystickState.Z),
        nameof(RawJoystickState.RotationX), nameof(RawJoystickState.RotationY), nameof(RawJoystickState.RotationZ),
        "Sliders0", "Sliders1"
    ];

    public static InputRange?[] ReadRanges(IDirectInputDevice8 device)
    {
        var ranges = new InputRange?[Count];
        for (int index = 0; index < ranges.Length; index++)
        {
            try
            {
                // EnumObjects exposes native report offsets. Read the property at the position field's configured offset.
                var range = device.GetObjectPropertiesByName(PositionFields[index]).Range;
                ranges[index] = range.Minimum < range.Maximum ? range : new InputRange(0, 65535);
            }
            catch (SharpGenException error) when (error.HResult == ObjectNotFound) { }
        }
        return ranges;
    }
}

internal sealed class AxisInputTracker(IReadOnlyList<InputRange?> ranges, AxisLearnThresholds? thresholds = null)
{
    private readonly double MinTravel = (thresholds ?? AxisLearnThresholds.Standard).Travel;
    private readonly double MinLead = (thresholds ?? AxisLearnThresholds.Standard).Lead;
    private static readonly TimeSpan BaselineInterval = TimeSpan.FromMilliseconds(220);
    private readonly TimeSpan HoldInterval = (thresholds ?? AxisLearnThresholds.Standard).Hold;
    private RawJoystickState _baseline;
    private long? _armingStarted;
    private InputSignal? _candidate;
    private int _candidateDirection;
    private long _candidateStarted;

    public void Arm(RawJoystickState state, long timestamp)
    {
        Reset(state);
        _armingStarted = timestamp;
    }

    public void Reset(RawJoystickState state)
    {
        _baseline = state;
        _candidate = null;
    }

    public unsafe IReadOnlyList<InputSignal> Read(RawJoystickState current, long timestamp,
        Predicate<InputSignal>? ignoreAxis = null)
    {
        if (_armingStarted is { } armedAt)
        {
            // The initial snapshots can contain synthetic centered values before the device reports.
            Reset(current);
            if (Stopwatch.GetElapsedTime(armedAt, timestamp) >= BaselineInterval)
                _armingStarted = null;
            return [];
        }

        var baseline = _baseline;
        Span<int> currentAxes = [current.X, current.Y, current.Z, current.RotationX, current.RotationY,
            current.RotationZ, current.Sliders[0], current.Sliders[1]];
        Span<int> baselineAxes = [baseline.X, baseline.Y, baseline.Z, baseline.RotationX, baseline.RotationY,
            baseline.RotationZ, baseline.Sliders[0], baseline.Sliders[1]];
        InputSignal? leader = null;
        int direction = 0;
        double strongest = 0;
        double second = 0;
        for (var index = 0; index < currentAxes.Length; index++)
        {
            if (ranges[index] is not { } range)
                continue;
            double span = (long)range.Maximum - range.Minimum;
            int value = currentAxes[index];
            int start = baselineAxes[index];
            if (span <= 0 || value < range.Minimum || value > range.Maximum || start < range.Minimum || start > range.Maximum)
                continue;
            long movement = (long)value - start;
            double travel = Math.Abs(movement) / span;
            if (travel < MinTravel - MinLead)
                continue;
            var signal = InputSignal.Axis(index + 1);
            if (ignoreAxis?.Invoke(signal) == true)
                continue;
            if (travel > strongest)
            {
                second = strongest;
                strongest = travel;
                leader = signal;
                direction = Math.Sign(movement);
            }
            else
                second = Math.Max(second, travel);
        }
        if (strongest < MinTravel || strongest - second < MinLead || leader is null)
        {
            _candidate = null;
            return [];
        }
        if (_candidate != leader || _candidateDirection != direction)
        {
            _candidate = leader;
            _candidateDirection = direction;
            _candidateStarted = timestamp;
            return [];
        }
        return Stopwatch.GetElapsedTime(_candidateStarted, timestamp) < HoldInterval ? [] : [leader];
    }
}
