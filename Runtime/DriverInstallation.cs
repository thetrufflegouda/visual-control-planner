using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace VisualControlsBinder.Runtime;

internal static class DriverInstallation
{
    private const string PreferenceKey = @"Software\VisualControlsBinder";
    private const string ProgressPrefix = "VCP_DRIVER_SETUP";
    private const string PendingSetupKey = "DriverSetupBeforeRestart";
    private static long BootTime => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Environment.TickCount64;

    public static string[] ResumeAfterRestart()
    {
        using var settings = Registry.CurrentUser.CreateSubKey(PreferenceKey);
        if (settings.GetValue(PendingSetupKey) is long previousBoot && previousBoot != 0)
        {
            if (Math.Abs(BootTime - previousBoot) < TimeSpan.FromSeconds(5).TotalMilliseconds)
                return [];
            var remaining = MissingDrivers();
            settings.SetValue(PendingSetupKey, 0L, RegistryValueKind.QWord);
            return remaining;
        }
        return [];
    }

    public static string[] MissingDrivers() =>
        new[] { "vJoy", "HidHide" }.Where(name => !HasService(name)).ToArray();

    private static bool HasService(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
        return key is not null;
    }

    public static async Task<bool> InstallAsync(IProgress<(string Stage, string Driver)> progress)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Install-Drivers.ps1");
        if (!File.Exists(script))
            throw new FileNotFoundException("Install-Drivers.ps1 should be in the same folder as VisualControlPlanner.exe.");
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-ReportProgress" })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Windows could not start driver setup.");
        var errors = process.StandardError.ReadToEndAsync();
        bool restart = false;
        while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (line.Split('|') is not [ProgressPrefix, var stage, var driver] || driver is not ("vJoy" or "HidHide"))
                continue;
            restart |= stage == "Restart";
            progress.Report((stage, driver));
        }
        await process.WaitForExitAsync().ConfigureAwait(false);
        string details = (await errors.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0)
        {
            string message = details.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ??
                $"Driver setup exited with code {process.ExitCode}.";
            throw new InvalidOperationException(message);
        }
        if (restart)
        {
            using var settings = Registry.CurrentUser.CreateSubKey(PreferenceKey);
            settings.SetValue(PendingSetupKey, BootTime, RegistryValueKind.QWord);
        }
        else if (MissingDrivers() is { Length: > 0 } missing)
            throw new InvalidOperationException($"Windows still reports {string.Join(" and ", missing)} as missing.");
        return restart;
    }
}
