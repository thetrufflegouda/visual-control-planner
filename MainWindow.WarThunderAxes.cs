using System.IO;
using System.Windows;
using VisualControlsBinder.Games;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private static string? WarThunderAxisId(GameAction action)
    {
        if (action.Map == "axes" && action.IsAxis)
            return action.Id;
        return action.Map == WarThunderAxisButtons.Map && WarThunderAxisButtons.TryParse(action.Id, out string axisId, out _)
            ? axisId : null;
    }

    private WarThunderAxisEdit[] WarThunderAxisEdits(GameTarget game, bool viaVJoy) => game.Kind == GameKind.WarThunder
        ? _plan.WarThunderAxes?.Where(edit => edit.ViaVJoy == viaVJoy).ToArray() ?? [] : [];

    private IEnumerable<string> WarThunderKnownAxisIds() => _actions.Where(action => action.Map == "axes" && action.IsAxis)
        .Select(action => action.Id);

    private void ApplyWarThunderAxisEdits(GameTarget game, WarThunderProfile profile, bool viaVJoy)
    {
        foreach (var edit in WarThunderAxisEdits(game, viaVJoy))
            profile.ApplyAxisSettings(edit.AxisId, edit.ApplyTo(profile.ReadAxisSettings(edit.AxisId)));
    }

    private void EditWarThunderAxisSettings(object sender, RoutedEventArgs e)
    {
        if (_startingNative || _exportInProgress || SelectedGame is not { Kind: GameKind.WarThunder } game ||
            ActionPicker.SelectedItem is not ActionRow { Action: var action } || WarThunderAxisId(action) is not { } axisId)
            return;

        bool viaVJoy = UsesVirtualRoutes(game);
        var path = viaVJoy ? RoutedGameProfilePath(game) : FlightProfilePath(game);
        try
        {
            bool hasProfile = File.Exists(path);
            var saved = hasProfile ? WarThunderProfile.Load(path!).ReadAxisSettings(axisId) : new WarThunderAxisSettings();
            var existing = WarThunderAxisEdits(game, viaVJoy).SingleOrDefault(edit => edit.AxisId == axisId);
            var current = existing?.ApplyTo(saved) ?? saved;
            string name = _actions.FirstOrDefault(candidate => candidate.Map == "axes" && candidate.Id == axisId)?.Name ?? action.Name;
            var edited = WarThunderAxisSettingsWindow.Edit(this, name, current);
            if (edited is null || edited == current)
                return;

            var fields = (existing?.Fields ?? WarThunderAxisFields.None) | WarThunderAxisEdit.Changes(current, edited);
            var staged = _plan.WarThunderAxes ??= [];
            staged.RemoveAll(edit => edit.ViaVJoy == viaVJoy && edit.AxisId == axisId);
            staged.Add(new WarThunderAxisEdit(axisId, viaVJoy, edited, fields));
            if (_liveScope == ScopeOf(game))
                _nativePlanDirty = true;
            Notify(hasProfile ? "Axis settings saved to the plan. Use Apply to game to update War Thunder."
                : "Axis settings saved to the plan. Choose a War Thunder controls file when ready to write.");
        }
        catch (Exception error) { Notify(error.Message); }
    }
}
