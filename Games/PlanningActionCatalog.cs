using System.IO;
using System.Text.Json;

namespace VisualControlsBinder.Games;

internal static class PlanningActionCatalog
{
    private static readonly Lazy<Dictionary<string, GameAction[]>> Games = new(() => Read<Dictionary<string, GameAction[]>>("Games"));
    private static readonly Lazy<Il2Aircraft[]> Aircraft = new(() => Read<Il2Aircraft[]>("Il2Aircraft"));

    internal static IReadOnlyList<GameAction> ForGame(string id) => Games.Value.GetValueOrDefault(id) ?? [];
    internal static IReadOnlyList<Il2Aircraft> Il2AircraftList => Aircraft.Value;

    internal static GameAction[] Merge(IEnumerable<GameAction> installed, IEnumerable<GameAction> other) =>
        installed.Concat(other).DistinctBy(action => (action.Map, action.Id)).ToArray();

    internal static T Read<T>(string resource) where T : class
    {
        using var stream = typeof(PlanningActionCatalog).Assembly.GetManifestResourceStream($"Vcp.Catalogs.{resource}.json")
            ?? throw new InvalidDataException($"VCP is missing its {resource} catalog.");
        return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException($"VCP's {resource} catalog is empty.");
    }
}
