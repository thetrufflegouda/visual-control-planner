using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace VisualControlsBinder.Runtime;

internal sealed record DriverVJoyDevice(int Id, int Buttons, IReadOnlyList<int> Axes, int Hats, bool ContinuousHats,
    IReadOnlyList<string>? ForceFeedbackEffects = null);
internal sealed record DriverVJoyState(bool Installed, bool Enabled, IReadOnlyList<DriverVJoyDevice> Devices);

internal static class DriverVJoyConfiguration
{
    private static readonly string[] AxisNames = ["x", "y", "z", "rx", "ry", "rz", "sl0", "sl1"];

    public static DriverVJoyState Read()
    {
        var api = DriverVJoyApi.Find();
        var enabled = api is not null && api.Enabled() != 0;
        return new DriverVJoyState(api is not null, enabled, enabled ? Enumerable.Range(1, 16)
            .Where(id => api!.Exists(id) != 0).Select(id => api!.Describe(id)).ToArray() : []);
    }

    public static void Configure(DriverVJoyDevice target, bool replaceExisting = false)
    {
        if (target.Id is < 1 or > 16 || target.Buttons is < 0 or > 128 || target.Hats is < 0 or > 4 ||
            target.Axes.Any(axis => axis is < 1 or > 8) || target.Axes.Count + target.Buttons + target.Hats == 0 ||
            target.Axes.Count != target.Axes.Distinct().Count())
            throw new ArgumentException("Choose a vJoy device 1–16 and at least one control, with up to 8 axes, 128 buttons and 4 hats.");

        var state = Read();
        if (!state.Enabled)
            throw new InvalidOperationException("Enable the vJoy driver before configuring devices.");
        var current = state.Devices.SingleOrDefault(device => device.Id == target.Id);
        var effects = target.ForceFeedbackEffects ?? current?.ForceFeedbackEffects ?? [];
        if (effects.Any(effect => !DriverVJoyApi.KnownEffects.Any(known => known.Name == effect)))
            throw new ArgumentException("The vJoy device contains an unknown force feedback effect.");
        target = target with { ForceFeedbackEffects = effects };
        if (Matches(current, target))
            return;
        if (current is not null && !replaceExisting)
            throw new InvalidOperationException($"vJoy {target.Id} already exists. Edit that device explicitly to change its configuration.");
        var api = DriverVJoyApi.Find()!;
        EnsureDevicesIdle(state, api);

        List<string> arguments = [target.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)];
        if (current is not null)
            arguments.Add("-f");
        arguments.Add("-a");
        arguments.AddRange(target.Axes.Select(axis => AxisNames[axis - 1]));
        arguments.AddRange(["-b", target.Buttons.ToString(System.Globalization.CultureInfo.InvariantCulture),
            target.ContinuousHats ? "-p" : "-s", target.Hats.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        if (effects.Count > 0)
        {
            arguments.Add("-e");
            arguments.AddRange(effects);
        }
        RunConfiguration(arguments);
        Verify(() => Matches(Read().Devices.SingleOrDefault(device => device.Id == target.Id), target),
            $"Windows did not report the requested layout for vJoy {target.Id}.");
    }

    public static void Remove(int id)
    {
        if (id is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(id), "Choose a vJoy device 1–16.");
        var state = Read();
        if (!state.Enabled)
            throw new InvalidOperationException("Enable the vJoy driver before removing a virtual device.");
        if (!state.Devices.Any(device => device.Id == id))
            return;
        EnsureDevicesIdle(state, DriverVJoyApi.Find()!);
        RunConfiguration(["-d", id.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        var remaining = state.Devices.Where(device => device.Id != id).ToArray();
        Verify(() =>
        {
            var devices = Read().Devices;
            return devices.All(device => device.Id != id) &&
                remaining.All(device => Matches(devices.SingleOrDefault(actual => actual.Id == device.Id), device));
        }, $"Windows did not report the requested removal of vJoy {id}. Check the device layout before activating this plan.");
    }

    public static void SetEnabled(bool enabled)
    {
        var state = Read();
        if (!state.Installed)
            throw new InvalidOperationException("Install vJoy before changing its driver state.");
        if (state.Enabled == enabled)
            return;
        EnsureDevicesIdle(state, DriverVJoyApi.Find()!);
        RunConfiguration(["enable", enabled ? "on" : "off"]);
        Verify(() => Read().Enabled == enabled, "Windows did not report the requested vJoy driver state.");
    }

    private static void EnsureDevicesIdle(DriverVJoyState state, DriverVJoyApi api)
    {
        foreach (var device in state.Devices)
            if (api.Status(device.Id) is DriverVJoyApi.Owned or DriverVJoyApi.Busy)
                throw new InvalidOperationException($"vJoy {device.Id} is in use. Stop the active plan and close any other remapper before changing vJoy devices.");
    }

    private static bool Matches(DriverVJoyDevice? actual, DriverVJoyDevice requested) => actual is not null &&
        actual.Buttons == requested.Buttons && actual.Hats == requested.Hats &&
        (actual.Hats == 0 || actual.ContinuousHats == requested.ContinuousHats) && actual.Axes.SequenceEqual(requested.Axes.Order()) &&
        (actual.ForceFeedbackEffects ?? []).ToHashSet(StringComparer.Ordinal).SetEquals(requested.ForceFeedbackEffects ?? []);

    private static void RunConfiguration(IEnumerable<string> arguments)
    {
        string? path = DriverVJoyApi.FindPath("vJoyConfig.exe");
        if (path is null)
            throw new InvalidOperationException("The vJoy configuration utility is missing. Install the signed vJoy setup with its configuration tools.");
        var start = new ProcessStartInfo(path) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("The vJoy configuration utility could not be started.");
            if (!process.WaitForExit(15000))
                throw new InvalidOperationException("The vJoy configuration utility is still running. Check its status before trying again.");
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"The vJoy configuration utility reported error {process.ExitCode}.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("The Windows prompt to configure vJoy was canceled.", error);
        }
    }

    private static void Verify(Func<bool> matches, string message)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (matches())
                return;
            Thread.Sleep(150);
        }
        throw new InvalidOperationException(message);
    }
}

internal sealed class DriverVJoyApi
{
    internal const int Owned = 0;
    internal const int Busy = 2;
    internal static readonly (int Usage, string Name)[] KnownEffects =
    [
        (0x26, "Const"), (0x27, "Ramp"), (0x30, "Sq"), (0x31, "Sine"), (0x32, "Tr"),
        (0x33, "StUp"), (0x34, "StDn"), (0x40, "Spr"), (0x41, "Dm"), (0x42, "Inr"), (0x43, "Fric")
    ];
    private static readonly object Sync = new();
    private static DriverVJoyApi? _api;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int DriverQuery();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int DeviceQuery(int device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void DeviceRelease(int device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int AxisQuery(int device, int usage);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int AxisRange(int device, int usage, out int value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int AxisWrite(int value, int device, int usage);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int ButtonWrite(int value, int device, byte button);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int HatWrite(int value, int device, byte hat);

    private DriverVJoyApi(nint module)
    {
        T Bind<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
        Enabled = Bind<DriverQuery>("vJoyEnabled");
        Exists = Bind<DeviceQuery>("isVJDExists");
        Status = Bind<DeviceQuery>("GetVJDStatus");
        Buttons = Bind<DeviceQuery>("GetVJDButtonNumber");
        ContinuousHats = Bind<DeviceQuery>("GetVJDContPovNumber");
        DiscreteHats = Bind<DeviceQuery>("GetVJDDiscPovNumber");
        ForceFeedbackEnabled = Bind<DeviceQuery>("IsDeviceFfb");
        ForceFeedbackEffect = Bind<AxisQuery>("IsDeviceFfbEffect");
        AxisExists = Bind<AxisQuery>("GetVJDAxisExist");
        AxisMinimum = Bind<AxisRange>("GetVJDAxisMin");
        AxisMaximum = Bind<AxisRange>("GetVJDAxisMax");
        Acquire = Bind<DeviceQuery>("AcquireVJD");
        Release = Bind<DeviceRelease>("RelinquishVJD");
        Reset = Bind<DeviceQuery>("ResetVJD");
        WriteAxis = Bind<AxisWrite>("SetAxis");
        WriteButton = Bind<ButtonWrite>("SetBtn");
        WriteContinuousHat = Bind<HatWrite>("SetContPov");
        WriteDiscreteHat = Bind<HatWrite>("SetDiscPov");
    }

    internal DriverQuery Enabled { get; }
    internal DeviceQuery Exists { get; }
    internal DeviceQuery Status { get; }
    private DeviceQuery Buttons { get; }
    private DeviceQuery ContinuousHats { get; }
    private DeviceQuery DiscreteHats { get; }
    private DeviceQuery ForceFeedbackEnabled { get; }
    private AxisQuery ForceFeedbackEffect { get; }
    private AxisQuery AxisExists { get; }
    internal AxisRange AxisMinimum { get; }
    internal AxisRange AxisMaximum { get; }
    internal DeviceQuery Acquire { get; }
    internal DeviceRelease Release { get; }
    internal DeviceQuery Reset { get; }
    internal AxisWrite WriteAxis { get; }
    internal ButtonWrite WriteButton { get; }
    internal HatWrite WriteContinuousHat { get; }
    internal HatWrite WriteDiscreteHat { get; }

    internal static DriverVJoyApi? Find()
    {
        lock (Sync)
        {
            if (_api is not null)
                return _api;
            var path = FindPath("vJoyInterface.dll");
            if (path is null || !NativeLibrary.TryLoad(path, out nint module))
                return null;
            try
            {
                _api = new DriverVJoyApi(module);
                return _api;
            }
            catch (EntryPointNotFoundException)
            {
                NativeLibrary.Free(module);
                return null;
            }
        }
    }

    internal static string? FindPath(string filename)
    {
        var installation = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "vJoy");
        return new[] { Path.Combine(installation, "x64", filename), Path.Combine(installation, "amd64", filename),
            Path.Combine(installation, filename) }.FirstOrDefault(File.Exists);
    }

    internal static int Usage(int axis) => 0x30 + axis - 1;

    internal DriverVJoyDevice Describe(int id)
    {
        var axes = Enumerable.Range(1, 8).Where(axis => AxisExists(id, Usage(axis)) == 1).ToArray();
        var continuous = Math.Clamp(ContinuousHats(id), 0, 4);
        var hats = continuous > 0 ? continuous : Math.Clamp(DiscreteHats(id), 0, 4);
        var effects = ForceFeedbackEnabled(id) != 0
            ? KnownEffects.Where(effect => ForceFeedbackEffect(id, effect.Usage) != 0).Select(effect => effect.Name).ToArray()
            : [];
        return new DriverVJoyDevice(id, Math.Clamp(Buttons(id), 0, 128), axes, hats, continuous > 0, effects);
    }
}
