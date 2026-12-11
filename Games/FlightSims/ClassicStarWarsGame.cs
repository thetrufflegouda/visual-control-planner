using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace VisualControlsBinder.Games;

internal sealed record ClassicStarWarsEdition(string Id, string Name, string SteamFolder,
    string DataFolder, string Executable, string? WindowsConfig = null, string? DosConfig = null,
    ClassicBinaryJoystickLayout? BinaryConfig = null, bool TieFighter = false)
{
    public bool HasDirectBindings => WindowsConfig is not null || DosConfig is not null || BinaryConfig is not null;
    public string InstallFolder => GameInstallations.SteamGame(SteamFolder);
    public string DataPath(string root) => Path.Combine(root, DataFolder);
}

internal static partial class ClassicStarWarsGame
{
    internal const string Map = "Classic Star Wars";
    private const string XWing = "STAR WARS X-Wing";
    private const string Tie = "STAR WARS Tie Fighter";
    private const string Xvt = "STAR WARS X-Wing vs TIE Fighter";
    private const string Xwa = "Star Wars X-Wing Alliance";

    public static IReadOnlyList<ClassicStarWarsEdition> Editions { get; } =
    [
        new("x-wing-1993", "Star Wars: X-Wing (1993 DOS)", XWing, "classic", "DOSBox", DosConfig: "dosbox_xwing"),
        new("x-wing-1994", "Star Wars: X-Wing (1994 CD-ROM)", XWing, "collectors_cd", "DOSBox", DosConfig: "dosbox_xwingcd"),
        new("x-wing-1998", "Star Wars: X-Wing (1998 Windows)", XWing, "remastered", "XWING95",
            BinaryConfig: new("prefs.cfg", 96, 32, ButtonCount: 28, HasHat: true)),
        new("tie-fighter-1994", "Star Wars: TIE Fighter (1994 DOS)", Tie, "classic", "DOSBox", DosConfig: "dosbox_tie", TieFighter: true),
        new("tie-fighter-1995", "Star Wars: TIE Fighter (1995 CD-ROM)", Tie, "collectors_cd", "DOSBox", DosConfig: "dosbox_tiecd", TieFighter: true),
        new("tie-fighter-1998", "Star Wars: TIE Fighter (1998 Windows)", Tie, "remastered", "TIE95",
            BinaryConfig: new("foption.cfg", 62, 26), TieFighter: true),
        new("x-wing-vs-tie-fighter", "Star Wars: X-Wing vs. TIE Fighter", Xvt, "", "z_xvt__", WindowsConfig: "Config.cfg"),
        new("x-wing-balance-of-power", "Star Wars: X-Wing vs. TIE Fighter · Balance of Power", Xvt, "BalanceOfPower", "z_xvt__",
            WindowsConfig: "config2.cfg"),
        new("x-wing-alliance", "Star Wars: X-Wing Alliance", Xwa, "", "xwingalliance", WindowsConfig: "config.cfg")
    ];

    public static IReadOnlyList<GameAction> ReadActions(ClassicStarWarsEdition edition, string root)
    {
        if (edition.DosConfig is not null)
            return ClassicDosBoxBindings.Actions(edition.TieFighter);
        var data = edition.DataPath(root);
        var candidates = new[] { Path.Combine(data, "JOYSTICK.TXT"), Path.Combine(data, "X-Wing Data", "JOYSTICK.TXT") };
        var path = candidates.FirstOrDefault(File.Exists) ??
            throw new FileNotFoundException("Choose the Steam game folder containing JOYSTICK.TXT.");
        var actions = File.ReadLines(path, Encoding.Latin1).Select(ReadAction).OfType<GameAction>()
            .DistinctBy(action => action.Id).ToArray();
        if (actions.Length == 0)
            throw new InvalidDataException("No joystick commands were found in JOYSTICK.TXT.");
        return actions;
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
