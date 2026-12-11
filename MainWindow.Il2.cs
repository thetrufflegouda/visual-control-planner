using System.IO;
using VisualControlsBinder.Games;
using VisualControlsBinder.Hardware;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private Il2Aircraft _il2Aircraft = Il2Aircraft.Global;

    private async Task<IReadOnlyList<GameAction>> LoadIl2Actions(GameTarget game, string folder, int request)
    {
        var aircraft = await Task.Run(() => Il2AircraftCatalog.Load(folder)
            .Concat(PlanningActionCatalog.Il2AircraftList.Select(plane => plane with { Available = false }))
            .DistinctBy(plane => plane.Id).ToArray());
        if (request != _catalogRequest)
            return [];
        _settingAircraft = true;
        try
        {
            var selected = _plan.Aircraft.GetValueOrDefault(game.Id, "");
            _il2Aircraft = aircraft.FirstOrDefault(plane => plane.Id == selected)
                ?? new Il2Aircraft(selected, selected, Available: false);
            AircraftPicker.ItemsSource = aircraft.Contains(_il2Aircraft) ? aircraft : [.. aircraft, _il2Aircraft];
            AircraftPicker.SelectedItem = _il2Aircraft;
        }
        finally { _settingAircraft = false; }
        var source = FlightProfilePath(game);
        return await Task.Run(() => Il2Game.LoadActions(folder, source));
    }

    private string? Il2SourcePath(GameTarget game, string folder)
    {
        var selected = _plan.Aircraft.GetValueOrDefault(game.Id, "");
        if (selected.Length == 0)
            return Il2Game.FindProfile(folder);
        if (!_il2Aircraft.Available || _il2Aircraft.Id != selected)
            return null;
        return _il2Aircraft.ProfileId is null ? Il2Game.FindProfile(folder) : _il2Aircraft.ProfilePath;
    }

    private string? Il2AircraftStatus(GameTarget game)
    {
        if (game.Kind != GameKind.Il2 || _il2Aircraft.IsGlobal)
            return null;
        if (_plan.SourceProfiles.ContainsKey(ScopeOf(game)))
            return "Selected file for planning";
        if (!_il2Aircraft.Available)
            return "Offline aircraft catalog";
        if (_il2Aircraft.ProfileId is not { } profile)
            return "Inherits Global bindings";
        return _il2Aircraft.ProfilePath is null ? $"{profile} · key mapping file unavailable" : profile;
    }

    private string? Il2NativeRestriction(GameTarget game)
    {
        if (game.Kind != GameKind.Il2 || _plan.Aircraft.GetValueOrDefault(game.Id) is not { Length: > 0 })
            return null;
        if (_il2Aircraft.Available && _il2Aircraft.ProfilePath is { } assigned &&
            string.Equals(FlightProfilePath(game), assigned, StringComparison.OrdinalIgnoreCase))
            return null;
        return "Create or select a custom key mapping profile for this aircraft in IL-2, then use that assigned profile.";
    }

    private int? FindIl2Slot(Il2JoystickSlots slots, HardwareDefinition device)
    {
        var connected = ConnectedDevice(device);
        return slots.FindSlot(connected?.Id ?? FindCustom(device)?.DeviceId, connected?.Name ?? KnownJoystickName(device));
    }

    private string? ExportIl2(GameTarget game, IReadOnlyList<BindingEdit> edits)
    {
        var plane = _il2Aircraft;
        var inputs = edits.Select(edit =>
        {
            var layout = GetLayout(edit.Address.Device);
            var signal = edit.RemoveInput is { } token
                ? InputSignal.Parse(token) ?? throw new InvalidDataException("The IL-2 binding to remove has an invalid input.")
                : RequireInput(layout, edit.Address).Signal;
            var device = ConnectedDevice(layout) ?? throw new InvalidOperationException($"Connect {layout.Name} first.");
            return new ProfileControllerInput(device, signal, edit);
        }).ToArray();
        var export = PrepareIl2DeviceProfile(game, inputs, GameFolder(game));
        if (export.Writes.Count == 0)
            return "The selected IL-2 binding files already match the plan.";
        RequireLivePlanDevices(edits, game);
        NativeBindingWrites.Commit(export.Writes, export.EnsureClosed, createBackups: !plane.IsGlobal);
        if (plane.IsGlobal)
            return "Updated the active IL-2 flight controls.";
        var shared = AircraftPicker.Items.OfType<Il2Aircraft>().Where(other => other.Id != plane.Id &&
            string.Equals(other.ProfilePath, plane.ProfilePath, StringComparison.OrdinalIgnoreCase)).Select(other => other.Name).ToArray();
        var message = $"Updated {plane.Name}’s assigned mapping profile.";
        return shared.Length == 0 ? message : $"{message} This profile is also used by {string.Join(", ", shared)}.";
    }

    private static void RequireIl2GlobalDestination(string folder, string path)
    {
        var custom = Path.GetFullPath(Path.Combine(folder, "data", "input", "custom"));
        var relative = Path.GetRelativePath(custom, Path.GetFullPath(path));
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("Use Global bindings or choose a file outside IL-2's custom profile folder.");
    }
}
