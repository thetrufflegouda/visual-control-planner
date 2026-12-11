using System.IO;
using System.Text.RegularExpressions;

namespace VisualControlsBinder.Games;

internal static partial class ProjectInputActions
{
    public static IReadOnlyList<GameAction> Read(string path, string text)
    {
        string file = Path.GetFileName(path);
        if (file.Equals("project.godot", StringComparison.OrdinalIgnoreCase))
            return ReadGodot(text);
        if (Path.GetExtension(file).Equals(".ini", StringComparison.OrdinalIgnoreCase))
            return ReadUnreal(text);
        return [];
    }

    private static IReadOnlyList<GameAction> ReadUnreal(string text)
    {
        var actions = new HashSet<GameAction>();
        foreach (string line in SectionLines(text, "[/Script/Engine.InputSettings]"))
        {
            var mapping = UnrealMapping().Match(line);
            if (!mapping.Success)
                continue;
            bool axis = mapping.Groups["kind"].Value.Equals("Axis", StringComparison.OrdinalIgnoreCase);
            var name = UnrealName().Match(mapping.Groups["fields"].Value);
            if (!name.Success || name.Groups["kind"].Value.Equals("Axis", StringComparison.OrdinalIgnoreCase) != axis)
                continue;
            string id = name.Groups["id"].Value;
            actions.Add(new GameAction("Unreal", id, "Controls", "", FriendlyName(id), axis));
        }
        return actions.ToArray();
    }

    private static IReadOnlyList<GameAction> ReadGodot(string text)
    {
        var actions = new List<GameAction>();
        string? id = null;
        bool axis = false;
        foreach (string line in SectionLines(text, "[input]"))
        {
            var action = GodotAction().Match(line);
            if (action.Success)
            {
                if (id is not null)
                    actions.Add(new GameAction("Godot", id, "Controls", "", FriendlyName(id), axis));
                id = action.Groups["id"].Value;
                axis = false;
            }
            else if (id is not null && line.Contains("Object(InputEventJoypadMotion", StringComparison.Ordinal))
                axis = true;
        }
        if (id is not null)
            actions.Add(new GameAction("Godot", id, "Controls", "", FriendlyName(id), axis));
        return actions.Distinct().ToArray();
    }

    private static IEnumerable<string> SectionLines(string text, string section)
    {
        bool inside = false;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } raw)
        {
            string line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
                inside = line.Equals(section, StringComparison.OrdinalIgnoreCase);
            else if (inside && line.Length is > 0 and <= 4096 && !line.StartsWith(';') && !line.StartsWith('#'))
                yield return line;
        }
    }

    internal static string FriendlyName(string id) => WordBoundary().Replace(id.Replace('_', ' '), " ").Trim();

    [GeneratedRegex(@"(?i)^[+.]?(?<kind>Action|Axis)Mappings\s*=\s*\((?<fields>.*)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex UnrealMapping();

    [GeneratedRegex(@"(?i)(?:^|,)\s*(?<kind>Action|Axis)Name\s*=\s*""?(?<id>[\p{L}\p{N}_./ -]{1,128}?)""?\s*(?=,|$)", RegexOptions.CultureInvariant)]
    private static partial Regex UnrealName();

    [GeneratedRegex(@"^""?(?<id>[\p{L}\p{N}._/ -]{1,128}?)""?\s*=\s*\{", RegexOptions.CultureInvariant)]
    private static partial Regex GodotAction();

    [GeneratedRegex(@"(?<=[a-z])(?=[A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex WordBoundary();
}
