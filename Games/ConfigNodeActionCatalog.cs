using System.Globalization;

namespace VisualControlsBinder.Games;

internal static class ConfigNodeActionCatalog
{
    public static IReadOnlyList<GameAction> Read(string text)
        => ReadSettings(text).Controls.Values.Select(control => control.Action).ToArray();

    internal static Settings ReadSettings(string text)
    {
        var controls = new Dictionary<string, Control>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        string[] devices = [];
        var blocks = new Stack<Block>();
        string? pendingName = null;
        for (int position = 0; position < text.Length;)
        {
            int start = position;
            int end = text.IndexOf('\n', start);
            if (end < 0)
                end = text.Length;
            position = end + 1;
            string raw = text[start..end];
            int comment = raw.IndexOf("//", StringComparison.Ordinal);
            string content = comment < 0 ? raw : raw[..comment];
            string line = content.Trim();
            if (line.Length == 0)
                continue;
            int equals = line.IndexOf('=');
            if (equals > 0)
            {
                if (blocks.TryPeek(out var block))
                {
                    string key = line[..equals].TrimEnd();
                    string untrimmed = line[(equals + 1)..];
                    string value = untrimmed.TrimStart();
                    int offset = start + (content.Length - content.TrimStart().Length) + equals + 1 + untrimmed.Length - value.Length;
                    if (!block.Fields.TryAdd(key, new(value, offset)))
                        block.Ambiguous = true;
                }
            }
            else if (line.EndsWith('{'))
            {
                string? name = line.Length == 1 ? pendingName : line[..^1].TrimEnd();
                if (name is null || !IsIdentifier(name) || blocks.Count == 64)
                    return Settings.Empty;
                blocks.Push(new(name));
            }
            else if (line == "}")
            {
                if (!blocks.TryPop(out var block))
                    return Settings.Empty;
                if (blocks.Count == 1 && IsAxisSlot(block))
                {
                    if (!blocks.Peek().AxisSlots.TryAdd(block.Name, new(block.Fields["name"], block.Fields["axis"])))
                        blocks.Peek().Ambiguous = true;
                }
                if (blocks.Count == 0 && ReadControl(block) is { } control && !controls.TryAdd(control.Action.Id, control))
                    duplicates.Add(control.Action.Id);
                if (blocks.Count == 0 && block is { Name: "INPUT_DEVICES", Ambiguous: false })
                    devices = block.Fields.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                        .Select(pair => $"{pair.Key} = {pair.Value.Value}").ToArray();
            }
            else
            {
                pendingName = line;
                continue;
            }
            pendingName = null;
        }
        foreach (string id in duplicates)
            controls.Remove(id);
        return blocks.Count == 0 ? new(controls, devices) : Settings.Empty;
    }

    private static Control? ReadControl(Block block)
    {
        bool axis = block.AxisSlots.ContainsKey("PRIMARY") && block.AxisSlots.ContainsKey("SECONDARY");
        var fields = block.Fields;
        if (block.Ambiguous || !axis && !(fields.ContainsKey("primary") && fields.ContainsKey("secondary") &&
            IntegerField(fields, "modeMask") && IntegerField(fields, "modeMaskSec")))
            return null;

        string id = block.Name;
        string label = axis && id.StartsWith("AXIS_", StringComparison.OrdinalIgnoreCase) ? id[5..] : id;
        if (label == label.ToUpperInvariant())
            label = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(label.Replace('_', ' ').ToLowerInvariant());
        string name = ProjectInputActions.FriendlyName(label);
        var action = new GameAction("Controls", id, "Controls", axis ? "Axes" : "Buttons", axis ? $"{name} Axis" : name, axis)
            { ConfigNodeId = id };
        return axis ? new(action, block.AxisSlots["PRIMARY"], block.AxisSlots["SECONDARY"]) :
            new(action, new(fields["primary"]), new(fields["secondary"]));
    }

    private static bool IsAxisSlot(Block block) => !block.Ambiguous && block.Fields.ContainsKey("name") && IntegerField(block.Fields, "axis") &&
        bool.TryParse(block.Fields.GetValueOrDefault("inv")?.Value, out _) && block.Fields.ContainsKey("sensitivity") &&
        block.Fields.ContainsKey("deadzone");

    private static bool IntegerField(Dictionary<string, Field> fields, string key) =>
        int.TryParse(fields.GetValueOrDefault(key)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    private static bool IsIdentifier(string name) => name.Length is > 0 and <= 128 &&
        name.All(character => char.IsLetterOrDigit(character) || character is '_' or '-' or '.');

    private sealed class Block(string name)
    {
        public string Name { get; } = name;
        public Dictionary<string, Field> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Slot> AxisSlots { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Ambiguous { get; set; }
    }

    internal sealed record Field(string Value, int Offset);
    internal sealed record Slot(Field Input, Field? Axis = null)
    {
        public bool Matches(Slot other) => Input.Value == other.Input.Value && Axis?.Value == other.Axis?.Value;
    }
    internal sealed record Control(GameAction Action, Slot Primary, Slot Secondary);
    internal sealed record Settings(IReadOnlyDictionary<string, Control> Controls, string[] Devices)
    {
        public static Settings Empty { get; } = new(new Dictionary<string, Control>(), []);
    }
}
