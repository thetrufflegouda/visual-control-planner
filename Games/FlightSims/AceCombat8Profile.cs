using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using VisualControlsBinder.Inputs;

namespace VisualControlsBinder.Games;

// FlightStick.ini has one section per DirectInput device the game has seen, plus sections for the
// game's built-in device templates. Each section has a DeviceID line, (PID << 16) | VID, and one
// DeviceInputItemMap_<Action> key per action. A value is a quoted JSON object whose inputSettings
// array has one slot per binding; a template fixes its own slot count for each action.
internal sealed partial class AceCombat8Profile
{
    public const string FileName = "FlightStick.ini";
    public const string Map = "FlightStick";
    private const string KeyPrefix = "DeviceInputItemMap_";

    // Actions a player plans for. Gamepad menu slots, the online lobby avatar and raw pad slots stay in the file untouched.
    internal static readonly IReadOnlySet<string> PlannedActions = new HashSet<string>(StringComparer.Ordinal)
    {
        "Pitch", "Roll", "Yaw", "Throttle", "CameraPitch", "CameraYaw", "AccelDecel", "AutoPilot", "Gear", "Gun", "Missile",
        "Weapon", "Flare", "Target", "Radar", "View", "HatUp", "HatDown", "HatLeft", "HatRight", "Pause"
    };
    private static readonly IReadOnlySet<string> AxisActions = new HashSet<string>(StringComparer.Ordinal)
    {
        "Pitch", "Roll", "Yaw", "Throttle", "CameraPitch", "CameraYaw"
    };
    private static readonly string[] AxisTypes = ["X", "Y", "Z", "Rx", "Ry", "Rz"];
    private static readonly string[] PovTypes = ["POV_U", "POV_R", "POV_D", "POV_L"];
    private static readonly string[] HatDirections = ["up", "right", "down", "left"];

    // A built-in template applies only to its maker's devices. The prefix names the maker.
    private static readonly Dictionary<string, int[]> TemplateVendors = new(StringComparer.Ordinal)
    {
        ["TM"] = [0x044F],                  // Thrustmaster
        ["HR"] = [0x0F0D],                  // HORI
        ["LT"] = [0x046D, 0x06A3, 0x0738]   // Logitech, Saitek, Mad Catz
    };

    private static readonly JsonSerializerOptions WriteOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly byte[] _original;
    private readonly byte[] _preamble;
    private readonly Encoding _encoding;
    private readonly List<IniLine> _lines;

    private AceCombat8Profile(string path, byte[] bytes)
    {
        Path = path;
        _original = bytes;
        (_encoding, _preamble) = ReadEncoding(bytes);
        _lines = ReadLines(_encoding.GetString(bytes, _preamble.Length, bytes.Length - _preamble.Length));
        Sections = ReadSections();
        if (!Sections.Any(section => section.DeviceId is not null && ActionLine(section, "Pitch") is not null))
            throw new InvalidDataException("Choose ACE COMBAT 8's FlightStick.ini. Start the game once with your controllers connected to create it.");
    }

    public string Path { get; }

    public IReadOnlyList<Section> Sections { get; }

    public static AceCombat8Profile Load(string path)
    {
        string file = System.IO.Path.GetFullPath(path);
        using var stream = File.OpenRead(file);
        if (stream.Length > 8 * 1024 * 1024)
            throw new InvalidDataException("The ACE COMBAT 8 flight stick file exceeds 8 MB.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return new AceCombat8Profile(file, bytes);
    }

    internal static uint DeviceId(JoystickDevice device)
    {
        Span<byte> bytes = stackalloc byte[16];
        device.Product.TryWriteBytes(bytes);
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    // The section the game applies to this controller: its maker's built-in template if the game has one,
    // otherwise the section the game created for the device itself. A template carrying another maker's
    // device ID is ignored by the game, so it never counts.
    public Section? FindSection(JoystickDevice device) => FindSection(DeviceId(device), device.Name);

    internal Section? FindSection(uint deviceId, string name)
    {
        var matching = Sections.Where(section => section.DeviceId == deviceId).ToArray();
        int vendor = (int)(deviceId & 0xFFFF);
        var templates = matching.Where(section => TemplatePrefix(section.Name) is { } prefix &&
            TemplateVendors.TryGetValue(prefix, out var vendors) && vendors.Contains(vendor)).ToArray();
        if (templates.Length != 0)
            return templates.Length == 1 ? templates[0] : null;
        var own = matching.Where(section => TemplatePrefix(section.Name) is null).ToArray();
        if (own.Length <= 1)
            return own.FirstOrDefault();
        var named = own.Where(section => section.Name.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        return named.Length == 1 ? named[0] : null;
    }

    public IReadOnlyList<GameBinding> Bindings(Section section)
    {
        var bindings = new List<GameBinding>();
        for (int index = section.FirstLine; index < section.EndLine; index++)
        {
            if (ParseKey(_lines[index].Text) is not { } entry || !PlannedActions.Contains(entry.Action))
                continue;
            foreach (var slot in Slots(entry.Value))
                if (DecodeInput(slot) is { } signal && (signal.Kind == "axis") == AxisActions.Contains(entry.Action))
                    bindings.Add(new GameBinding(Map, entry.Action, signal.Token));
        }
        return bindings.Distinct().ToArray();
    }

    public IReadOnlyList<GameBinding> Bindings(JoystickDevice device) =>
        FindSection(device) is { } section ? Bindings(section) : [];

    // Binds or unbinds one input. A free slot is used first. A section with no free slot replaces its last
    // slot, because the game fixes the slot count. Returns whether the file changed.
    public bool Apply(Section section, GameAction action, InputSignal signal, bool remove)
    {
        if (!PlannedActions.Contains(action.Id) || !action.Map.Equals(Map, StringComparison.Ordinal))
            throw new InvalidDataException($"{action.Name}: unrecognized ACE COMBAT 8 action.");
        if (AxisActions.Contains(action.Id) != (signal.Kind == "axis"))
            throw new InvalidOperationException($"{action.Name}: choose a compatible controller input.");
        var (type, buttonIndex) = EncodeInput(signal) ??
            throw new InvalidOperationException($"{signal} cannot be represented in ACE COMBAT 8.");
        int line = ActionLine(section, action.Id) ??
            throw new InvalidDataException($"[{section.Name}] in FlightStick.ini has no {action.Id} entry. Start ACE COMBAT 8 once to complete the file.");
        var (root, slots) = ReadValue(ParseKey(_lines[line].Text)!.Value.Value);
        bool Same(JsonObject slot) => (string?)slot["inputType"] == type && SlotIndex(slot) == buttonIndex;

        if (remove)
        {
            var bound = slots.OfType<JsonObject>().Where(Same).ToArray();
            foreach (var slot in bound)
                Reset(slot, keepOption: true);
            return bound.Length != 0 && WriteValue(line, action.Id, root);
        }
        if (slots.OfType<JsonObject>().Any(Same))
            return false;

        var target = slots.OfType<JsonObject>().FirstOrDefault(slot => (string?)slot["inputType"] == "None");
        string? option = (string?)target?["axisInputOption"];
        if (target is null && slots.Count == 0)
        {
            target = new JsonObject();
            slots.Add(target);
            Reset(target, keepOption: false);
        }
        else if (target is null)
        {
            target = (JsonObject)slots[^1]!;
            bool wasAxis = AxisTypes.Contains((string?)target["inputType"]) || (string?)target["inputType"] == "Slider";
            option = wasAxis ? (string?)target["axisInputOption"] : null;
            Reset(target, keepOption: false);
        }
        target["inputType"] = type;
        target["buttonIndex"] = buttonIndex;
        target["axisInputOption"] = signal.Kind == "axis"
            ? option is { Length: > 0 } and not "Standard" ? option : DefaultAxisOption(action.Id)
            : "Standard";
        target["enableButtonIndex"] = 0;
        target["disableButtonIndex"] = 0;
        return WriteValue(line, action.Id, root);
    }

    // A section with a None throttle slot holds the game's throttle at 50 %, so every section VCP
    // writes without a throttle binding gets an empty throttle entry instead.
    public bool ClearUnusedThrottle(Section section)
    {
        if (ActionLine(section, "Throttle") is not { } line)
            return false;
        var (root, slots) = ReadValue(ParseKey(_lines[line].Text)!.Value.Value);
        if (slots.Count == 0 || slots.OfType<JsonObject>().Any(slot => (string?)slot["inputType"] != "None"))
            return false;
        slots.Clear();
        return WriteValue(line, "Throttle", root);
    }

    public NativeBindingWrite ToWrite()
    {
        string text = string.Concat(_lines.Select(line => line.Text + line.End));
        return new NativeBindingWrite(Path, _original, [.. _preamble, .. _encoding.GetBytes(text)]);
    }

    // Pitch reads inverted from a DirectInput stick and a throttle lever reads high at idle, so new
    // bindings of those two start reversed. An option already in the file always wins.
    private static string DefaultAxisOption(string action) => action switch
    {
        "Pitch" => "Reverse",
        "Throttle" => "ReverseConvert",
        _ => "Standard"
    };

    internal static (string Type, int ButtonIndex)? EncodeInput(InputSignal signal) => signal.Kind switch
    {
        "axis" when signal.Index is >= 1 and <= 6 => (AxisTypes[signal.Index - 1], 0),
        "axis" when signal.Index is 7 or 8 => ("Slider", signal.Index - 6),
        "button" when signal.Index is >= 1 and <= 128 => ("Button", signal.Index),
        "hat" when signal.Index is >= 1 and <= 4 && Array.IndexOf(HatDirections, signal.Direction) is >= 0 and var direction =>
            (PovTypes[direction], signal.Index - 1),
        _ => null
    };

    internal static InputSignal? DecodeInput(JsonObject slot)
    {
        string? type = (string?)slot["inputType"];
        int index = SlotIndex(slot);
        if (type is null)
            return null;
        if (Array.IndexOf(AxisTypes, type) is >= 0 and var axis)
            return InputSignal.Axis(axis + 1);
        if (type == "Slider")
            return index is 0 or 1 ? InputSignal.Axis(7) : index == 2 ? InputSignal.Axis(8) : null;
        if (type == "Button")
            return index is >= 1 and <= 128 ? InputSignal.Button(index) : null;
        if (Array.IndexOf(PovTypes, type) is >= 0 and var pov)
            return index is >= 0 and <= 3 ? InputSignal.Hat(index + 1, HatDirections[pov]) : null;
        return null;
    }

    private static int SlotIndex(JsonObject slot) =>
        slot["buttonIndex"] is JsonValue value && value.TryGetValue(out int index) ? index : -1;

    private static void Reset(JsonObject slot, bool keepOption)
    {
        string option = keepOption ? (string?)slot["axisInputOption"] ?? "Standard" : "Standard";
        slot["inputType"] = "None";
        slot["buttonIndex"] = 0;
        slot["axisInputOption"] = option;
        slot["enableButtonIndex"] = 0;
        slot["disableButtonIndex"] = 0;
    }

    private static JsonObject[] Slots(string value)
    {
        try { return ReadValue(value).Slots.OfType<JsonObject>().ToArray(); }
        catch (InvalidDataException) { return []; }
    }

    private static (JsonObject Root, JsonArray Slots) ReadValue(string value)
    {
        try
        {
            if (JsonNode.Parse(Unquote(value)) is JsonObject root && root["inputSettings"] is JsonArray slots)
                return (root, slots);
        }
        catch (JsonException) { }
        throw new InvalidDataException("FlightStick.ini contains a binding ACE COMBAT 8 did not write. Restore the file from a backup or delete it and start the game.");
    }

    private bool WriteValue(int line, string action, JsonObject root)
    {
        string json = root.ToJsonString(WriteOptions);
        string text = $"{KeyPrefix}{action}=\"{json.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
        if (_lines[line].Text == text)
            return false;
        _lines[line] = _lines[line] with { Text = text };
        return true;
    }

    private static string Unquote(string value)
    {
        value = value.Trim();
        if (value.Length < 2 || value[0] != '"' || value[^1] != '"')
            return value;
        var text = new StringBuilder(value.Length);
        for (int index = 1; index < value.Length - 1; index++)
        {
            if (value[index] == '\\' && index + 1 < value.Length - 1)
                index++;
            text.Append(value[index]);
        }
        return text.ToString();
    }

    private int? ActionLine(Section section, string action)
    {
        for (int index = section.FirstLine; index < section.EndLine; index++)
            if (ParseKey(_lines[index].Text) is { } entry && entry.Action == action)
                return index;
        return null;
    }

    private static (string Action, string Value)? ParseKey(string line)
    {
        if (!line.StartsWith(KeyPrefix, StringComparison.Ordinal))
            return null;
        int equals = line.IndexOf('=');
        return equals > KeyPrefix.Length ? (line[KeyPrefix.Length..equals], line[(equals + 1)..]) : null;
    }

    private IReadOnlyList<Section> ReadSections()
    {
        var sections = new List<Section>();
        for (int index = 0; index < _lines.Count; index++)
        {
            var match = SectionPattern().Match(_lines[index].Text);
            if (!match.Success)
                continue;
            int end = index + 1;
            while (end < _lines.Count && !SectionPattern().IsMatch(_lines[end].Text))
                end++;
            uint? id = null;
            for (int line = index + 1; line < end; line++)
                if (DeviceIdPattern().Match(_lines[line].Text) is { Success: true } device &&
                    uint.TryParse(device.Groups["id"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint parsed))
                    id = parsed;
            sections.Add(new Section(match.Groups["name"].Value, id, index + 1, end));
        }
        return sections;
    }

    internal static string? TemplatePrefix(string section) =>
        TemplatePattern().Match(section) is { Success: true } match ? match.Groups["prefix"].Value : null;

    private static (Encoding Encoding, byte[] Preamble) ReadEncoding(byte[] bytes)
    {
        foreach (Encoding encoding in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode })
            if (encoding.GetPreamble() is { Length: > 0 } bom && bytes.AsSpan().StartsWith(bom))
                return (encoding, bom);
        try
        {
            Utf8.GetCharCount(bytes);
            return (Utf8, []);
        }
        catch (DecoderFallbackException) { return (Encoding.Latin1, []); }
    }

    private static List<IniLine> ReadLines(string text)
    {
        var lines = new List<IniLine>();
        for (int start = 0; start < text.Length;)
        {
            int end = text.AsSpan(start).IndexOfAny('\r', '\n');
            if (end < 0)
            {
                lines.Add(new IniLine(text[start..], ""));
                break;
            }
            end += start;
            int next = end + (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? 2 : 1);
            lines.Add(new IniLine(text[start..end], text[end..next]));
            start = next;
        }
        return lines;
    }

    internal sealed record Section(string Name, uint? DeviceId, int FirstLine, int EndLine)
    {
        public bool IsTemplate => TemplatePrefix(Name) is not null;
    }

    private sealed record IniLine(string Text, string End);

    [GeneratedRegex(@"^\[(?<name>[^\[\]]+)\]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex SectionPattern();

    [GeneratedRegex(@"^DeviceID\s*=\s*0x(?<id>[0-9A-Fa-f]{1,8})\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex DeviceIdPattern();

    [GeneratedRegex(@"^(?<prefix>[A-Z]{2})_[A-Za-z0-9_]+$", RegexOptions.CultureInvariant)]
    private static partial Regex TemplatePattern();
}
