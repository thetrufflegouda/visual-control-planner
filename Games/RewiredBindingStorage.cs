using System.Text.Json;

namespace VisualControlsBinder.Games;

internal static class RewiredBindingStorage
{
    public static string[]? FindMapping(JsonElement root)
    {
        int scanned = 0;
        var paths = Search(root, []).Take(2).ToArray();
        return paths.Length == 1 ? paths[0] : null;

        IEnumerable<string[]> Search(JsonElement node, string[] path)
        {
            if (node.ValueKind != JsonValueKind.Object || path.Length > 8 || ++scanned > 4000)
                yield break;
            if (node.EnumerateObject().Any(property => IsControllerMap(property.Name) && property.Value.ValueKind == JsonValueKind.String))
            {
                yield return path;
                yield break;
            }
            foreach (var property in node.EnumerateObject().Where(property => property.Value.ValueKind == JsonValueKind.Object))
                foreach (var match in Search(property.Value, [.. path, property.Name]))
                    yield return match;
        }
    }

    public static bool IsControllerMap(string key) => key.Contains("|dataType=ControllerMap|", StringComparison.Ordinal) &&
        key.Contains("|controllerMapType=", StringComparison.Ordinal) && key.IndexOf("|playerName=", StringComparison.Ordinal) > 0;

    public static string? Setting(string key, string name)
    {
        string prefix = name + "=";
        return key.Split('|').Skip(1).FirstOrDefault(part => part.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
    }
}
