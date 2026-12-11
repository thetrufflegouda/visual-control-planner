using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using SharpGen.Runtime;
using Vortice.DirectInput;

namespace VisualControlsBinder.Runtime;

internal sealed record DriverHidHideDevice(string InstanceId, string Name, Guid DirectInputId);
internal sealed record DriverHidHideState(bool Available, bool Active, bool Inverse, IReadOnlyList<string> HiddenDevices,
    IReadOnlyList<string> Applications);

internal static class DriverHidHide
{
    private const int GetApplications = 2048;
    private const int SetApplications = 2049;
    private const int GetDevices = 2050;
    private const int SetDevices = 2051;
    private const int GetActive = 2052;
    private const int SetActive = 2053;
    private const int GetInverse = 2054;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly string RecoveryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VisualControlPlanner", "HidHideActivation.json");
    private static Guid? _activeLease;

    public static DriverHidHideState Read()
    {
        using var handle = Open(allowMissing: true);
        return handle is null ? new DriverHidHideState(false, false, false, [], []) : Read(handle);
    }

    public static IReadOnlyList<DriverHidHideDevice> ReadDevices()
    {
        using var input = DInput.DirectInput8Create();
        var devices = new List<DriverHidHideDevice>();
        foreach (var device in input.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly))
        {
            if (device.ProductName.StartsWith("vJoy", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                using var controller = input.CreateDevice(device.InstanceGuid);
                var path = controller.Properties.InterfacePath;
                if (!string.IsNullOrEmpty(path) && FindInstanceId(path) is { } id &&
                    id.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase) &&
                    !id.Contains("VID_1234&PID_BEAD", StringComparison.OrdinalIgnoreCase))
                    devices.Add(new DriverHidHideDevice(id, device.ProductName.Trim(), device.InstanceGuid));
            }
            catch (SharpGenException)
            {
                // The controller was removed or does not expose a HID interface through DirectInput.
            }
        }
        return devices;
    }

    public static DriverHidHideLease Apply(IEnumerable<string> instanceIds, string? gameExecutable = null)
    {
        var requested = instanceIds.Distinct(Paths).ToArray();
        if (requested.Length == 0)
            return new DriverHidHideLease(null, []);
        return WithRecoveryLock(() => ApplyCore(requested, gameExecutable));
    }

    private static DriverHidHideLease ApplyCore(string[] requested, string? gameExecutable)
    {
        var unfinished = ReadRecovery();
        if (unfinished is not null && !Recover(unfinished))
            throw new InvalidOperationException("Another VCP session is managing HidHide. Stop that plan before activating this one.");

        var connected = ReadDevices().Select(device => device.InstanceId).ToHashSet(Paths);
        if (requested.Any(instance => !connected.Contains(instance)))
            throw new InvalidOperationException("Select a connected physical controller before applying HidHide.");

        using var handle = Open()!;
        var original = Read(handle);
        var ownPath = ImagePath(Environment.ProcessPath ?? throw new InvalidOperationException("Windows did not report the VCP executable path."));
        var gamePath = string.IsNullOrWhiteSpace(gameExecutable) ? null : ImagePath(gameExecutable);
        if (original.Inverse && (gamePath is null || Paths.Equals(gamePath, ownPath)))
            throw new InvalidOperationException("Choose the game's executable so HidHide knows which program should stop seeing the checked controllers.");
        if (original.Inverse && original.Applications.Contains(ownPath, Paths))
            throw new InvalidOperationException("HidHide is blocking VCP from reading the checked controllers. Remove VCP from HidHide’s list of blocked programs.");
        if (!original.Inverse && gamePath is not null && original.Applications.Contains(gamePath, Paths))
            throw new InvalidOperationException("HidHide exempts this game from blocking. Remove the game's exemption before applying this plan.");

        var newApplication = original.Inverse ? gamePath! : ownPath;
        var addedApplications = original.Applications.Contains(newApplication, Paths) ? Array.Empty<string>() : [newApplication];
        var addedDevices = requested.Except(original.HiddenDevices, Paths).ToArray();
        var expectedApplications = original.Applications.Concat(addedApplications).ToArray();
        var expectedDevices = original.HiddenDevices.Concat(addedDevices).ToArray();
        if (addedApplications.Length == 0 && addedDevices.Length == 0 && original.Active)
            return new DriverHidHideLease(null, requested);

        using var owner = Process.GetCurrentProcess();
        var record = new RecoveryRecord(Guid.NewGuid(), owner.Id, owner.StartTime.ToUniversalTime().Ticks, original, addedDevices, addedApplications);
        WriteRecovery(record);
        try
        {
            if (addedApplications.Length != 0)
                WriteList(handle, SetApplications, expectedApplications);
            if (addedDevices.Length != 0)
                WriteList(handle, SetDevices, expectedDevices);
            if (!original.Active)
                SetCloak(handle, true);
        }
        catch (Exception applyError)
        {
            try
            {
                Restore(handle, original, addedDevices, addedApplications);
                WriteRecovery(null);
            }
            catch (Exception restoreError)
            {
                throw new AggregateException("HidHide could not apply or restore the plan's device hiding.", applyError, restoreError);
            }
            throw;
        }
        _activeLease = record.Id;
        return new DriverHidHideLease(record.Id, requested);
    }

    public static bool Recover() => File.Exists(RecoveryPath) && WithRecoveryLock(() => ReadRecovery() is { } record && Recover(record));

    private static bool Recover(RecoveryRecord record)
    {
        if ((_activeLease == record.Id || record.OwnerProcessId != Environment.ProcessId) && IsOwnerRunning(record))
            return false;
        RestoreRecovery(record);
        return true;
    }

    internal static void Restore(Guid id) => WithRecoveryLock(() =>
    {
        if (ReadRecovery() is { } record && record.Id == id)
            RestoreRecovery(record);
        if (_activeLease == id)
            _activeLease = null;
        return true;
    });

    private static void RestoreRecovery(RecoveryRecord record)
    {
        using var handle = Open()!;
        Restore(handle, record.Original, record.AddedDevices, record.AddedApplications);
        WriteRecovery(null);
    }

    private static bool IsOwnerRunning(RecoveryRecord record)
    {
        try
        {
            using var owner = Process.GetProcessById(record.OwnerProcessId);
            return !owner.HasExited && owner.StartTime.ToUniversalTime().Ticks == record.OwnerStartUtcTicks;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return true; }
    }

    private static T WithRecoveryLock<T>(Func<T> operation)
    {
        using var mutex = new Mutex(false, @"Local\VisualControlPlanner.HidHideActivation");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(3)))
                throw new InvalidOperationException("Another VCP window is updating HidHide. Try again after it finishes.");
        }
        catch (AbandonedMutexException) { }
        try { return operation(); }
        finally { mutex.ReleaseMutex(); }
    }

    private static RecoveryRecord? ReadRecovery() => !File.Exists(RecoveryPath) ? null :
        JsonSerializer.Deserialize<RecoveryRecord>(File.ReadAllBytes(RecoveryPath));

    private static void WriteRecovery(RecoveryRecord? record)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RecoveryPath)!);
        var pending = RecoveryPath + ".pending";
        using (var stream = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(stream, record);
            stream.Flush(flushToDisk: true);
        }
        File.Move(pending, RecoveryPath, overwrite: true);
    }

    private sealed record RecoveryRecord(Guid Id, int OwnerProcessId, long OwnerStartUtcTicks, DriverHidHideState Original,
        string[] AddedDevices, string[] AddedApplications);

    private static void Restore(SafeFileHandle handle, DriverHidHideState original, string[] addedDevices, string[] addedApplications)
    {
        var current = Read(handle);
        var devices = current.HiddenDevices.Except(addedDevices, Paths).ToArray();
        var applications = current.Applications.Except(addedApplications, Paths).ToArray();
        // If something else changed the driver's configuration, leave its global enable state alone.
        if (!original.Active && current.Active && original.Inverse == current.Inverse &&
            devices.ToHashSet(Paths).SetEquals(original.HiddenDevices) && applications.ToHashSet(Paths).SetEquals(original.Applications))
            SetCloak(handle, false);
        if (devices.Length != current.HiddenDevices.Count)
            WriteList(handle, SetDevices, devices);
        if (applications.Length != current.Applications.Count)
            WriteList(handle, SetApplications, applications);
    }

    private static SafeFileHandle? Open(bool allowMissing = false)
    {
        var handle = CreateFile(@"\\.\HidHide", 0x80000000, 7, nint.Zero, 3, 0x80, nint.Zero);
        if (!handle.IsInvalid)
            return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        if (allowMissing && error is 2 or 3)
            return null;
        throw new Win32Exception(error, error is 5 or 32
            ? "HidHide is busy. Close its Configuration Client and try again."
            : "Could not open HidHide. Check its installation and restart status.");
    }

    private static DriverHidHideState Read(SafeFileHandle handle) => new(true, ReadFlag(handle, GetActive),
        ReadFlag(handle, GetInverse), ReadList(handle, GetDevices), ReadList(handle, GetApplications));

    private static string[] ReadList(SafeFileHandle handle, int command)
    {
        var size = Control(handle, command, null, null);
        if (size == 0)
            return [];
        var bytes = new byte[size];
        var count = Control(handle, command, null, bytes);
        return Encoding.Unicode.GetString(bytes, 0, count).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static void WriteList(SafeFileHandle handle, int command, string[] list) =>
        Control(handle, command, Encoding.Unicode.GetBytes(string.Join('\0', list) + "\0\0"), null);

    private static bool ReadFlag(SafeFileHandle handle, int command)
    {
        var bytes = new byte[1];
        if (Control(handle, command, null, bytes) != 1)
            throw new InvalidOperationException("HidHide returned an invalid state.");
        return bytes[0] != 0;
    }

    private static void SetCloak(SafeFileHandle handle, bool enabled) => Control(handle, SetActive, [enabled ? (byte)1 : (byte)0], null);

    private static int Control(SafeFileHandle handle, int function, byte[]? input, byte[]? output)
    {
        var command = (32769u << 16) | (1u << 14) | ((uint)function << 2);
        if (!DeviceIoControl(handle, command, input, input?.Length ?? 0, output, output?.Length ?? 0, out int size, nint.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "HidHide could not read or update its device and application settings.");
        return size;
    }

    private static string ImagePath(string file)
    {
        if (!Path.IsPathFullyQualified(file) || !string.Equals(Path.GetExtension(file), ".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
            throw new InvalidOperationException("Select an existing game executable for HidHide.");
        using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var result = new StringBuilder(1024);
        var length = GetFinalPathNameByHandle(handle, result, (uint)result.Capacity, 2);
        if (length >= result.Capacity)
        {
            result.EnsureCapacity((int)length + 1);
            length = GetFinalPathNameByHandle(handle, result, (uint)result.Capacity, 2);
        }
        if (length == 0 || length >= result.Capacity)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "HidHide could not resolve the executable's Windows device path.");
        return result.ToString();
    }

    private static string? FindInstanceId(string interfacePath)
    {
        var deviceSet = SetupDiCreateDeviceInfoList(nint.Zero, nint.Zero);
        if (deviceSet == (nint)(-1))
            return null;
        try
        {
            var interfaceData = new DeviceInfoData { Size = Marshal.SizeOf<DeviceInfoData>() };
            if (!SetupDiOpenDeviceInterface(deviceSet, interfacePath, 0, ref interfaceData))
                return null;
            var detail = new DeviceInfoData { Size = Marshal.SizeOf<DeviceInfoData>() };
            SetupDiGetDeviceInterfaceDetail(deviceSet, ref interfaceData, nint.Zero, 0, out var size, ref detail);
            if (size <= 0)
                return null;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.WriteInt32(buffer, nint.Size == 8 ? 8 : 6);
                if (!SetupDiGetDeviceInterfaceDetail(deviceSet, ref interfaceData, buffer, size, out _, ref detail))
                    return null;
            }
            finally { Marshal.FreeHGlobal(buffer); }
            var instance = new StringBuilder(256);
            return SetupDiGetDeviceInstanceId(deviceSet, ref detail, instance, instance.Capacity, out _) ? instance.ToString() : null;
        }
        finally { SetupDiDestroyDeviceInfoList(deviceSet); }
    }

    // SP_DEVICE_INTERFACE_DATA and SP_DEVINFO_DATA share this binary layout.
    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoData
    {
        public int Size;
        public Guid ClassGuid;
        public uint FlagsOrDevInst;
        public nint Reserved;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string filename, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint control, byte[]? input, int inputSize,
        [Out] byte[]? output, int outputSize, out int used, nint overlapped);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder result, uint length, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern nint SetupDiCreateDeviceInfoList(nint classGuid, nint window);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiOpenDeviceInterfaceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiOpenDeviceInterface(nint set, string path, uint flags, ref DeviceInfoData data);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(nint set, ref DeviceInfoData data, nint buffer,
        int size, out int required, ref DeviceInfoData device);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInstanceIdW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceId(nint set, ref DeviceInfoData data, StringBuilder id,
        int size, out int required);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint set);
}

internal sealed class DriverHidHideLease(Guid? leaseId, IReadOnlyList<string> devices) : IDisposable
{
    private bool _restored;
    public IReadOnlyList<string> Devices { get; } = devices;

    public void Restore()
    {
        if (_restored || leaseId is null)
            return;
        DriverHidHide.Restore(leaseId.Value);
        _restored = true;
    }

    public void Dispose() => Restore();
}
