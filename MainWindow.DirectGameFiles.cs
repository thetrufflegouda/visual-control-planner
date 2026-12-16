using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;
using VisualControlsBinder.Games;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private async void OpenGameFiles(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || SelectedGame is not { } game || !CanChangeGameFiles(game))
            return;
        if (game.UsesFileActionCatalog || UsesVirtualRoutes(game) && !game.IsSwg)
        {
            await EditNativeGameFiles(this);
            return;
        }
        var menu = BuildGameFilesMenu(button, game);
        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private ContextMenu BuildGameFilesMenu(Button button, GameTarget game)
    {
        bool direct = OutputFor(game) == OutputMode.DirectToGame;
        var source = direct ? CurrentProfilePath(game) : RoutedGameProfilePath(game);
        string? selectedName = game.IsMsfs ? _profiles.Msfs.FirstOrDefault(p => p.IsSelected(source))?.DisplayName : Path.GetFileName(source);
        var menu = new ContextMenu
        {
            Placement = PlacementMode.Bottom, PlacementTarget = button, MinWidth = 245
        };

        string profileName = game.Kind switch
        {
            GameKind.Dcs or GameKind.Msfs2020 or GameKind.Msfs2024 => "controller profile",
            GameKind.Swg => "character keymap",
            GameKind.Squadrons => "settings file",
            GameKind.AceCombat8 => "FlightStick.ini",
            _ => "binding profile"
        };
        if (!string.IsNullOrWhiteSpace(selectedName))
        {
            var selected = AddItem($"Selected · {selectedName}", null, help: source);
            selected.Header = new TextBlock { Text = $"Selected · {selectedName}" };
            AddSeparator();
        }
        if (game.ClassicEdition is null)
            AddItem($"Choose {profileName}…", ChooseSource, DcsSelectionReason(game),
                "Choose the saved game controls that VCP will update when you apply bindings.");
        if (game.Kind != GameKind.Squadrons)
        {
            string location = game.Kind switch
            {
                GameKind.CliffsOfDover => "Game installation or controls location…",
                GameKind.Swg => "Choose game install folder…",
                GameKind.Msfs2020 or GameKind.Msfs2024 => "Settings folder or control catalog…",
                _ => "Choose game install folder…"
            };
            AddItem(location, ChooseGameFolder, help: "Point VCP at the game so it can find available actions and binding files.");
        }
        if (direct || SupportsRoutedGameBindings(game))
            AddItem(ReadAssignmentsLabel, async (_, _) => await ChooseSavedAssignments(this, game), help: ReadAssignmentsHelp);
        if (!direct || game.ClassicEdition is not null)
            return menu;
        if (game.Kind == GameKind.Msfs2024)
            AddItem("Match presets…", (_, _) => ShowMsfsPresetGuide(_msfsGuideTargets),
                help: "See which presets to select for your controllers and how to apply them to all airplanes.");
        AddSeparator();
        bool template = UsesDirectProfileTemplate(game) && !game.IsStarCitizen;
        AddItem(template ? "New profile from template…" : "New profile…",
            (_, _) => UpdateDirectGameFile(game, duplicate: false), NewDirectProfileReason(game, source),
            template ? "Choose a compatible game profile as the starting point. Its settings carry into the new file."
                : "Create a new destination for this plan’s controller bindings.");
        AddItem("Duplicate selected profile…", (_, _) => UpdateDirectGameFile(game, duplicate: true),
            DuplicateDirectProfileReason(game, source), "Copy the selected game profile so you can apply changes to a separate file.");
        if (game.IsStarCitizen)
            AddItem("Convert selected profile to vJoy…", (_, _) => ConvertStarCitizenProfile(game, source!),
                File.Exists(source) ? null : "Choose a Star Citizen Controls profile first.",
                "Save a new vJoy plan and a new Star Citizen Controls profile.");

        return menu;

        void AddSeparator() => menu.Items.Add(new Separator { Style = (Style)FindResource("PlannerMenuDivider") });

        MenuItem AddItem(string label, RoutedEventHandler? action, string? unavailable = null, string? help = null)
        {
            var item = new MenuItem { Header = label, IsEnabled = action is not null && unavailable is null };
            if (action is not null)
                item.Click += (clicked, args) =>
                {
                    if (CanChangeGameFiles(game) && direct == (OutputFor(game) == OutputMode.DirectToGame))
                        action(clicked, args);
                };
            if ((unavailable ?? help) is { } details)
            {
                item.ToolTip = details;
                ToolTipService.SetShowOnDisabled(item, true);
                AutomationProperties.SetHelpText(item, details);
            }
            menu.Items.Add(item);
            return item;
        }
    }

    private bool CanChangeGameFiles(GameTarget game) => !_startingNative && !_exportInProgress &&
        SelectedGame?.Id == game.Id && (UsesVirtualRoutes(game) ? game.IsKerbal || CanConfigureVJoyGameBindings(game) : SupportsDirectBindings(game));

    private bool CanChangeDirectGameFiles(GameTarget game) =>
        CanChangeGameFiles(game) && OutputFor(game) == OutputMode.DirectToGame;

    private string? DcsSelectionReason(GameTarget game) => game.Kind == GameKind.Dcs && (_aircraft is null || _hardware is null)
        ? "Choose the aircraft and controller in the planner first." : null;

    private static bool UsesDirectProfileTemplate(GameTarget game) => game.Kind is
        GameKind.StarCitizen or GameKind.WarThunder or GameKind.Elite or GameKind.CliffsOfDover or GameKind.Il2;

    private bool IsDirectIl2Aircraft(GameTarget game) => game.Kind == GameKind.Il2 &&
        _plan.Aircraft.GetValueOrDefault(game.Id) is { Length: > 0 };

    private string? NewDirectProfileReason(GameTarget game, string? source)
    {
        if (DcsSelectionReason(game) is { } dcs)
            return dcs;
        if (IsDirectIl2Aircraft(game))
            return "VCP creates a separate aircraft profile from Global when you apply bindings.";
        return game.Kind switch
        {
            GameKind.Dcs when File.Exists(source) => "Use Duplicate selected profile for this controller's existing profile.",
            GameKind.Dcs when _selectedDcsProfile?.Error is not null => "Choose the active controller profile in DCS before creating it.",
            GameKind.Dcs when _hardware is not { } hardware || ConnectedDevice(hardware) is null =>
                "Connect the controller so DCS can identify the active profile filename.",
            GameKind.Swg => "Save controls in SWG to create the character's keymaps.",
            GameKind.Squadrons => "VCP creates the Squadrons controls file when you apply bindings.",
            GameKind.Msfs2020 or GameKind.Msfs2024 => "VCP creates missing controller presets when you apply bindings.",
            GameKind.AceCombat8 => AceCombat8SingleFile,
            _ => null
        };
    }

    private string? DuplicateDirectProfileReason(GameTarget game, string? source)
    {
        if (DcsSelectionReason(game) is { } dcs)
            return dcs;
        if (IsDirectIl2Aircraft(game))
            return "Manage aircraft key mapping profiles in IL-2. VCP can duplicate the Global pair.";
        if (game.Kind == GameKind.Dcs && _selectedDcsProfile?.Error is { } error)
            return error;
        if (game.Kind == GameKind.AceCombat8)
            return AceCombat8SingleFile;
        if (game.IsSwg && _profiles.SwgCatalog is not { SourceFiles.Count: > 0 })
            return "Choose a saved character keymap first.";
        if (!File.Exists(source))
            return $"Choose a saved {(game.IsMsfs ? "controller profile" : "game profile")} first.";
        if (game.IsMsfs && MsfsBindingProfile.IsCloudPath(source!))
            return "Xbox cloud presets must be duplicated in Microsoft Flight Simulator.";
        return null;
    }

    private async void UpdateDirectGameFile(GameTarget game, bool duplicate)
    {
        if (!CanChangeDirectGameFiles(game))
            return;
        var current = CurrentProfilePath(game);
        var unavailable = duplicate ? DuplicateDirectProfileReason(game, current) : NewDirectProfileReason(game, current);
        if (unavailable is not null)
        {
            Notify(unavailable);
            return;
        }
        try
        {
            string? path = game.Kind switch
            {
                GameKind.Dcs => CreateDcsProfile(),
                GameKind.Swg => CopySwgProfile(game),
                GameKind.Squadrons => DuplicateDirectSquadrons(game, current!),
                GameKind.Msfs2020 or GameKind.Msfs2024 => DuplicateDirectMsfs(game, current!),
                _ => StoreDirectProfileFromTemplate(game, duplicate ? current : null)
            };
            if (path is null)
                return;
            await LoadGame();
            var name = Path.GetFileName(path);
            Notify(game.Kind switch
            {
                GameKind.Swg => $"Selected a copy of the SWG keymap files in {Path.GetDirectoryName(path)}.",
                GameKind.Il2 when !Il2Game.NeedsCompanion(path) => $"Selected {name}. IL-2 still uses its active profile.",
                GameKind.Il2 => $"Selected {name} and {Path.GetFileName(Il2Profile.CompanionPath(path))}. IL-2 still uses its active file pair.",
                _ => $"{(duplicate ? "Duplicated" : "Created")} and selected {name}."
            });
        }
        catch (Exception error) { Notify(error.Message); }
    }

    private string? StoreDirectProfileFromTemplate(GameTarget game, string? original)
    {
        bool duplicate = original is not null;
        string filter = game.IsStarCitizen ? "Star Citizen profile (*.xml)|*.xml" : FlightProfileFilter(game.Kind);
        if (original is null && game.IsStarCitizen)
            original = StarCitizenGame.FindProfile(GameFolder(game));
        if (original is null)
        {
            var template = new OpenFileDialog
            {
                Title = $"Choose a template for the new {game.Name} profile", Filter = filter,
                InitialDirectory = NativeProfileDirectory(game, CurrentProfilePath(game))
            };
            if (template.ShowDialog(this) != true)
                return null;
            original = template.FileName;
        }
        var write = VerifiedProfileTemplate(game, original);
        string proposedName = DirectCopyName(game, duplicate ? original : null);
        var destination = PickNewProfilePath(duplicate ? $"Duplicate the {game.Name} profile" : $"Save a new {game.Name} profile",
            filter, proposedName, NativeProfileDirectory(game, original));
        if (destination is null)
            return null;
        if (game.Kind == GameKind.Il2)
            RequireIl2GlobalDestination(GameFolder(game), destination);
        if (game.Kind == GameKind.CliffsOfDover && !Path.GetExtension(destination).Equals(".ini", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Save the Cliffs of Dover profile with an .ini extension.");
        write(destination);
        _plan.SourceProfiles[ScopeOf(game)] = destination;
        return destination;
    }

    private static string DirectCopyName(GameTarget game, string? source)
    {
        if (source is null)
            return game.Kind switch
            {
                GameKind.StarCitizen => "layout_VCP_exported.xml",
                GameKind.Il2 => "VCP.actions",
                GameKind.WarThunder => "VCP.blk",
                GameKind.Elite => "VCP.4.2.binds",
                _ => "VCP-controls.ini"
            };
        string stem = Path.GetFileNameWithoutExtension(source);
        if (game.IsStarCitizen)
        {
            const string prefix = "layout_";
            const string suffix = "_exported";
            return stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                ? stem[..^suffix.Length] + "_copy_exported.xml" : "layout_VCP_copy_exported.xml";
        }
        if (game.Kind == GameKind.Elite)
            return EliteDangerousGame.PresetFileName(source) + " - copy.4.2.binds";
        return stem + " - copy" + Path.GetExtension(source);
    }

    private string? DuplicateDirectSquadrons(GameTarget game, string source)
    {
        var profile = Games.SquadronsProfile.Load(source);
        var folder = new OpenFolderDialog
        {
            Title = "Choose a folder for the copied Squadrons settings", InitialDirectory = NativeProfileDirectory(game, source)
        };
        if (folder.ShowDialog(this) != true)
            return null;
        string destination = Path.Combine(folder.FolderName, SquadronsGame.ProfileName);
        NativeBindingWrites.Commit([profile.ToCopy(destination)]);
        _plan.SourceProfiles[game.Id] = destination;
        return destination;
    }

    private string? DuplicateDirectMsfs(GameTarget game, string source)
    {
        var profile = MsfsBindingProfile.Load(source);
        profile.RequireShared();
        var destination = PickNewProfilePath("Duplicate the local Flight Simulator controller profile", "Controller XML (*.xml)|*.xml",
            Path.GetFileNameWithoutExtension(source) + " - copy.xml", NativeProfileDirectory(game, source));
        if (destination is null)
            return null;
        NativeBindingWrites.Commit([profile.ToCopy(destination)]);
        _plan.SourceProfiles[MsfsBindingProfileKey(game)] = destination;
        return destination;
    }
}
