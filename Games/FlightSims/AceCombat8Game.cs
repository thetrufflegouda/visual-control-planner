using System.Diagnostics;
using System.IO;

namespace VisualControlsBinder.Games;

// ACE COMBAT 8 keeps flight stick bindings in one FlightStick.ini per Windows user.
// The game rewrites that file, so players keep it read-only between edits.
internal static class AceCombat8Game
{
    public const string SteamAppId = "2288340";
    private const string SteamFolderName = "ACE COMBAT 8";
    private const string ProcessName = "AceCombat8";
    internal const string Executable = @"Game\Binaries\Win64\AceCombat8.exe";

    public static string DefaultInstallDirectory { get; } = GameInstallations.SteamGame(SteamFolderName, SteamAppId, IsInstallation);

    internal static bool IsInstallation(string directory) => File.Exists(Path.Combine(directory, Executable));

    public static string ConfigDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BANDAI NAMCO Entertainment", "ACE COMBAT 8", "Saved", "Config", "Windows");

    public static string DefaultProfilePath => Path.Combine(ConfigDirectory, AceCombat8Profile.FileName);

    public static void EnsureGameClosed()
    {
        var running = Process.GetProcessesByName(ProcessName);
        foreach (var process in running)
            process.Dispose();
        if (running.Length != 0)
            throw new InvalidOperationException("Close ACE COMBAT 8 before updating its flight stick settings.");
    }

    // The game overwrites FlightStick.ini unless it is read-only, so the file is
    // made writable only for the commit and set read-only again afterwards.
    public static void Commit(NativeBindingWrite write, bool keepReadOnly = true)
    {
        var file = new FileInfo(write.Path);
        bool wasReadOnly = file.Exists && file.IsReadOnly;
        if (wasReadOnly)
            file.IsReadOnly = false;
        try
        {
            NativeBindingWrites.Commit([write], EnsureGameClosed);
        }
        finally
        {
            file.Refresh();
            if (file.Exists && (keepReadOnly || wasReadOnly))
                file.IsReadOnly = true;
        }
    }
}
