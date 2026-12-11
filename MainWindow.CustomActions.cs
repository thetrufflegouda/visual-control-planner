using System.IO;
using System.Windows;
using Microsoft.Win32;
using VisualControlsBinder.Games;
using VisualControlsBinder.Planner;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private async void ManageCustomGameActions(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is { UsesFileActionCatalog: true } game)
            await EditCustomGameActions(game);
    }

    private async void DiscoverCustomGameActions(object sender, RoutedEventArgs e)
    {
        if (SelectedGame is not { UsesFileActionCatalog: true } game || _startingNative)
            return;

        var dialog = new OpenFileDialog
        {
            Title = "Choose the game executable",
            Filter = "Windows application (*.exe)|*.exe"
        };
        var initialExecutable = NativeSettings(game).GameExecutable;
        if ((Path.GetDirectoryName(initialExecutable) ?? GameFolder(game)) is { } directory && Directory.Exists(directory))
            dialog.InitialDirectory = directory;
        if (dialog.ShowDialog(this) != true)
            return;

        string executable = dialog.FileName;
        var plan = _plan;
        int request = _catalogRequest;
        DiscoverCustomActionsButton.IsEnabled = CustomGameActionsButton.IsEnabled = false;
        Notify($"Looking for binding files for {Path.GetFileNameWithoutExtension(executable)}…");
        try
        {
            var catalogs = await Task.Run(() => DiscoveredGameCatalog.FindNearExecutable(executable));
            if (_closed || !IsCurrentGameRequest(plan, game, request))
                return;
            if (catalogs.Count == 0)
            {
                Notify("No matching binding file found. Use Custom actions → Import binding file to choose one.");
                return;
            }
            var catalog = catalogs.Count == 1 ? catalogs[0] :
                ReviewWindow.Pick(this, "Choose the game's binding file", catalogs, width: 660);
            if (catalog is null || !IsCurrentGameRequest(plan, game, request))
                return;

            var file = await Task.Run(() => DiscoveredGameCatalog.ResolveActionNames(catalog.File, catalog.Path, executable));
            if (_closed || !IsCurrentGameRequest(plan, game, request))
                return;
            var actions = BindingImportReview.Resolve(this, file, out string? warning);
            if (actions is null || !IsCurrentGameRequest(plan, game, request))
                return;
            if (actions.Count == 0)
            {
                Notify("The selected file has no actions to import.");
                return;
            }
            var settings = NativeSettings(game);
            if (!string.Equals(settings.GameExecutable, initialExecutable, StringComparison.OrdinalIgnoreCase))
                return;
            string scope = ScopeOf(game);
            var source = new CustomActionSource(catalog.Path, file.ResolvedGameExecutable ?? executable);
            bool replace = !source.Matches(CustomActionOrigin(plan, scope));
            bool usesRewired = file.IsRewired || !actions.Any(action => action.ConfigNodeId is not null) &&
                DiscoveredGameCatalog.HasRewiredData(source.Executable);
            var existing = replace ? [] : plan.FileActions(game);
            var (additions, renamed) = CustomActionList.Import(existing, actions, file.IsRewired);
            plan.SetFileActions(game, existing.Select(action => renamed.GetValueOrDefault(action.Id, action)).Concat(additions).ToList());
            for (int i = 0; renamed.Count > 0 && i < plan.Edits.Count; i++)
                if (plan.Edits[i].Game == scope && renamed.TryGetValue(plan.Edits[i].Action.Id, out var action))
                    plan.Edits[i] = plan.Edits[i] with { Action = action };
            ApplyCustomActionSource(game, source, replace, file.IsRewired, usesRewired);
            if (replace || additions.Length + renamed.Count > 0)
            {
                ActionSearch.Clear();
                await LoadGame();
            }
            if (!_closed && ReferenceEquals(plan, _plan) && SelectedGame == game)
                Notify(warning ?? (replace ? $"Loaded {additions.Length} actions from {Path.GetFileName(catalog.Path)}." :
                    renamed.Count > 0 ? $"Updated {renamed.Count} actions and added {additions.Length} actions." :
                    additions.Length == 0 ? $"The actions from {Path.GetFileName(catalog.Path)} are already in this plan." :
                    $"Added {additions.Length} {(additions.Length == 1 ? "action" : "actions")} from {Path.GetFileName(catalog.Path)}."));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!_closed && IsCurrentGameRequest(plan, game, request))
                Notify(error.Message);
        }
        finally
        {
            DiscoverCustomActionsButton.IsEnabled = CustomGameActionsButton.IsEnabled = true;
        }
    }

    private async Task EditCustomGameActions(GameTarget game)
    {
        string scope = ScopeOf(game);
        var editor = new CustomActionsWindow(_plan.FileActions(game), NativeSettings(game).GameExecutable, CustomActionOrigin(_plan, scope)) { Owner = this };
        if (editor.ShowDialog() != true)
            return;
        var updated = editor.Result.ToDictionary(action => action.Id, StringComparer.Ordinal);
        var affected = _plan.Edits.Where(edit => edit.Game == scope &&
            (!updated.TryGetValue(edit.Action.Id, out var replacement) || replacement.IsAxis != edit.Action.IsAxis)).ToHashSet();
        if (!editor.ReplacedActions && affected.Count > 0 && !ReviewWindow.Confirm(this, "Save custom actions",
            $"This change affects {affected.Count} assignments in the plan. Removed actions and actions with a new input type will be unassigned.", "Save actions"))
            return;
        _plan.SetFileActions(game, editor.Result.ToList());
        if (editor.ImportedSource is { } source)
        {
            ApplyCustomActionSource(game, source, editor.ReplacedActions, editor.ImportedRewired, editor.ImportedRewired);
            if (editor.ReplacedActions)
                ActionSearch.Clear();
        }
        _plan.Edits.RemoveAll(affected.Contains);
        for (int index = 0; index < _plan.Edits.Count; index++)
        {
            var edit = _plan.Edits[index];
            if (edit.Game == scope && updated.TryGetValue(edit.Action.Id, out var updatedAction))
                _plan.Edits[index] = edit with { Action = updatedAction };
        }
        await LoadGame();
    }

    internal static CustomActionSource? CustomActionOrigin(BindingPlan plan, string scope)
    {
        var settings = plan.NativeSettings(scope);
        return settings.CustomActionOrigin ?? ((settings.CustomBindingFile ?? plan.GetRoutedProfile(scope, "")) is { } path
            ? new CustomActionSource(path, settings.GameExecutable) : null);
    }

    private void ApplyCustomActionSource(GameTarget game, CustomActionSource source, bool replace, bool rewiredSave, bool usesRewired)
    {
        string scope = ScopeOf(game);
        var updated = CustomActionList.SetSource(_plan, scope, source, replace, rewiredSave, usesRewired);
        if (updated != NativeSettings(game))
            SaveNativeSettings(game, updated);
    }

    private static bool SameCustomGameFile(NativePlanSettings settings, string? executable, string? file) =>
        string.Equals(settings.GameExecutable, executable, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(settings.CustomBindingFile, file, StringComparison.OrdinalIgnoreCase);

    private string? SquadronsProfile(GameTarget game) => _plan.SourceProfiles.GetValueOrDefault(game.Id) ?? SquadronsGame.FindProfile();

    private async Task ChooseSquadronsProfile(GameTarget game)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose the Squadrons settings file", Filter = "Squadrons settings|ProfileOptions_profile_synced|All files|*.*",
            InitialDirectory = NativeProfileDirectory(game, SquadronsProfile(game))
        };
        if (dialog.ShowDialog(this) != true)
            return;
        string source = dialog.FileName;
        var plan = _plan;
        int request = _catalogRequest;
        try
        {
            await Task.Run(() => SquadronsGame.LoadActions(source));
        }
        catch (Exception error)
        {
            if (IsCurrentGameRequest(plan, game, request))
                Notify(error.Message);
            return;
        }
        if (!IsCurrentGameRequest(plan, game, request))
            return;
        plan.SourceProfiles[game.Id] = source;
        await LoadGame();
    }

    private async Task ChooseMsfsSource(GameTarget game)
    {
        const string profile = "Control profile or ActionDB";
        const string folder = "Settings folder";
        var choice = ReviewWindow.Pick(this, "Microsoft Flight Simulator control files", new[] { profile, folder });
        if (choice == profile)
        {
            var picker = new OpenFileDialog
            {
                Title = "Choose a flight simulator control profile",
                Filter = "Named control files|*.xml;*.actiondb;*.inputprofile;inputprofile_*|All files|*.*",
                FilterIndex = 2, // Store profiles have no extension.
                InitialDirectory = NativeProfileDirectory(game, _plan.SourceProfiles.GetValueOrDefault(game.Id))
            };
            if (picker.ShowDialog(this) != true)
                return;
            string path = picker.FileName;
            string gameFolder = GameFolder(game);
            var plan = _plan;
            int request = _catalogRequest;
            try { await Task.Run(() => MsfsGame.LoadActions(gameFolder, path, game.Kind == GameKind.Msfs2024)); }
            catch (Exception error)
            {
                if (IsCurrentGameRequest(plan, game, request))
                    Notify(error.Message);
                return;
            }
            if (!IsCurrentGameRequest(plan, game, request))
                return;
            plan.SourceProfiles[game.Id] = path;
        }
        else if (choice == folder)
        {
            string? directory = ShowGameFolderPicker("Choose the flight simulator settings folder", GameFolder(game), picker => picker.ShowDialog(this));
            if (directory is null)
                return;
            _plan.GameFolders[game.Id] = directory;
            _plan.SourceProfiles.Remove(game.Id);
        }
        else return;
        await LoadGame();
    }
}
