using VisualControlsBinder.Games;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder.Planner;

internal sealed record CustomActionSource(string File, string? Executable)
{
    public bool Matches(CustomActionSource? other) => other is not null &&
        string.Equals(File, other.File, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Executable, other.Executable, StringComparison.OrdinalIgnoreCase);
}

internal static class CustomActionList
{
    internal static NativePlanSettings SetSource(BindingPlan plan, string scope, CustomActionSource source,
        bool replace, bool rewiredSave, bool usesRewired)
    {
        if (replace)
            plan.Edits.RemoveAll(edit => edit.Game == scope);
        if (rewiredSave)
            plan.SetRoutedProfile(scope, "", source.File);
        else if (replace)
            plan.SetRoutedProfile(scope, "", null);
        var settings = plan.NativeSettings(scope);
        return settings with
        {
            CustomActionOrigin = source,
            GameExecutable = source.Executable,
            CustomBindingFile = usesRewired ? null : replace ? source.File : settings.CustomBindingFile ?? source.File,
            LearnedBindings = replace ? null : settings.LearnedBindings,
            GameBindings = replace ? [] : settings.GameBindings
        };
    }

    internal static IEnumerable<GameAction> NewActions(IEnumerable<GameAction> existing, IEnumerable<GameAction> imported)
    {
        var seen = existing.ToHashSet(ByLabel);
        foreach (var source in imported)
        {
            var action = AsCustom(source);
            if (seen.Add(action))
                yield return action with { Id = Guid.NewGuid().ToString("N") };
        }
    }

    internal static (GameAction[] Additions, IReadOnlyDictionary<string, GameAction> Renamed) ImportRewired(
        IReadOnlyList<GameAction> existing, IReadOnlyList<GameAction> imported)
    {
        const string prefix = "Action ";
        var names = imported.Where(action => action.Name != prefix + action.Id &&
                int.TryParse(action.Id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))
            .GroupBy(action => action.Id, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var labels = existing.ToHashSet(ByLabel);
        var renamed = new Dictionary<string, GameAction>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in existing.Where(action => action is { Category: "Controls", Section: "" } &&
            action.Name.StartsWith(prefix, StringComparison.Ordinal)))
        {
            string sourceId = action.Name[prefix.Length..];
            if (!names.TryGetValue(sourceId, out var name) || used.Contains(sourceId))
                continue;
            var replacement = AsCustom(name) with { Id = action.Id, IsAxis = action.IsAxis };
            if (!labels.Add(replacement))
                continue;
            renamed.Add(action.Id, replacement);
            used.Add(sourceId);
        }
        foreach (var name in imported.Where(action => action.Rewired is not null && !used.Contains(action.Id)))
        {
            var source = AsCustom(name);
            var match = existing.FirstOrDefault(action => action.Rewired is null && ByLabel.Equals(action, source));
            if (match is not null)
                renamed.TryAdd(match.Id, match with { Rewired = name.Rewired });
        }
        return (NewActions(labels, imported.Where(action => !used.Contains(action.Id))).ToArray(), renamed);
    }

    private static GameAction AsCustom(GameAction source)
    {
        string category = string.Join(" / ", new[] { source.Category, source.Section }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct());
        return source with { Map = "Custom", Category = category.Length == 0 ? "Controls" : category, Section = "" };
    }

    internal static (GameAction[] Additions, IReadOnlyDictionary<string, GameAction> Updated) Import(
        IReadOnlyList<GameAction> existing, IReadOnlyList<GameAction> imported, bool rewired)
    {
        if (rewired)
            return ImportRewired(existing, imported);
        var linked = new Dictionary<string, GameAction>();
        var byLabel = imported.Where(action => action.ConfigNodeId is not null).Select(AsCustom).ToLookup(action => action, ByLabel);
        foreach (var action in existing.Where(action => action.ConfigNodeId is null && action.Rewired is null))
            if (byLabel[action].Take(2).ToArray() is [var source])
                linked.Add(action.Id, action with { ConfigNodeId = source.ConfigNodeId });
        return (NewActions(existing, imported).ToArray(), linked);
    }

    internal static IEqualityComparer<GameAction> ByLabel { get; } = new LabelComparer();

    private sealed class LabelComparer : IEqualityComparer<GameAction>
    {
        private static readonly StringComparer Labels = StringComparer.OrdinalIgnoreCase;
        public bool Equals(GameAction? x, GameAction? y) => x is not null && y is not null &&
            x.IsAxis == y.IsAxis && Labels.Equals(x.Category, y.Category) && Labels.Equals(x.Name, y.Name);
        public int GetHashCode(GameAction action) => HashCode.Combine(Labels.GetHashCode(action.Category), Labels.GetHashCode(action.Name), action.IsAxis);
    }
}
