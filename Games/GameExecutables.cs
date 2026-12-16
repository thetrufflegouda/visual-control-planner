using System.IO;
using System.Text;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder.Games;

internal static class GameExecutables
{
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;

    // Client paths are relative to one installation. A launcher, setup tool or
    // another edition's client must never inherit the plan's visibility rules.
    private static string[] Clients(GameKind kind) => kind switch
    {
        GameKind.StarCitizen => [@"Bin64\StarCitizen.exe"],
        GameKind.Swg => ["SwgClient_r.exe", "SwgClient.exe", @"x64\SwgClient_r.exe", @"x64\dx12\SwgClient_r.exe",
            @"x64\SwgClient.exe", @"x64\dx12\SwgClient.exe", "SwgClient_tc.exe", @"x64\SwgClient_tc.exe",
            @"x64\dx12\SwgClient_tc.exe"],
        GameKind.WarThunder => [@"win64\aces.exe", @"win32\aces.exe", @"win-arm64ec\aces.exe", "aces.exe"],
        GameKind.Dcs => [@"bin\DCS.exe", @"bin-mt\DCS.exe"],
        GameKind.Il2 => [@"bin\game\Il-2.exe"],
        GameKind.Elite => [@"Products\elite-dangerous-odyssey-64\EliteDangerous64.exe",
            @"Products\elite-dangerous-64\EliteDangerous64.exe", @"elite-dangerous-odyssey-64\EliteDangerous64.exe",
            @"elite-dangerous-64\EliteDangerous64.exe", "EliteDangerous64.exe", "EliteDangerous.exe"],
        GameKind.Squadrons => ["starwarssquadrons.exe"],
        GameKind.Msfs2020 => ["FlightSimulator.exe"],
        GameKind.Msfs2024 => ["FlightSimulator2024.exe"],
        GameKind.CliffsOfDover => ["Launcher64.exe"],
        GameKind.KerbalSpaceProgram => ["KSP_x64.exe", "KSP.exe"],
        GameKind.AceCombat8 => [AceCombat8Game.Executable],
        _ => []
    };

    internal static bool HasSwgClient(string folder) =>
        Clients(GameKind.Swg).Any(relative => File.Exists(Path.Combine(folder, relative)));

    public static IEnumerable<string> ProcessNames(GameKind kind) =>
        kind == GameKind.ClassicStarWars
            ? ClassicStarWarsGame.Editions.Select(edition => edition.Executable + ".exe")
            : Clients(kind).Select(path => Path.GetFileName(path));

    private static bool ValidExecutable(string? path) => path is not null && Path.IsPathFullyQualified(path) &&
        IgnoreCase.Equals(Path.GetExtension(path), ".exe") && File.Exists(path);

    public static string[] Resolve(GameTarget game, string folder, string? selected = null, string? source = null)
    {
        if (!IgnoreCase.Equals(selected, source) && ValidExecutable(selected))
            return [Path.GetFullPath(selected!)];

        // An imported action catalog can identify the game without a HidHide override.
        if (game.UsesFileActionCatalog && ValidExecutable(source))
        {
            if (game.IsKerbal && Clients(game.Kind).Contains(Path.GetFileName(source), IgnoreCase))
                return FirstInstall([Path.GetDirectoryName(source)!], Clients(game.Kind));
            return [Path.GetFullPath(source!)];
        }

        if (game.ClassicEdition is { } edition)
            return FirstInstall(InstallFolders(game, folder).Select(edition.DataPath).Where(path => !edition.IsDifferentEdition(path)),
                [edition.DosConfig is null ? edition.Executable + ".exe" : @"DOSBOX\DOSBox.exe"]);
        var paths = Clients(game.Kind);
        if (paths.Length == 0)
            return [];
        return FirstInstall(InstallFolders(game, folder), paths);
    }

    private static string[] FirstInstall(IEnumerable<string> folders, string[] paths)
    {
        foreach (string root in folders.Select(GameInstallations.NormalizePath).OfType<string>().Distinct(IgnoreCase))
        {
            var matches = paths.Select(path => Path.Combine(root, path)).Where(File.Exists).Distinct(IgnoreCase).ToArray();
            if (matches.Length > 0)
                return matches;
        }
        return [];
    }

    private static IEnumerable<string> InstallFolders(GameTarget game, string folder)
    {
        yield return folder;
        if (game.IsMsfs)
        {
            bool modern = game.Kind == GameKind.Msfs2024;
            var store = MsfsGame.StoreOf(folder, modern);
            if (store == MsfsGame.Storefront.Unknown || MsfsGame.StoreOf(game.Folder, modern) == store)
                yield return game.Folder;
            foreach (var content in MsfsContentFolders(folder, modern))
                yield return content;
            if (store != MsfsGame.Storefront.Steam)
                foreach (var package in GameInstallations.FlightSimulatorPackages(modern))
                    yield return package;
            yield break;
        }
        if (game.Kind == GameKind.Squadrons)
        {
            foreach (string install in SquadronsClients(folder, GameInstallations.SquadronsFolders().Prepend(game.Folder)))
                yield return install;
            yield break;
        }
        yield return game.Folder;
        if (game.ClassicEdition is { } edition)
        {
            yield return edition.InstallFolder;
            yield break;
        }
        (string, string)? steam = game.Kind switch
        {
            GameKind.Elite => ("Elite Dangerous", "359320"),
            GameKind.Dcs => ("DCSWorld", "223750"),
            GameKind.WarThunder => ("War Thunder", "236390"),
            GameKind.Il2 => ("IL-2 Sturmovik Battle of Stalingrad", "307960"),
            GameKind.CliffsOfDover => ("IL-2 Sturmovik Cliffs of Dover Blitz", "754530"),
            GameKind.KerbalSpaceProgram => ("Kerbal Space Program", "220200"),
            GameKind.AceCombat8 => ("ACE COMBAT 8", AceCombat8Game.SteamAppId),
            _ => null
        };
        if (steam is { } title)
            foreach (var path in GameInstallations.SteamFolders(title.Item1, title.Item2))
                yield return path;
        // The installation may have moved while the plan or app was open.
        string? standalone = game.Kind switch
        {
            GameKind.StarCitizen => StarCitizenInstall.ResolveLiveDirectory(folder) ?? StarCitizenInstall.Find(),
            GameKind.Swg => StandaloneFlightSimInstalls.FindSwg(game.Id),
            GameKind.KerbalSpaceProgram => StandaloneFlightSimInstalls.FindKerbal(),
            GameKind.Elite => StandaloneFlightSimInstalls.FindEliteDangerous(),
            GameKind.WarThunder => StandaloneFlightSimInstalls.FindWarThunder(),
            GameKind.Il2 => StandaloneFlightSimInstalls.FindIl2(),
            GameKind.Dcs => DcsInstall.FindStandalone(),
            _ => null
        };
        if (standalone is not null)
            yield return standalone;
    }

    internal static IEnumerable<string> SquadronsClients(string selected, IEnumerable<string> installs)
    {
        string? game = Path.GetFileName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(selected)));
        bool? steam = IgnoreCase.Equals(game, "STAR WARS Squadrons Steam") ? true :
            IgnoreCase.Equals(game, "STAR WARS Squadrons") ? false : null;
        return steam is null ? installs : installs.Where(folder =>
            folder.Replace('/', '\\').Contains(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase) == steam);
    }

    internal static IEnumerable<string> MsfsContentFolders(string selected, bool modern)
    {
        if (!string.IsNullOrWhiteSpace(selected))
        {
            yield return selected;
            yield return Path.Combine(selected, "Content");
        }
        string name = modern ? "Microsoft Flight Simulator 2024" : "Microsoft Flight Simulator";
        var store = MsfsGame.StoreOf(selected, modern);
        if (store != MsfsGame.Storefront.Steam)
        {
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
            {
                string root = drive.RootDirectory.FullName;
                if (XboxLibrary(root) is { } library)
                    yield return Path.Combine(library, name, "Content");
                yield return Path.Combine(root, "XboxGames", name, "Content");
                yield return Path.Combine(root, "Xbox Games", name, "Content");
            }
        }
        if (store == MsfsGame.Storefront.Microsoft)
            yield break;
        foreach (string installation in GameInstallations.SteamFolders(modern ? "Limitless" : "MicrosoftFlightSimulator",
            modern ? "2537590" : "1250410"))
        {
            yield return installation;
            yield return Path.Combine(installation, "Content");
        }
        foreach (string library in GameInstallations.SteamLibraries())
            foreach (string steamName in modern ? new[] { "MSFS2024", name } : [name])
            {
                string installation = Path.Combine(library, "steamapps", "common", steamName);
                yield return installation;
                yield return Path.Combine(installation, "Content");
            }
    }

    internal static string? XboxLibrary(string root)
    {
        try
        {
            var marker = new FileInfo(Path.Combine(root, ".GamingRoot"));
            if (!marker.Exists || marker.Length is < 10 or > 4096 || marker.Length % 2 != 0)
                return null;
            var data = File.ReadAllBytes(marker.FullName);
            if (data.Length < 10 || !data.AsSpan(0, 8).SequenceEqual("RGBX\u0001\0\0\0"u8))
                return null;
            string folder = Encoding.Unicode.GetString(data.AsSpan(8)).TrimEnd('\0');
            if (string.IsNullOrWhiteSpace(folder) || Path.IsPathRooted(folder) ||
                folder.Split('\\', '/').Any(part => part.Trim() is "" or "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                return null;
            return Path.Combine(root, folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
