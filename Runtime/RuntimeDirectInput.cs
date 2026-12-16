using SharpGen.Runtime;
using VisualControlsBinder.Inputs;
using Vortice.DirectInput;

namespace VisualControlsBinder.Runtime;

internal sealed class RuntimeDirectInput : IDisposable
{
    private readonly IDirectInput8 directInput = DInput.DirectInput8Create();
    private readonly nint ownerWindow;

    public RuntimeDirectInput(nint ownerWindow) => this.ownerWindow = ownerWindow;

    public Capture Open(Guid instanceId)
    {
        IDirectInputDevice8 device = directInput.CreateDevice(instanceId);
        try
        {
            device.SetCooperativeLevel(ownerWindow, CooperativeLevel.NonExclusive | CooperativeLevel.Background).CheckError();
            device.SetDataFormat<RawJoystickState>().CheckError();
            return new Capture(device);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    public void Dispose() => directInput.Dispose();

    internal sealed class Capture : IDisposable
    {
        private const int BufferedCapacity = 256;
        private const int GetDeviceStateSlot = 9;
        private const int GetDeviceDataSlot = 10;
        private const int HatOffset = 32;
        private const int ButtonOffset = 48;
        private readonly IDirectInputDevice8 device;
        private readonly BufferedInputEvent[] buffer;
        private readonly InputRange?[] ranges;
        private readonly SpaceMouseAxes? spaceMouse;

        public Capture(IDirectInputDevice8 device)
        {
            this.device = device;
            var capabilities = device.Capabilities;
            State.ButtonCount = Math.Clamp(capabilities.ButtonCount, 0, State.Buttons.Length);
            State.HatCount = Math.Clamp(capabilities.PovCount, 0, State.Hats.Length);
            spaceMouse = SpaceMouseAxes.TryOpen(device);
            ranges = spaceMouse?.Ranges ?? DirectInputAxes.ReadRanges(device);
            buffer = TryEnableBuffer(device) ? new BufferedInputEvent[BufferedCapacity] : [];
            device.Acquire().CheckError();
            if (!TryRead(out RawJoystickState state))
                throw new InvalidOperationException("DirectInput could not read the controller.");
            UpdateSnapshot(state, [], []);
            _ = ReadEvents();
        }

        public RuntimeJoystickState State { get; } = new();

        public bool Poll(List<Change> changes)
        {
            if (!TryRead(out RawJoystickState state))
                return false;

            Span<bool> bufferedButtons = stackalloc bool[State.Buttons.Length];
            Span<bool> bufferedHats = stackalloc bool[State.Hats.Length];
            bufferedButtons.Clear();
            bufferedHats.Clear();
            foreach (BufferedInputEvent update in ReadEvents())
            {
                int offset = update.Offset;
                if (offset >= ButtonOffset && offset < ButtonOffset + State.ButtonCount)
                {
                    bufferedButtons[offset - ButtonOffset] = true;
                    changes.Add(new Change(this, offset, update.Data, update.Timestamp, update.Sequence));
                }
                else if (offset >= HatOffset && offset < HatOffset + State.HatCount * sizeof(int) && offset % sizeof(int) == 0)
                {
                    bufferedHats[(offset - HatOffset) / sizeof(int)] = true;
                    changes.Add(new Change(this, offset, update.Data, update.Timestamp, update.Sequence));
                }
            }
            UpdateSnapshot(state, bufferedButtons, bufferedHats);
            return true;
        }

        private static bool TryEnableBuffer(IDirectInputDevice8 device)
        {
            try
            {
                device.Properties.BufferSize = BufferedCapacity;
                return true;
            }
            catch (SharpGenException)
            {
                return false;
            }
        }

        private unsafe void UpdateSnapshot(RawJoystickState state, ReadOnlySpan<bool> bufferedButtons, ReadOnlySpan<bool> bufferedHats)
        {
            Span<int> axes = [state.X, state.Y, state.Z, state.RotationX, state.RotationY, state.RotationZ,
                state.Sliders[0], state.Sliders[1]];
            for (int i = 0; i < ranges.Length; i++)
            {
                if (ranges[i] is { } range)
                    State.Axes[i] = Math.Clamp(2 * (axes[i] - (double)range.Minimum) / (range.Maximum - (double)range.Minimum) - 1, -1, 1);
            }
            for (int i = 0; i < State.ButtonCount; i++)
                if (bufferedButtons.IsEmpty || !bufferedButtons[i])
                    State.Buttons[i] = (state.Buttons[i] & 0x80) != 0;
            for (int i = 0; i < State.HatCount; i++)
                if (bufferedHats.IsEmpty || !bufferedHats[i])
                    State.Hats[i] = HatValue(state.PointOfViewControllers[i]);
        }

        private unsafe bool TryRead(out RawJoystickState state)
        {
            state = default;
            if (device.Poll().Failure)
                return false;
            nint pointer = device.NativePointer;
            var getState = (delegate* unmanaged[Stdcall]<nint, int, RawJoystickState*, int>)(*(nint**)pointer)[GetDeviceStateSlot];
            fixed (RawJoystickState* data = &state)
                if (getState(pointer, sizeof(RawJoystickState), data) < 0)
                    return false;
            spaceMouse?.Apply(ref state);
            return true;
        }

        private unsafe ReadOnlySpan<BufferedInputEvent> ReadEvents()
        {
            if (buffer.Length == 0) return [];
            nint pointer = device.NativePointer;
            var getData = (delegate* unmanaged[Stdcall]<nint, int, BufferedInputEvent*, int*, int, int>)(*(nint**)pointer)[GetDeviceDataSlot];
            int count = buffer.Length;
            fixed (BufferedInputEvent* data = buffer)
                if (getData(pointer, sizeof(BufferedInputEvent), data, &count, 0) < 0 || (uint)count > (uint)buffer.Length)
                    return [];
            return buffer.AsSpan(0, count);
        }

        private static int HatValue(int value) => value is >= 0 and < 36000 ? value : -1;

        public void Dispose()
        {
            spaceMouse?.Dispose();
            device.Unacquire();
            device.Dispose();
        }

        public readonly record struct Change(Capture Capture, int Offset, int Data, int Timestamp, int Sequence)
        {
            public void Apply()
            {
                if (Offset >= ButtonOffset)
                    Capture.State.Buttons[Offset - ButtonOffset] = (Data & 0x80) != 0;
                else
                    Capture.State.Hats[(Offset - HatOffset) / sizeof(int)] = HatValue(Data);
            }

            public static int Compare(Change left, Change right)
            {
                int byTime = unchecked(left.Timestamp - right.Timestamp);
                return byTime != 0 ? byTime : unchecked(left.Sequence - right.Sequence);
            }
        }
    }
}
