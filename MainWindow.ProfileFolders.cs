using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using VisualControlsBinder.Games;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private string ProfileDialogDirectory(GameTarget game)
    {
        if (OutputFor(game) == OutputMode.JoystickGremlin)
            return GremlinProfileDirectory(game);
        if (game.IsMsfs)
            return NativeProfileDirectory(game, CurrentProfilePath(game));
        return game.IsSwg ? SwgProfileDirectory(game)
            : NativeProfileDirectory(game, _plan.SourceProfiles.GetValueOrDefault(ScopeOf(game)));
    }

    private string GremlinProfileDirectory(GameTarget game) =>
        ExistingProfileDirectory([Path.GetDirectoryName(GremlinProfilePath(game))]);

    private string NativeProfileDirectory(GameTarget game, string? preferredProfile = null)
    {
        if (Path.GetDirectoryName(preferredProfile) is { } preferred && Directory.Exists(preferred))
            return preferred;
        string install = GameFolder(game);
        string?[] defaults = game.Kind switch
        {
            GameKind.StarCitizen => [Path.GetDirectoryName(StarCitizenGame.FindProfile(install)), StarCitizenGame.MappingsDirectory(install)],
            GameKind.Swg => [.. SwgCatalog.ProfileFolders(install)],
            GameKind.Il2 => [Il2Game.BindingsDirectory(install)],
            GameKind.WarThunder => [Path.GetDirectoryName(WarThunderGame.FindActiveProfile()), WarThunderGame.SavesDirectory],
            GameKind.Elite => [EliteDangerousGame.BindingsDirectory, EliteDangerousGame.SchemeDirectory(install)],
            GameKind.CliffsOfDover => [CliffsOfDoverGame.BindingsDirectory],
            GameKind.AceCombat8 => [AceCombat8Game.ConfigDirectory],
            GameKind.Squadrons => [SquadronsGame.SettingsFolderForInstall(install)],
            GameKind.Msfs2020 or GameKind.Msfs2024 => [MsfsGame.FindProfileFolder(install, game.Kind == GameKind.Msfs2024)],
            _ => []
        };
        return ExistingProfileDirectory([.. defaults, install]);
    }

    private string SwgProfileDirectory(GameTarget game) => NativeProfileDirectory(game,
        _profiles.SwgCatalog?.SourceFiles.FirstOrDefault() ?? _plan.CharacterProfiles.GetValueOrDefault(game.Id));

    private static string ExistingProfileDirectory(string?[] folders) =>
        folders.OfType<string>().FirstOrDefault(Directory.Exists) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    internal static string? ShowGameFolderPicker(string title, string? preferred, Func<OpenFolderDialog, bool?> show)
    {
        var dialog = new OpenFolderDialog { Title = title };
        if (preferred is not null && Path.IsPathFullyQualified(preferred) && Directory.Exists(preferred))
        {
            dialog.InitialDirectory = preferred;
            try { return show(dialog) == true ? dialog.FolderName : null; }
            catch (Exception error) when (error is ArgumentException or COMException)
            {
                // An existing directory can still be rejected by the shell. Let Windows choose the starting folder.
                dialog = new OpenFolderDialog { Title = title };
            }
        }
        return show(dialog) == true ? dialog.FolderName : null;
    }
}
