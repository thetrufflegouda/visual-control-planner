using System.ComponentModel;
using System.Runtime.InteropServices;

namespace VisualControlsBinder.Runtime;

internal sealed class WindowsRuntimeOutputSink : IRuntimeOutputSink
{
    private readonly HashSet<RuntimeKey> _heldKeys = [];
    private readonly Dictionary<int, DriverVJoyDevice> _devices = [];
    private readonly Dictionary<(int Device, int Axis), (int Minimum, int Maximum)> _axisRanges = [];
    private readonly HashSet<(int Device, int Control)> _touchedAxes = [];
    private readonly HashSet<(int Device, int Control)> _touchedButtons = [];
    private readonly HashSet<(int Device, int Control)> _touchedHats = [];
    private DriverVJoyApi? _api;
    private bool _started;

    public void Start(IReadOnlyCollection<int> vJoyDevices)
    {
        if (_started || _heldKeys.Count != 0)
            throw new InvalidOperationException("The output adapter must be stopped before starting another plan.");
        if (vJoyDevices.Count > 0)
        {
            var api = DriverVJoyApi.Find();
            if (api is null || api.Enabled() == 0)
                throw new InvalidOperationException("The plan needs an installed and enabled vJoy driver.");
            _api = api;
            try
            {
                foreach (var id in vJoyDevices.Distinct().Order())
                {
                    if (id is < 1 or > 16 || api.Exists(id) == 0)
                        throw new InvalidOperationException($"vJoy {id} is missing. Set up this virtual device before activating the plan.");
                    var device = api.Describe(id);
                    if (api.Status(id) is DriverVJoyApi.Owned or DriverVJoyApi.Busy || api.Acquire(id) == 0)
                        throw new InvalidOperationException($"Could not acquire vJoy {id}. Stop any other remapper using that device.");
                    _devices.Add(id, device);
                    Check(api.Reset(id), $"reset vJoy {id}");
                    foreach (var axis in device.Axes)
                    {
                        var usage = DriverVJoyApi.Usage(axis);
                        if (api.AxisMinimum(id, usage, out int minimum) != 0 &&
                            api.AxisMaximum(id, usage, out int maximum) != 0 && maximum > minimum)
                            _axisRanges.Add((id, axis), (minimum, maximum));
                    }
                }
            }
            catch (Exception startError)
            {
                try { Stop(); }
                catch (Exception stopError)
                {
                    throw new AggregateException("Could not start or fully reset the vJoy outputs.", startError, stopError);
                }
                throw;
            }
        }
        _started = true;
    }

    public void SetAxis(int device, int axis, double value)
    {
        if (!_axisRanges.TryGetValue((device, axis), out var range))
            throw new InvalidOperationException($"Axis {axis} is unavailable on vJoy {device}.");
        _touchedAxes.Add((device, axis));
        if (_api!.WriteAxis(RawAxis(value, range), device, DriverVJoyApi.Usage(axis)) == 0)
            throw new InvalidOperationException($"Could not write vJoy {device} axis {axis}.");
    }

    public void SetButton(int device, int button, bool pressed)
    {
        if (!_devices.TryGetValue(device, out var target) || button < 1 || button > target.Buttons)
            throw new InvalidOperationException($"Button {button} is unavailable on vJoy {device}.");
        _touchedButtons.Add((device, button));
        if (_api!.WriteButton(pressed ? 1 : 0, device, (byte)button) == 0)
            throw new InvalidOperationException($"Could not write vJoy {device} button {button}.");
    }

    public void SetHat(int device, int hat, int angle)
    {
        if (!_devices.TryGetValue(device, out var target) || hat < 1 || hat > target.Hats)
            throw new InvalidOperationException($"Hat {hat} is unavailable on vJoy {device}.");
        if (angle is < -1 or >= 36000)
            throw new ArgumentOutOfRangeException(nameof(angle));
        if (!target.ContinuousHats && angle >= 0 && angle % 9000 != 0)
            throw new InvalidOperationException($"vJoy {device} hat {hat} supports four directions. Configure a continuous POV for diagonals.");
        _touchedHats.Add((device, hat));
        if (WriteHat(target, hat, angle) == 0)
            throw new InvalidOperationException($"Could not write vJoy {device} hat {hat}.");
    }

    public void SetKey(RuntimeKey key, bool pressed)
    {
        if (!_started)
            throw new InvalidOperationException("Activate the plan before sending keyboard input.");
        if (_heldKeys.Contains(key) == pressed)
            return;
        SendKey(key, pressed);
        if (pressed)
            _heldKeys.Add(key);
        else
            _heldKeys.Remove(key);
    }

    public void Stop()
    {
        var errors = new List<Exception>();
        foreach (var key in _heldKeys.ToArray())
        {
            try
            {
                SendKey(key, false);
                _heldKeys.Remove(key);
            }
            catch (Win32Exception error) { errors.Add(error); }
        }
        foreach (var (id, device) in _devices)
        {
            if (_api!.Status(id) != DriverVJoyApi.Owned)
                continue;
            if (_api.Reset(id) == 0)
                errors.Add(new InvalidOperationException($"Could not reset vJoy {id} before releasing it."));

            // ResetVJD can leave the last HID report visible to DirectInput until a write sends a new report.
            foreach (var (deviceId, axis) in _touchedAxes.Where(control => control.Device == id))
                if (_api.WriteAxis(RawAxis(0, _axisRanges[(deviceId, axis)]), deviceId, DriverVJoyApi.Usage(axis)) == 0)
                    errors.Add(new InvalidOperationException($"Could not center vJoy {deviceId} axis {axis}."));
            foreach (var (deviceId, button) in _touchedButtons.Where(control => control.Device == id))
                if (_api.WriteButton(0, deviceId, (byte)button) == 0)
                    errors.Add(new InvalidOperationException($"Could not release vJoy {deviceId} button {button}."));
            foreach (var (deviceId, hat) in _touchedHats.Where(control => control.Device == id))
                if (WriteHat(device, hat, -1) == 0)
                    errors.Add(new InvalidOperationException($"Could not center vJoy {deviceId} hat {hat}."));
            _api.Release(id);
        }
        _devices.Clear();
        _axisRanges.Clear();
        _touchedAxes.Clear();
        _touchedButtons.Clear();
        _touchedHats.Clear();
        _api = null;
        _started = false;
        if (errors.Count > 0)
            throw new AggregateException("Some remapped outputs could not be reset.", errors);
    }

    public void Dispose() => Stop();

    private static int RawAxis(double value, (int Minimum, int Maximum) range)
    {
        var normalized = (Math.Clamp(value, -1, 1) + 1) / 2;
        return (int)Math.Round(range.Minimum + normalized * ((double)range.Maximum - range.Minimum));
    }

    private int WriteHat(DriverVJoyDevice target, int hat, int angle) => target.ContinuousHats
        ? _api!.WriteContinuousHat(angle, target.Id, (byte)hat)
        : _api!.WriteDiscreteHat(angle < 0 ? -1 : angle / 9000, target.Id, (byte)hat);

    private static void Check(int result, string action)
    {
        if (result == 0)
            throw new InvalidOperationException($"Could not {action}.");
    }

    private static void SendKey(RuntimeKey key, bool pressed)
    {
        if (key.Code is < 1 or > 255)
            throw new ArgumentOutOfRangeException(nameof(key), "Choose a valid Windows keyboard scan code.");
        const uint scanCode = 0x0008;
        const uint extended = 0x0001;
        const uint keyUp = 0x0002;
        var input = new Input
        {
            Type = 1,
            Union = new InputPayload
            {
                Keyboard = new KeyboardInput
                {
                    ScanCode = (ushort)key.Code,
                    Flags = scanCode | (key.Extended ? extended : 0) | (pressed ? 0 : keyUp)
                }
            }
        };
        if (SendInput(1, ref input, Marshal.SizeOf<Input>()) != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows rejected the remapped keyboard input. Check the game's window and privilege level.");
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, ref Input input, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputPayload Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputPayload
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }
}
