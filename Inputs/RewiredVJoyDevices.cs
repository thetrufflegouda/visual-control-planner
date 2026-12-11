using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace VisualControlsBinder.Inputs;

internal sealed record RewiredVJoyDevice(int Id, Guid Instance, IReadOnlySet<int> Axes, int Buttons);

internal static unsafe class RewiredVJoyDevices
{
    private const uint DeviceName = 0x20000007;
    private const uint DeviceInfo = 0x2000000b;
    private const uint PreparsedData = 0x20000005;
    private const int HidSuccess = 0x00110000;
    private const int CapabilitySize = 72;
    private const uint Hid = 2;

    public static IReadOnlyList<RewiredVJoyDevice> Read()
    {
        uint count = 0;
        uint entrySize = (uint)sizeof(RawDevice);
        if (GetRawInputDeviceList(null, ref count, entrySize) == uint.MaxValue || count > 4096)
            throw new IOException("Windows could not enumerate the vJoy controllers.");
        if (count == 0)
            return [];
        var devices = new RawDevice[count];
        fixed (RawDevice* entries = devices)
        {
            count = GetRawInputDeviceList(entries, ref count, entrySize);
            if (count == uint.MaxValue || count > devices.Length)
                throw new IOException("The Windows controller list changed. Try writing the bindings again.");
        }
        return devices.Take((int)count).Where(device => device.Type == Hid)
            .Select(device => ReadVJoy(device.Handle)).OfType<RewiredVJoyDevice>().OrderBy(device => device.Id).ToArray();
    }

    private static RewiredVJoyDevice? ReadVJoy(nint handle)
    {
        uint size = 32;
        uint* info = stackalloc uint[8];
        info[0] = size;
        if (GetRawInputDeviceInfo(handle, DeviceInfo, info, ref size) == uint.MaxValue ||
            info[2] != 0x1234 || info[3] != 0xbead)
            return null;

        size = 0;
        if (GetRawInputDeviceInfo(handle, DeviceName, null, ref size) == uint.MaxValue || size is 0 or > 1024)
            return null;
        char* name = stackalloc char[(int)size + 1];
        if (GetRawInputDeviceInfo(handle, DeviceName, name, ref size) == uint.MaxValue)
            return null;
        var path = new string(name, 0, (int)size).TrimEnd('\0');
        int classId = path.LastIndexOf("#{", StringComparison.Ordinal);
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal) || classId < 5)
            return null;

        size = 0;
        if (GetRawInputDeviceInfo(handle, PreparsedData, null, ref size) == uint.MaxValue || size is 0 or > 64 * 1024)
            return null;
        var data = new byte[size];
        fixed (byte* p = data)
        {
            if (GetRawInputDeviceInfo(handle, PreparsedData, p, ref size) == uint.MaxValue)
                return null;
            ushort* capabilities = stackalloc ushort[32];
            if (HidP_GetCaps(p, capabilities) != HidSuccess)
                return null;
            var buttonCaps = ReadCapabilities(p, capabilities[23], buttons: true);
            var axisCaps = ReadCapabilities(p, capabilities[24], buttons: false);
            var buttonPages = buttonCaps.Where(cap => cap.Page == 9 && cap.Report is >= 1 and <= 16).ToArray();
            var desktop = axisCaps.Where(cap => cap.Page == 1 && cap.Report is >= 1 and <= 16).ToArray();
            int[] reports = buttonPages.Concat(desktop).Select(cap => cap.Report).Distinct().ToArray();
            if (reports is not [var id])
                return null;
            // Rewired derives the instance GUID from the Windows device instance ID.
            var instance = InstanceGuid(path);
            if (instance == Guid.Empty)
                return null;
            var axes = desktop.Where(cap => cap.Minimum is >= 0x30 and <= 0x37 && cap.Minimum == cap.Maximum)
                .Select(cap => cap.Minimum - 0x30 + 1).ToHashSet();
            int buttons = buttonPages.Select(cap => cap.Maximum).DefaultIfEmpty(0).Max();
            return new RewiredVJoyDevice(id, instance, axes, Math.Min(buttons, 128));
        }
    }

    internal static Guid InstanceGuid(string path)
    {
        int classId = path.LastIndexOf("#{", StringComparison.Ordinal);
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal) || classId < 5)
            return Guid.Empty;
        string instanceId = path[4..classId].Replace('#', '\\').ToUpperInvariant();
        return new Guid(SHA1.HashData(Encoding.UTF8.GetBytes(instanceId)).AsSpan(0, 16));
    }

    // Both HID capability structures have the same usage ranges and report ID.
    private readonly record struct Capability(int Page, int Report, int Minimum, int Maximum);

    private static Capability[] ReadCapabilities(byte* data, ushort count, bool buttons)
    {
        if (count is 0 or > 256)
            return [];
        var buffer = new byte[count * CapabilitySize];
        int status;
        fixed (byte* caps = buffer)
            status = buttons ? HidP_GetButtonCaps(0, caps, ref count, data) : HidP_GetValueCaps(0, caps, ref count, data);
        if (status != HidSuccess)
            return [];
        var list = new Capability[count];
        for (int i = 0; i < count; i++)
        {
            var cap = buffer.AsSpan(i * CapabilitySize, CapabilitySize);
            int first = BinaryPrimitives.ReadUInt16LittleEndian(cap[56..]);
            list[i] = new Capability(BinaryPrimitives.ReadUInt16LittleEndian(cap), cap[2], first,
                cap[12] != 0 ? BinaryPrimitives.ReadUInt16LittleEndian(cap[58..]) : first);
        }
        return list;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawDevice
    {
        public nint Handle;
        public uint Type;
    }

    [DllImport("user32.dll")]
    private static extern uint GetRawInputDeviceList(RawDevice* devices, ref uint count, uint size);
    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW")]
    private static extern uint GetRawInputDeviceInfo(nint device, uint command, void* data, ref uint size);
    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(byte* data, ushort* caps);
    [DllImport("hid.dll")]
    private static extern int HidP_GetButtonCaps(int reportType, byte* caps, ref ushort count, byte* data);
    [DllImport("hid.dll")]
    private static extern int HidP_GetValueCaps(int reportType, byte* caps, ref ushort count, byte* data);
}
