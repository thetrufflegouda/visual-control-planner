using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace VisualControlsBinder.Runtime;

// 3DxWare turns SpaceMouse motion into keyboard, mouse and joystick input for the focused program, which doubles
// the input a game gets through vJoy. Close it while a plan runs, and start it again when the plan stops or,
// after a crash, the next time VCP opens.
internal static class ThreeDxWarePause
{
    private const string ServiceName = "3DxService";
    private const string DefaultService = @"C:\Program Files\3Dconnexion\3DxWare\3DxWinCore\3DxService.exe";
    private static readonly string RecoveryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VisualControlPlanner", "3DxWarePause.json");

    // Returns null when 3DxWare is not running, so there is nothing to restart.
    public static ThreeDxWareLease? Pause()
    {
        var running = InstallProcesses(out string? service);
        if (running.Length == 0)
        {
            Dispose(running);
            return null;
        }
        Recover();
        if (File.Exists(RecoveryPath))
        {
            Dispose(running);
            throw new InvalidOperationException("Another VCP session has paused 3DxWare. Stop that plan before activating this one.");
        }
        using var owner = Process.GetCurrentProcess();
        var record = new RecoveryRecord(owner.Id, owner.StartTime.ToUniversalTime().Ticks, service ?? ServicePath());
        WriteRecovery(record);
        try
        {
            // Close the service first so it does not restart the helpers it supervises.
            foreach (var process in running.OrderBy(process => IsService(process) ? 0 : 1))
                Stop(process);
        }
        catch
        {
            Start(record.ServicePath);
            WriteRecovery(null);
            throw;
        }
        finally { Dispose(running); }
        return new ThreeDxWareLease(record);
    }

    // Restart 3DxWare after a VCP session that paused it ended without restoring it.
    public static void Recover()
    {
        if (ReadRecovery() is not { } record || IsOwnerRunning(record))
            return;
        Resume(record);
    }

    internal static void Resume(RecoveryRecord record)
    {
        if (ReadRecovery() != record)
            return;
        var running = InstallProcesses(out _);
        try
        {
            if (!running.Any(IsService))
                Start(record.ServicePath);
        }
        finally { Dispose(running); }
        WriteRecovery(null);
    }

    private static void Stop(Process process)
    {
        try
        {
            if (process.HasExited)
                return;
            process.Kill();
            if (!process.WaitForExit(5000))
                throw new InvalidOperationException($"3DxWare's {process.ProcessName} did not close. Close 3DxWare before activating this plan.");
        }
        catch (Win32Exception error)
        {
            throw new InvalidOperationException($"VCP could not close 3DxWare's {process.ProcessName}. {error.Message}", error);
        }
    }

    private static void Start(string path)
    {
        if (!File.Exists(path))
            throw new InvalidOperationException($"3DxWare was paused, but VCP could not find {path} to start it again.");
        using var process = Process.Start(new ProcessStartInfo(path, "-quiet")
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(path)!
        });
    }

    private static Process[] InstallProcesses(out string? service)
    {
        service = null;
        string root = InstallRoot();
        var matches = new List<Process>();
        foreach (var process in Process.GetProcesses())
        {
            string? path = null;
            try { path = process.MainModule?.FileName; }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
            if (path is not null && path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(process);
                if (IsService(process))
                    service = path;
                continue;
            }
            process.Dispose();
        }
        return [.. matches];
    }

    private static bool IsService(Process process) => process.ProcessName.Equals(ServiceName, StringComparison.OrdinalIgnoreCase);

    // The 3DxWare folder holds every program it starts, from the service to the on-screen menus.
    private static string InstallRoot() =>
        Path.GetDirectoryName(Path.GetDirectoryName(ServicePath()))!.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

    private static string ServicePath()
    {
        // The installer starts the service at sign-in from the machine's Run key.
        using var run = Registry.LocalMachine.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (run?.GetValue("3DxWare Service") is string command)
        {
            int end = command.StartsWith('"') ? command.IndexOf('"', 1) : command.IndexOf(' ');
            string path = command.StartsWith('"') ? command[1..Math.Max(1, end)] : end > 0 ? command[..end] : command;
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return path;
        }
        return DefaultService;
    }

    private static void Dispose(Process[] processes)
    {
        foreach (var process in processes)
            process.Dispose();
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

    private static RecoveryRecord? ReadRecovery() => !File.Exists(RecoveryPath) ? null :
        JsonSerializer.Deserialize<RecoveryRecord>(File.ReadAllBytes(RecoveryPath));

    private static void WriteRecovery(RecoveryRecord? record)
    {
        if (record is null)
        {
            File.Delete(RecoveryPath);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(RecoveryPath)!);
        var pending = RecoveryPath + ".pending";
        File.WriteAllBytes(pending, JsonSerializer.SerializeToUtf8Bytes(record));
        File.Move(pending, RecoveryPath, overwrite: true);
    }

    internal sealed record RecoveryRecord(int OwnerProcessId, long OwnerStartUtcTicks, string ServicePath);
}

internal sealed class ThreeDxWareLease(ThreeDxWarePause.RecoveryRecord record)
{
    private bool _restored;

    public void Restore()
    {
        if (_restored)
            return;
        ThreeDxWarePause.Resume(record);
        _restored = true;
    }
}
