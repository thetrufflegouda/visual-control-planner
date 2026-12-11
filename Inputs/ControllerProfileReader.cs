using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Vortice.DirectInput;

namespace VisualControlsBinder.Inputs;

internal static class ControllerProfileReader
{
    private const int VkbReportSize = 129;
    private const int VirpilReportSize = 37;

    public static byte[] ReadVkb(JoystickDevice device)
    {
        if (!device.Matches(0x231d, 0x0126) && !device.Matches(0x231d, 0x0127))
            throw new NotSupportedException("This VKB controller is outside the supported Gunfighter SCG layouts.");
        using var handle = Open(device, virpil: false);
        // The protocol has separate read and write commands. Only issue the identity and flash reads.
        byte[] identity = ReadVkbBlock(handle, 0x0b, 120);
        byte[] token = Decode(identity.AsSpan(0x58, 16), [0xf9, 0x14, 0x62, 0xa0, 0xd2, 0x6c, 0x8d, 0x4e, 0x88, 0xc6, 0xb0, 0x4c, 0x29]);
        try
        {
            byte[] encrypted = ReadVkbBlock(handle, 0x02, 1024);
            return Decode(encrypted, token.AsSpan(0, 15));
        }
        finally { Array.Clear(token); }
    }

    public static byte[] ReadVirpil(JoystickDevice device)
    {
        if (!device.Matches(0x3344, 0x8194))
            throw new NotSupportedException("This Virpil controller is outside the supported CM3 layout.");
        using var handle = Open(device, virpil: true);
        var profile = new byte[0x380];
        for (ushort offset = 0; offset < profile.Length; offset += 32)
        {
            var request = new byte[VirpilReportSize];
            request[0] = 2;
            request[1] = 1;
            BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(2), offset);
            request[4] = 32;
            SendFeature(handle, request);
            Thread.Sleep(12);
            byte[] reply = ReceiveFeature(handle, 2, VirpilReportSize);
            if (!reply.AsSpan(0, 5).SequenceEqual(request.AsSpan(0, 5)))
                throw new InvalidDataException("The CM3 returned an unexpected profile page.");
            reply.AsSpan(5).CopyTo(profile.AsSpan(offset));
        }
        return profile;
    }

    private static SafeFileHandle Open(JoystickDevice device, bool virpil)
    {
        using var input = DInput.DirectInput8Create();
        using var controller = input.CreateDevice(device.Id);
        string path = controller.Properties.InterfacePath;
        if (virpil)
            path = VirpilConfigurationInterface(path);
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var attributes = new HidAttributes { Size = Marshal.SizeOf<HidAttributes>() };
        if (HidD_GetAttributes(handle, ref attributes) && device.Matches(attributes.Vendor, attributes.Product))
            return handle;
        handle.Dispose();
        throw new IOException("The HID interface did not match the selected controller.");
    }

    private static string VirpilConfigurationInterface(string joystickPath)
    {
        Guid container = DeviceContainer(joystickPath);
        if (container == Guid.Empty)
            throw new IOException("Could not identify the CM3's USB device.");
        HidD_GetHidGuid(out Guid hid);
        const uint present = 0;
        if (CM_Get_Device_Interface_List_SizeW(out uint length, ref hid, null, present) != 0 || length < 2)
            throw new IOException("Could not enumerate the CM3's HID interfaces.");
        var paths = new char[length];
        if (CM_Get_Device_Interface_ListW(ref hid, null, paths, length, present) != 0)
            throw new IOException("Could not enumerate the CM3's HID interfaces.");
        var candidates = new string(paths).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(path => path.StartsWith(@"\\?\hid#vid_3344&pid_8194&mi_01#", StringComparison.OrdinalIgnoreCase)
                && DeviceContainer(path) == container).ToArray();
        return candidates.Length == 1 ? candidates[0] :
            throw new IOException("Could not identify a unique configuration interface for the selected CM3.");
    }

    private static Guid DeviceContainer(string path)
    {
        var instanceProperty = new DevicePropertyKey(new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), 256);
        var instances = new char[512];
        uint size = (uint)(instances.Length * sizeof(char));
        if (CM_Get_Device_Interface_PropertyW(path, ref instanceProperty, out uint type, instances, ref size, 0) != 0 ||
            type != 0x12 || size <= sizeof(char))
            return Guid.Empty;
        string instance = new(instances, 0, (int)(size / sizeof(char)) - 1);
        if (CM_Locate_DevNodeW(out uint node, instance, 0) != 0)
            return Guid.Empty;
        var containerProperty = new DevicePropertyKey(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);
        size = 16;
        return CM_Get_DevNode_PropertyW(node, ref containerProperty, out type, out Guid container, ref size, 0) == 0 &&
            type == 0x0d && size == 16 ? container : Guid.Empty;
    }

    private static byte[] ReadVkbBlock(SafeFileHandle handle, byte command, ushort size)
    {
        command |= 0xc0;
        var request = new byte[VkbReportSize];
        request[0] = 0x59;
        request[1] = 0xa5;
        request[2] = command;
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(3), size);
        SendFeature(handle, request);

        byte[] header = [];
        bool retriedAfterIdentity = false;
        for (int attempt = 0; attempt < 20; attempt++)
        {
            Thread.Sleep(10);
            header = ReceiveFeature(handle, 0x59, VkbReportSize);
            if (header[1] == 0x5a && header[2] == command)
                break;
            // The first flash request after the identity read can return the stale identity frame.
            if (!retriedAfterIdentity && command == 0xc2 && header[1] == 0x5a && header[2] == 0x4b)
            {
                SendFeature(handle, request);
                retriedAfterIdentity = true;
            }
        }
        if (header[0] != 0x59 || header[1] != 0x5a || header[2] != command ||
            BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(3)) != size ||
            BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(5)) != 0)
            throw new InvalidDataException("The Gunfighter returned an unexpected profile header.");
        var block = new byte[size];
        header.AsSpan(9, Math.Min((int)size, VkbReportSize - 9)).CopyTo(block);
        for (int offset = VkbReportSize - 9; offset < size; offset += VkbReportSize - 1)
        {
            byte[] frame = ReceiveFeature(handle, 0x59, VkbReportSize);
            if (frame[0] != 0x59)
                throw new InvalidDataException("The Gunfighter profile reply ended early.");
            frame.AsSpan(1, Math.Min(VkbReportSize - 1, size - offset)).CopyTo(block.AsSpan(offset));
        }
        if (WireChecksum(block) != BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(7)))
            throw new InvalidDataException("The Gunfighter profile checksum did not match.");
        return block;
    }

    private static ushort WireChecksum(ReadOnlySpan<byte> data)
    {
        int crc = 0xffff;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xa001 : 0);
        }
        return (ushort)crc;
    }

    private static byte[] Decode(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key)
    {
        Span<byte> state = stackalloc byte[256];
        for (int index = 0; index < state.Length; index++)
            state[index] = (byte)index;
        int j = 0;
        for (int index = 0; index < state.Length; index++)
        {
            j = (j + state[index] + key[index % key.Length]) & 255;
            (state[index], state[j]) = (state[j], state[index]);
        }
        var decoded = new byte[data.Length];
        j = 0;
        int i = 0;
        for (int index = 0; index < data.Length; index++)
        {
            i = (i + 1) & 255;
            j = (j + state[i]) & 255;
            (state[i], state[j]) = (state[j], state[i]);
            decoded[index] = (byte)(data[index] ^ state[(state[i] + state[j]) & 255]);
        }
        return decoded;
    }

    private static void SendFeature(SafeFileHandle handle, byte[] report)
    {
        if (!HidD_SetFeature(handle, report, report.Length))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not request the controller profile over HID.");
    }

    private static byte[] ReceiveFeature(SafeFileHandle handle, byte reportId, int size)
    {
        var report = new byte[size];
        report[0] = reportId;
        if (!HidD_GetFeature(handle, report, report.Length))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not read the controller profile over HID.");
        return report;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidAttributes
    {
        public int Size;
        public ushort Vendor;
        public ushort Product;
        public ushort Version;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevicePropertyKey(Guid format, uint property)
    {
        public Guid Format = format;
        public uint Property = property;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid guid);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid guid, string? device, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_Interface_ListW(ref Guid guid, string? device, [Out] char[] paths, uint length, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_Interface_PropertyW(string path, ref DevicePropertyKey key, out uint type,
        [Out] char[] value, ref uint size, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint node, string instance, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_PropertyW(uint node, ref DevicePropertyKey key, out uint type,
        out Guid value, ref uint size, uint flags);

    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetAttributes(SafeFileHandle handle, ref HidAttributes attributes);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_SetFeature(SafeFileHandle handle, [In] byte[] report, int size);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetFeature(SafeFileHandle handle, [In, Out] byte[] report, int size);
}
