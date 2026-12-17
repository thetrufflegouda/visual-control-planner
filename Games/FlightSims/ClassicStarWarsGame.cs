using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace VisualControlsBinder.Games;

internal sealed record ClassicStarWarsEdition(string Id, string Name, string SteamFolder,
    string SteamAppId, string GogId, string GogFolder, string DataFolder, string Executable,
    string? WindowsConfig = null, string? DosConfig = null,
    ClassicBinaryJoystickLayout? BinaryConfig = null, bool TieFighter = false)
{
    public bool HasDirectBindings => WindowsConfig is not null || DosConfig is not null || BinaryConfig is not null;
    // Keep the install search below out of the generated record text.
    public override string ToString() => Name;

    public string InstallFolder =>GameInstallations.SteamGame(SteamFolder, SteamAppId, IsInstallation,
        () => StandaloneFolders().FirstOrDefault(IsInstallation));

    private IEnumerable<string> StandaloneFolders()
    {
        foreach (var folder in GameInstallations.RegistryPaths($@"Software\GOG.com\Games\{GogId}", "path")
            .Concat(GameInstallations.GogFolders(GogFolder, SteamFolder)))
            yield return folder;

        if (SteamAppId is "361690" or "361670")
        {
            string directory = SteamAppId == "361690" ? "XwingTie" : "XWingAlliance";
            yield return GameInstallations.StandaloneGame(Path.Combine("LucasArts", directory), IsInstallation);
        }
    }

    // Steam bundles editions in subfolders. GOG also distributes individual
    // editions, each with its own installation root and DOSBox configuration.
    public string DataPath(string root)
    {
        if (DataFolder.Length == 0)
            return root;
        string nested = Path.Combine(root, DataFolder);
        if (DataFolder == "BalanceOfPower")
            return IsExpansion(root) ? root : nested;
        return HasEditionFiles(root) && !HasEditionFiles(nested) ? root : nested;
    }

    internal bool IsInstallation(string root) => HasEditionFiles(DataPath(root));

    private static bool IsExpansion(string folder) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)).Equals("BalanceOfPower", StringComparison.OrdinalIgnoreCase) ||
        (File.Exists(Path.Combine(folder, "config2.cfg")) && !File.Exists(Path.Combine(folder, "config.cfg")));

    private bool HasEditionFiles(string folder) => DosConfig is not null
        ? File.Exists(Path.Combine(folder, "DOSBOX", "DOSBox.exe")) && File.Exists(Path.Combine(folder, DosConfig + ".conf"))
        : File.Exists(Path.Combine(folder, Executable + ".exe")) && ActionFile(folder) is not null;

    // Alliance and XvT both use JOYSTICK.TXT and config.cfg. The expansion
    // shares its executable name with XvT but writes a separate config2.cfg.
    internal bool IsDifferentEdition(string folder)
    {
        if (Id == "x-wing-vs-tie-fighter" && IsExpansion(folder))
            return true;
        return DosConfig is null && !File.Exists(Path.Combine(folder, Executable + ".exe")) &&
            ClassicStarWarsGame.Editions.Any(other => other.DosConfig is null && other.Executable != Executable &&
                File.Exists(Path.Combine(folder, other.Executable + ".exe")));
    }

    internal string? ActionFile(string folder)
    {
        if (IsDifferentEdition(folder))
            return null;
        string path = Path.Combine(folder, "JOYSTICK.TXT");
        if (File.Exists(path))
            return path;
        if (Id != "x-wing-1998")
            return null;
        path = Path.Combine(folder, "X-Wing Data", "JOYSTICK.TXT");
        return File.Exists(path) ? path : null;
    }
}

internal static partial class ClassicStarWarsGame
{
    internal const string Map = "Classic Star Wars";
    internal const string AxisMap = "Classic flight axes";
    internal static GameAction[] FlightAxes(ClassicStarWarsEdition edition) => edition.DosConfig != null ? [] :
        new[] { ("Yaw", "Yaw · Turn left / right"), ("Pitch", "Pitch · Up / down"),
            ("Throttle", "Throttle"), ("Rudder", "Roll · Rudder") }
        .Take(edition.Id == "x-wing-alliance" ? 4 : 3)
        .Select(a => new GameAction(AxisMap, a.Item1, "Flight axes", "", a.Item2, true)).ToArray();

    internal static int FixedAxis(GameAction action) => action.Map != AxisMap ? 0 : action.Id switch
    {
        "Yaw" => 1, "Pitch" => 2, "Throttle" => 3, "Rudder" => 6, _ => 0
    };
    private const string XWing = "STAR WARS X-Wing";
    private const string Tie = "STAR WARS Tie Fighter";
    private const string Xvt = "STAR WARS X-Wing vs TIE Fighter";
    private const string Xwa = "Star Wars X-Wing Alliance";

    public static IReadOnlyList<ClassicStarWarsEdition> Editions { get; } =
    [
        new("x-wing-1993", "Star Wars: X-Wing (1993 DOS)", XWing, "354430", "1207666383",
            "Star Wars - X-Wing (1993)", "classic", "DOSBox", DosConfig: "dosbox_xwing"),
        new("x-wing-1994", "Star Wars: X-Wing (1994 CD-ROM)", XWing, "354430", "1207667213",
            "Star Wars - X-Wing CD (1994)", "collectors_cd", "DOSBox", DosConfig: "dosbox_xwingcd"),
        new("x-wing-1998", "Star Wars: X-Wing (1998 Windows)", XWing, "354430", "1207666393",
            "Star Wars - X-Wing (1998)", "remastered", "XWING95",
            BinaryConfig: new("prefs.cfg", 96, 32, ButtonCount: 28, HasHat: true)),
        new("tie-fighter-1994", "Star Wars: TIE Fighter (1994 DOS)", Tie, "355250", "1207666403",
            "Star Wars - TIE Fighter (1994)", "classic", "DOSBox", DosConfig: "dosbox_tie", TieFighter: true),
        new("tie-fighter-1995", "Star Wars: TIE Fighter (1995 CD-ROM)", Tie, "355250", "1207667223",
            "Star Wars - TIE Fighter CD (1995)", "collectors_cd", "DOSBox", DosConfig: "dosbox_tiecd", TieFighter: true),
        new("tie-fighter-1998", "Star Wars: TIE Fighter (1998 Windows)", Tie, "355250", "1207666413",
            "Star Wars - TIE Fighter (1998)", "remastered", "TIE95",
            BinaryConfig: new("foption.cfg", 62, 26, ButtonCount: 28, HasHat: true), TieFighter: true),
        new("x-wing-vs-tie-fighter", "Star Wars: X-Wing vs. TIE Fighter", Xvt, "361690", "1421404508",
            "Star Wars - XvT", "", "z_xvt__", WindowsConfig: "Config.cfg"),
        new("x-wing-balance-of-power", "Star Wars: X-Wing vs. TIE Fighter · Balance of Power", Xvt, "361690", "1421404508",
            "Star Wars - XvT", "BalanceOfPower", "z_xvt__", WindowsConfig: "config2.cfg"),
        new("x-wing-alliance", "Star Wars: X-Wing Alliance", Xwa, "361670", "1421404763",
            "Star Wars - X-Wing Alliance", "", "xwingalliance", WindowsConfig: "config.cfg")
    ];

    // JOYSTICK.TXT lists keyboard aliases as separate command codes. Keep the
    // full catalog for reading existing bindings and collapse aliases for display.
    internal static IEnumerable<GameAction> PickerCommands(IEnumerable<GameAction> commands) =>
        commands.DistinctBy(a => (a.Map, a.Category, a.Section, a.Name.Trim().ToUpperInvariant(), a.IsAxis));

    public static IReadOnlyList<GameAction> ReadActions(ClassicStarWarsEdition edition, string root)
    {
        if (edition.DosConfig is not null)
            return ClassicDosBoxBindings.Actions(edition.TieFighter);
        var data = edition.DataPath(root);
        var path = edition.ActionFile(data) ??
            throw new FileNotFoundException("Choose the game installation or edition folder containing JOYSTICK.TXT.");
        var actions = File.ReadLines(path, Encoding.Latin1).Select(ReadAction).OfType<GameAction>()
            .DistinctBy(action => action.Id).ToArray();
        if (actions.Length == 0)
            throw new InvalidDataException("No joystick commands were found in JOYSTICK.TXT.");
        return [.. FlightAxes(edition), .. actions];
    }

    private static GameAction? ReadAction(string line)
    {
        var match = JoystickCommand().Match(line);
        if (!match.Success || !int.TryParse(match.Groups["code"].Value, out int code) || code is <= 0 or > 255)
            return null;
        string name = match.Groups["name"].Value.Trim();
        return name.Length == 0 ? null : new GameAction(Map, code.ToString(CultureInfo.InvariantCulture),
            "Joystick commands", "", name);
    }

    public static string? BindingPath(ClassicStarWarsEdition edition, string root)
    {
        string path = edition.DataPath(root);
        if (edition.IsDifferentEdition(path))
            return null;
        if (UsesAllianceHook(edition, root))
            return Path.Combine(path, ClassicAllianceBindings.FileName);
        if ((edition.BinaryConfig?.FileName ?? edition.WindowsConfig) is { } name)
            return Path.Combine(path, name);
        return edition.DosConfig is not null ? ClassicDosBoxBindings.MapperPath(edition, root) : null;
    }

    public static bool UsesAllianceHook(ClassicStarWarsEdition edition, string root) =>
        edition.Id == "x-wing-alliance" && File.Exists(Path.Combine(edition.DataPath(root), ClassicAllianceBindings.HookFileName));

    [GeneratedRegex(@"^\s*(?:![^!]+!)?(?<code>\d{1,3})\s+\S+\s+(?<name>[^\x00-\x1f]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex JoystickCommand();
}
