using System.IO;
using Microsoft.Win32;
using VisualControlsBinder.Games;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private Action<string> VerifiedProfileTemplate(GameTarget game, string source) => game.Kind switch
    {
        GameKind.StarCitizen => StarCitizenGame.OpenForWrite(GameFolder(game), source).SaveAs,
        GameKind.WarThunder => WarThunderProfile.Load(source).SaveAs,
        GameKind.Elite => EliteDangerousGame.LoadProfile(source).SaveAs,
        GameKind.Il2 => Il2Profile.Load(source).SaveAs,
        GameKind.CliffsOfDover => destination =>
            NativeBindingWrites.Commit([CliffsBindingProfile.Load(source).ToWrite(destination)]),
        _ => throw new InvalidOperationException($"Native profiles are unavailable for {game.Name}.")
    };

    private string? CopySwgProfile(GameTarget game)
    {
        var catalog = _profiles.SwgCatalog ?? throw new InvalidOperationException("Choose an SWG character keymap to use as a template.");
        var template = SwgNativeProfile.Load(catalog.SourceFiles);
        var picker = new OpenFolderDialog { Title = "Choose a folder for the new SWG keymap files", InitialDirectory = SwgProfileDirectory(game) };
        if (picker.ShowDialog(this) != true)
            return null;
        template.SaveAs(picker.FolderName);
        var path = Path.Combine(picker.FolderName, Path.GetFileName(catalog.SourceFiles[0]));
        _plan.CharacterProfiles[game.Id] = path;
        return path;
    }

    private string? PickNewProfilePath(string title, string filter, string filename, string folder)
    {
        var picker = new SaveFileDialog
        {
            Title = title, Filter = filter, FileName = filename, DefaultExt = Path.GetExtension(filename),
            InitialDirectory = folder,
            OverwritePrompt = false
        };
        return picker.ShowDialog(this) == true ? picker.FileName : null;
    }
}
