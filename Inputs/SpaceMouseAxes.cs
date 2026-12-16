using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Vortice.DirectInput;

namespace VisualControlsBinder.Inputs;

// 3Dconnexion devices describe their six axes as relative, so DirectInput reports an unbounded running sum.
// Each HID input report carries the current cap deflection instead. Read the axes from the device's own HID
// interface and keep DirectInput for identity, buttons and disconnect detection.
internal sealed class SpaceMouseAxes : IDisposable
{
    private const int AxisCount = 6;
    private const ushort GenericDesktop = 1;
    private const ushort MultiAxisController = 8;
    private const ushort FirstAxisUsage = 0x30;
    private const int HidSuccess = 0x00110000;
    private static readonly int[] Vendors = [0x046D, 0x256F];

    private readonly SafeFileHandle handle;
    private readonly nint preparsed;
    private readonly AxisCaps[] axes;
    private readonly int[] values = new int[AxisCount];
    private readonly int reportLength;
    private readonly CancellationTokenSource stop = new();
    private readonly Task reader;

    private SpaceMouseAxes(SafeFileHandle handle, nint preparsed, AxisCaps[] axes, int reportLength)
    {
        this.handle = handle;
        this.preparsed = preparsed;
        this.axes = axes;
        this.reportLength = reportLength;
        Ranges = new InputRange?[DirectInputAxes.Count];
        for (int i = 0; i < AxisCount; i++)
            Ranges[i] = new InputRange(axes[i].Minimum, axes[i].Maximum);
        reader = Task.Run(ReadReports);
    }

    public InputRange?[] Ranges { get; }

    public static bool IsSpaceMouse(IDirectInputDevice8 device)
    {
        try { return Vendors.Contains(device.Properties.VendorId); }
        catch (SharpGen.Runtime.SharpGenException) { return false; }
    }

    // 3Dconnexion devices use Logitech's vendor ID on older models and their own on newer ones.
    public static bool IsSpaceMouse(JoystickDevice device) =>
        Vendors.Any(vendor => device.Matches(vendor, 0)) &&
        (device.NativeName ?? device.Name).Contains("Space", StringComparison.OrdinalIgnoreCase);

    public static bool IsMultiAxis(DeviceInstance device) => (int)device.UsagePage == GenericDesktop && (int)device.Usage == MultiAxisController;

    public static SpaceMouseAxes? TryOpen(IDirectInputDevice8 device)
    {
        if (!IsSpaceMouse(device))
            return null;
        SafeFileHandle? handle = null;
        nint preparsed = 0;
        try
        {
            handle = File.OpenHandle(device.Properties.InterfacePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite, FileOptions.Asynchronous);
            if (!HidD_GetPreparsedData(handle, out preparsed))
                throw new IOException("Could not read the SpaceMouse report layout.");
            var caps = new HidCaps();
            if (HidP_GetCaps(preparsed, ref caps) != HidSuccess || caps.UsagePage != GenericDesktop || caps.Usage != MultiAxisController)
                throw new IOException("The SpaceMouse HID interface is not a multi-axis controller.");
            var axes = new AxisCaps[AxisCount];
            for (int i = 0; i < AxisCount; i++)
                axes[i] = ReadAxisCaps(preparsed, (ushort)(FirstAxisUsage + i)) ??
                    throw new IOException("The SpaceMouse does not report all six axes.");
            var result = new SpaceMouseAxes(handle, preparsed, axes, caps.InputReportByteLength);
            handle = null;
            preparsed = 0;
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Without the HID path the axes stay unusable, but buttons still work through DirectInput.
            return null;
        }
        finally
        {
            if (preparsed != 0)
                HidD_FreePreparsedData(preparsed);
            handle?.Dispose();
        }
    }

    // Replace the accumulated DirectInput axes with the latest deflection from the HID reports.
    public void Apply(ref RawJoystickState state)
    {
        state.X = Volatile.Read(ref values[0]);
        state.Y = Volatile.Read(ref values[1]);
        state.Z = Volatile.Read(ref values[2]);
        state.RotationX = Volatile.Read(ref values[3]);
        state.RotationY = Volatile.Read(ref values[4]);
        state.RotationZ = Volatile.Read(ref values[5]);
    }

    private async Task ReadReports()
    {
        var report = new byte[Math.Max(1, reportLength)];
        try
        {
            using var stream = new FileStream(handle, FileAccess.Read, 0, isAsync: true);
            while (!stop.IsCancellationRequested)
            {
                int length = await stream.ReadAsync(report, stop.Token).ConfigureAwait(false);
                if (length <= 0)
                    break;
                Decode(report, length);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // DirectInput reports the disconnect. Leave the cap centred.
        }
        for (int i = 0; i < AxisCount; i++)
            Volatile.Write(ref values[i], 0);
    }

    private unsafe void Decode(byte[] report, int length)
    {
        fixed (byte* data = report)
        {
            for (int i = 0; i < AxisCount; i++)
            {
                // Models split translation and rotation across reports. Skip axes this report does not carry.
                if (report[0] != axes[i].ReportId ||
                    HidP_GetUsageValue(0, GenericDesktop, 0, (ushort)(FirstAxisUsage + i), out uint raw, preparsed, data, (uint)length) != HidSuccess)
                    continue;
                // A hard push can report past the logical range. Learn ignores out-of-range values, so clamp.
                Volatile.Write(ref values[i], Math.Clamp(axes[i].Signed(raw), axes[i].Minimum, axes[i].Maximum));
            }
        }
    }

    private static unsafe AxisCaps? ReadAxisCaps(nint preparsed, ushort usage)
    {
        var caps = new HidValueCaps();
        ushort count = 1;
        if (HidP_GetSpecificValueCaps(0, GenericDesktop, 0, usage, &caps, ref count, preparsed) != HidSuccess || count < 1 ||
            caps.LogicalMin >= caps.LogicalMax || caps.BitSize is 0 or > 32)
            return null;
        return new AxisCaps(caps.ReportId, caps.BitSize, caps.LogicalMin, caps.LogicalMax);
    }

    public void Dispose()
    {
        stop.Cancel();
        try { reader.Wait(TimeSpan.FromSeconds(1)); }
        catch (AggregateException) { }
        handle.Dispose();
        HidD_FreePreparsedData(preparsed);
        stop.Dispose();
    }

    private readonly record struct AxisCaps(byte ReportId, int BitSize, int Minimum, int Maximum)
    {
        public int Signed(uint raw)
        {
            if (Minimum >= 0 || BitSize >= 32)
                return unchecked((int)raw);
            int shift = 32 - BitSize;
            return unchecked((int)(raw << shift)) >> shift;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        private unsafe fixed ushort reserved[17];
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    // HIDP_VALUE_CAPS, 72 bytes.
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct HidValueCaps
    {
        [FieldOffset(0)] public ushort UsagePage;
        [FieldOffset(2)] public byte ReportId;
        [FieldOffset(18)] public ushort BitSize;
        [FieldOffset(20)] public ushort ReportCount;
        [FieldOffset(40)] public int LogicalMin;
        [FieldOffset(44)] public int LogicalMax;
    }

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out nint preparsed);

    [DllImport("hid.dll")]
    private static extern bool HidD_FreePreparsedData(nint preparsed);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(nint preparsed, ref HidCaps caps);

    [DllImport("hid.dll")]
    private static extern unsafe int HidP_GetSpecificValueCaps(int reportType, ushort usagePage, ushort linkCollection, ushort usage,
        HidValueCaps* caps, ref ushort length, nint preparsed);

    [DllImport("hid.dll")]
    private static extern unsafe int HidP_GetUsageValue(int reportType, ushort usagePage, ushort linkCollection, ushort usage,
        out uint value, nint preparsed, byte* report, uint reportLength);
}
