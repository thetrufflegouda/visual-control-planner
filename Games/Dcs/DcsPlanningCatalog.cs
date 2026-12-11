using System.IO;

namespace VisualControlsBinder.Games;

internal static class DcsPlanningCatalog
{
    private sealed record Snapshot(string Name, bool Partial, Command[] Commands);
    private sealed record Command(string Name, string Category, bool Axis = false);
    private static readonly Lazy<Dictionary<string, Snapshot>> Modules = new(() =>
        new Dictionary<string, Snapshot>(PlanningActionCatalog.Read<Dictionary<string, Snapshot>>("Dcs"), StringComparer.OrdinalIgnoreCase));

    internal static DcsModule[] Discover(string folder, string? selected, string? savedGamesDirectory = null)
    {
        string install = Path.GetFullPath(folder);
        string saved = savedGamesDirectory ?? DcsGame.FindSavedGamesDirectory(install);
        var modules = DcsGame.DiscoverModules(install, saved).ToDictionary(module => module.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, snapshot) in Modules.Value)
            Add(id, snapshot.Name);
        foreach (var root in new[] { Path.Combine(saved, "InputLayoutsTxt"), Path.Combine(saved, "Config", "Input") })
            if (Directory.Exists(root))
                foreach (string path in Directory.EnumerateDirectories(root, "*", new EnumerationOptions { IgnoreInaccessible = true }))
                    Add(Path.GetFileName(path), Path.GetFileName(path));
        if (!string.IsNullOrWhiteSpace(selected))
            Add(selected, selected);
        return modules.Values.OrderBy(module => module.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

        void Add(string id, string name)
        {
            if (id is "." or ".." || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return;
            string directory = Path.Combine(install, "Mods", "aircraft", id);
            modules.TryAdd(id, new DcsModule(id, name, install, saved, directory, directory, false) { HasInstalledControls = false });
        }
    }

    internal static IReadOnlyList<GameAction> Load(DcsModule module)
    {
        var saved = DcsNativeCommands.ReadPlanningActions(module);
        if (module.HasInstalledControls)
        {
            var actions = DcsGame.LoadActions(module);
            if (actions.Count > 0)
                return PlanningActionCatalog.Merge(actions, saved);
        }
        var bundled = (Modules.Value.GetValueOrDefault(module.Id)?.Commands ?? []).Select(command =>
            new GameAction(module.Id, $"{(command.Axis ? "axis" : "button")}:{command.Name}",
                command.Category, "", command.Name, command.Axis));
        return PlanningActionCatalog.Merge(saved, bundled);
    }

    internal static string? Status(DcsModule module) => module.HasInstalledControls ? null : Modules.Value.GetValueOrDefault(module.Id) switch
    {
        { Commands.Length: 0 } => "Install this module or provide a DCS Controls export",
        { Partial: true } => "Offline catalog · Partial module coverage",
        { Commands.Length: > 0 } => "Offline module catalog",
        _ => "Saved controls"
    };
}
