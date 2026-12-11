using System.Text.Json;

namespace VisualControlsBinder.Games;

internal static class UnityInputOverrides
{
    public static IReadOnlyList<GameAction> Read(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.String && root.GetString() is { } serialized && serialized.AsSpan().TrimStart().StartsWith("{"))
        {
            using var nested = JsonDocument.Parse(serialized);
            return ReadObject(nested.RootElement);
        }
        return ReadObject(root);
    }

    private static IReadOnlyList<GameAction> ReadObject(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("bindings", out var rows) ||
            rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() is <= 0 or > 20_000)
            return [];
        var actions = new Dictionary<string, GameAction>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            string? id = String(row, "action");
            string? path = String(row, "path");
            if (id is not { Length: > 2 and <= 256 } || id.Any(char.IsControl) || path is null || !Guid.TryParse(String(row, "id"), out _))
                continue;
            int slash = id.IndexOf('/');
            if (slash <= 0 || slash == id.Length - 1)
                continue;
            string map = ProjectInputActions.FriendlyName(id[..slash]);
            string name = ProjectInputActions.FriendlyName(id[(slash + 1)..]);
            string control = path[(path.LastIndexOf('/') + 1)..];
            bool axis = control is "x" or "y" or "z" or "twist" or "throttle" or "slider" or "rz" or "rx" or "ry";
            if (!actions.TryGetValue(id, out var current) || axis && !current.IsAxis)
                actions[id] = new(map, id, map, "", name, axis);
        }
        return actions.Values.ToArray();
    }

    private static string? String(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
