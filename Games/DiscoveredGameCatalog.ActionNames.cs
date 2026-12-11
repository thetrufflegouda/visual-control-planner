using System.IO;

namespace VisualControlsBinder.Games;

internal sealed record ActionNameCandidate(GameAction Action, string Path)
{
    public override string ToString() => $"{Action.Name} · {System.IO.Path.GetFileName(Path)}";
}

internal sealed record ActionNameLookup(IReadOnlyDictionary<string, GameAction> Confirmed,
    IReadOnlyDictionary<string, IReadOnlyList<ActionNameCandidate>> Suggestions);

public static partial class DiscoveredGameCatalog
{
    internal static BindingFileImport ResolveActionNames(BindingFileImport binding, string sourcePath, string? executable)
    {
        if (!binding.NeedsActionNames && !binding.IsRewired)
            return binding;

        var requested = binding.Tables.FirstOrDefault()?.Rows.Select(row => row["Action ID"]).ToHashSet(StringComparer.Ordinal) ??
            new HashSet<string>(StringComparer.Ordinal);
        var confirmed = new Dictionary<string, GameAction>(StringComparer.Ordinal);
        var suggestions = new Dictionary<string, IReadOnlyList<ActionNameCandidate>>(StringComparer.Ordinal);
        var candidates = new List<(ActionNameCandidate Candidate, int Confidence)>();
        AddCandidates(binding.Actions, sourcePath, 3);
        string[] gameFolders = [];
        string? install = null;
        string? executableName = null;
        UnityActionCatalog.Catalog? matchingCatalog = null;
        int matchedIds = 0;
        if (binding.IsRewired)
            executable = RewiredExecutableForSave(sourcePath, executable);
        if (executable is not null && Path.IsPathFullyQualified(executable) && File.Exists(executable))
        {
            executableName = Path.GetFileNameWithoutExtension(executable);
            (install, gameFolders) = GameSearchFolders(executable);
        }

        if (install is not null)
        {
            foreach (var catalog in UnityActionCatalog.FindRewired(install, executableName))
            {
                if (binding.IsRewired)
                {
                    int matches = catalog.Actions.Select(action => action.Id).Distinct(StringComparer.Ordinal).Count(requested.Contains);
                    if (matches > matchedIds)
                    {
                        matchedIds = matches;
                        matchingCatalog = catalog;
                    }
                }
                if (binding.IsRewired && requested.IsSubsetOf(catalog.Actions.Select(action => action.Id)))
                {
                    var names = catalog.Actions.Where(action => requested.Contains(action.Id)).GroupBy(action => action.Id, StringComparer.Ordinal)
                        .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
                    if (names.Count == requested.Count)
                        return binding with
                        {
                            Actions = RewiredBindingSlots.Expand(catalog, binding.RewiredBindings).ToArray(),
                            NeedsActionNames = false,
                            ActionNames = new(names, suggestions),
                            ResolvedGameExecutable = executable
                        };
                }
                AddCandidates(catalog.Actions, catalog.Path, 2);
                if (binding.IsRewired && requested.IsSubsetOf(candidates.Select(candidate => candidate.Candidate.Action.Id)))
                    break;
            }
        }

        if (!binding.IsRewired || !requested.IsSubsetOf(candidates.Select(candidate => candidate.Candidate.Action.Id)))
        {
            string sourceFolder = Path.GetDirectoryName(sourcePath)!;
            var nearby = FindBindingFiles([sourceFolder], includeCatalogs: true, maxDepth: 0);
            var installed = FindBindingFiles(gameFolders, includeCatalogs: true)
                .Select(file => (file.Path, file.Rank, file.Depth, Scoped: true));
            long bytesRead = 0;
            foreach (var file in installed.Concat(nearby.Select(file => (file.Path, file.Rank, file.Depth, Scoped: false)))
                .Where(file => !file.Path.Equals(sourcePath, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.Rank).ThenByDescending(file => file.Scoped).ThenBy(file => file.Depth)
                .DistinctBy(file => file.Path, StringComparer.OrdinalIgnoreCase).Take(128))
            {
                try
                {
                    long length = new FileInfo(file.Path).Length;
                    if (length == 0 || length > MaxBytes || bytesRead + length > 128L * 1024 * 1024)
                        continue;
                    bytesRead += length;
                    var parsed = BindingFileImport.Read(file.Path);
                    AddCandidates(NamedActions(parsed), file.Path, file.Scoped ? 1 : 0);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // An unreadable file does not prevent looking at the other sources.
                }
            }
        }

        foreach (var group in candidates.GroupBy(candidate => candidate.Candidate.Action.Id, StringComparer.Ordinal))
        {
            int priority = group.Max(candidate => candidate.Confidence);
            var highest = group.Where(candidate => candidate.Confidence == priority).Select(candidate => candidate.Candidate)
                .DistinctBy(candidate => candidate.Action.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            if (priority > 0 && highest.Length == 1)
                confirmed[group.Key] = highest[0].Action;
            else
                suggestions[group.Key] = highest;
        }
        return binding with
        {
            Actions = matchingCatalog is null ? binding.Actions : RewiredBindingSlots.Expand(matchingCatalog, binding.RewiredBindings).ToArray(),
            ActionNames = new(confirmed, suggestions),
            ResolvedGameExecutable = binding.IsRewired ? executable : null
        };

        void AddCandidates(IEnumerable<GameAction> actions, string path, int confidence)
        {
            candidates.AddRange(actions.Where(action => requested.Contains(action.Id) && action.Id != action.Name)
                .Select(action => (new ActionNameCandidate(action, path), confidence)));
        }
    }

    internal static IEnumerable<GameAction> NamedActions(BindingFileImport parsed) =>
        parsed.Actions.Where(action => action.Id != action.Name)
            .Concat(parsed.Tables.SelectMany(table => table.ReadNamedActions()));

}
