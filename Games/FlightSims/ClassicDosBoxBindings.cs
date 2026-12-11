using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using VisualControlsBinder.Inputs;

namespace VisualControlsBinder.Games;

internal sealed partial class ClassicDosBoxBindings
{
    internal const string Map = "DOSBox";
    private const int MaxHostButtons = 32;
    private readonly string _path;
    private readonly byte[]? _original;
    private readonly string _newline;
    private readonly List<Row> _rows;

    private ClassicDosBoxBindings(string path, byte[]? original)
    {
        _path = path;
        _original = original;
        string text = original is null ? CreateDefaultMap() : Encoding.Latin1.GetString(original);
        _newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        _rows = text.Split(_newline).Select(line => new Row(line)).ToList();
        if (original is not null && !_rows.Any(row => row.Event.StartsWith("key_", StringComparison.Ordinal) ||
            row.Event.StartsWith("jbutton_", StringComparison.Ordinal)))
            throw new InvalidDataException("Choose a DOSBox 0.74 mapper containing keyboard or joystick entries.");
    }

    public static string? MapperPath(ClassicStarWarsEdition edition, string root)
    {
        string folder = edition.DataPath(root);
        string config = Path.Combine(folder, $"{edition.DosConfig}.conf");
        if (!File.Exists(config))
            return null;
        string file = "mapper-0.74.map";
        // Steam loads the edition's settings first and the single-player configuration second.
        foreach (string path in new[] { config, Path.Combine(folder, $"{edition.DosConfig}_single.conf") }.Where(File.Exists))
        {
            bool sdl = false;
            foreach (string raw in File.ReadLines(path))
            {
                string line = raw.Trim();
                if (line.StartsWith('['))
                    sdl = line.Equals("[sdl]", StringComparison.OrdinalIgnoreCase);
                int equal = line.IndexOf('=');
                if (sdl && equal > 0 && line[..equal].Trim().Equals("mapperfile", StringComparison.OrdinalIgnoreCase))
                    file = line[(equal + 1)..].Trim().Trim('"');
            }
        }
        return string.IsNullOrWhiteSpace(file) ? null : Path.GetFullPath(Path.Combine(folder, file));
    }

    public static ClassicDosBoxBindings Load(string path)
    {
        var file = new FileInfo(path);
        if (file.Exists && file.Length > 1024 * 1024)
            throw new InvalidDataException("The DOSBox mapper is larger than 1 MB.");
        return new ClassicDosBoxBindings(path, file.Exists ? File.ReadAllBytes(path) : null);
    }

    public static IReadOnlyList<GameAction> Actions(bool tieFighter)
    {
        var actions = ReadActionList(SharedActions);
        return [.. actions, .. ReadActionList(tieFighter ? TieActions : WingActions)];
    }

    private static IEnumerable<GameAction> ReadActionList(string lines)
    {
        foreach (string line in lines.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split('|');
            yield return new GameAction(Map, parts[0], parts[1], "", parts[2], parts[0].StartsWith("jaxis_", StringComparison.Ordinal));
        }
    }

    public IReadOnlyList<GameBinding> Bindings(IEnumerable<GameAction> actions)
    {
        var matches = new List<GameBinding>();
        foreach (var action in actions)
        {
            string primary = action.IsAxis ? action.Id + "-" : action.Id;
            foreach (string input in _rows.Where(row => row.Event == primary).SelectMany(row => row.Inputs))
            {
                var button = HostButton().Match(input);
                if (!action.IsAxis && button.Success)
                    matches.Add(new GameBinding(Map, action.Id, $"button{1 + int.Parse(button.Groups[1].Value, CultureInfo.InvariantCulture)}"));
                var axis = HostAxis().Match(input);
                if (action.IsAxis && axis.Success && input.EndsWith('0') && _rows.Any(row =>
                    row.Event == action.Id + "+" && row.Inputs.Contains(input[..^1] + "1", StringComparer.Ordinal)))
                    matches.Add(new GameBinding(Map, action.Id, InputSignal.Axis(axis.Groups[1].Value == "0" ? 1 : 2).Token));
            }
        }
        return matches.Distinct().ToArray();
    }

    public void Apply(InputSignal input, GameAction action, bool remove)
    {
        if (action.Map != Map)
            throw new InvalidOperationException("Choose an action from this edition's DOSBox list.");
        if (input.Kind == "button" && input.Index is >= 1 and <= MaxHostButtons && !action.IsAxis)
        {
            MapInput(action.Id, $"stick_0 button {input.Index - 1}", remove);
        }
        else if (input is { Kind: "axis", Index: 1 or 2 } && action.IsAxis)
        {
            MapInput(action.Id + "-", $"stick_0 axis {input.Index - 1} 0", remove, replaceAxis: true);
            MapInput(action.Id + "+", $"stick_0 axis {input.Index - 1} 1", remove, replaceAxis: true);
        }
        else
            throw new InvalidOperationException("DOSBox direct mapping supports buttons 1–32 and the physical X and Y axes.");
    }

    private void MapInput(string destination, string input, bool remove, bool replaceAxis = false)
    {
        bool found = false;
        foreach (var row in _rows.Where(row => row.Event.Length > 0 && (!remove || row.Event == destination)))
        {
            if (row.Inputs.RemoveAll(value => value == input || replaceAxis && !remove &&
                row.Event == destination && HostAxis().IsMatch(value)) > 0)
            {
                found = true;
                row.Changed = true;
            }
        }
        if (remove)
        {
            if (!found)
                throw new InvalidOperationException("The DOSBox mapping changed. Reload the game and try again.");
            return;
        }
        var target = _rows.FirstOrDefault(row => row.Event == destination);
        if (target is null)
        {
            target = new Row(destination);
            _rows.Add(target);
        }
        target.Inputs.Add(input);
        target.Changed = true;
    }

    public NativeBindingWrite Write() => new(_path, _original,
        Encoding.Latin1.GetBytes(string.Join(_newline, _rows.Select(row => row.Format()))));

    private sealed class Row
    {
        private readonly string _original;
        public string Event { get; }
        public List<string> Inputs { get; }
        public bool Changed { get; set; }

        public Row(string text)
        {
            _original = text;
            var match = EventRow().Match(text);
            Event = match.Success ? match.Groups[1].Value : "";
            Inputs = match.Success ? ValueField().Matches(text).Select(field => field.Groups[1].Value).ToList() : [];
        }

        public string Format() => Changed ? Event + string.Concat(Inputs.Select(input => $" \"{input}\"")) : _original;
    }

    private static string CreateDefaultMap()
    {
        var lines = new List<string>();
        foreach (char key in "abcdefghijklmnopqrstuvwxyz0123456789")
            Add($"key_{key}", key);
        for (int index = 0; index < 12; index++)
            Add($"key_f{index + 1}", 282 + index);
        for (int index = 0; index < 10; index++)
            Add($"key_kp_{index}", 256 + index);
        var keys = new (string Name, int Code)[]
        {
            ("bspace", 8), ("tab", 9), ("enter", 13), ("pause", 19), ("esc", 27), ("space", 32), ("quote", 39),
            ("comma", 44), ("minus", 45), ("period", 46), ("slash", 47), ("semicolon", 59), ("lessthan", 60),
            ("equals", 61), ("lbracket", 91), ("backslash", 92), ("rbracket", 93), ("grave", 96), ("delete", 127),
            ("kp_period", 266), ("kp_divide", 267), ("kp_multiply", 268), ("kp_minus", 269), ("kp_plus", 270),
            ("kp_enter", 271), ("up", 273), ("down", 274), ("right", 275), ("left", 276), ("insert", 277),
            ("home", 278), ("end", 279), ("pageup", 280), ("pagedown", 281), ("numlock", 300), ("capslock", 301),
            ("scrolllock", 302), ("rshift", 303), ("lshift", 304), ("rctrl", 305), ("lctrl", 306), ("ralt", 307),
            ("lalt", 308), ("printscreen", 316)
        };
        foreach (var key in keys)
            Add($"key_{key.Name}", key.Code);
        lines.AddRange([
            "mod_1 \"key 305\" \"key 306\"", "mod_2 \"key 307\" \"key 308\"",
            "hand_mapper \"key 282 mod1\"", "hand_shutdown \"key 290 mod1\"", "hand_fullscr \"key 13 mod2\"",
            "hand_capmouse \"key 291 mod1\"", "hand_scrshot \"key 286 mod1\"", "hand_recwave \"key 287 mod1\"",
            "hand_deccycl \"key 292 mod1\"", "hand_inccycl \"key 293 mod1\"", "hand_speedlock \"key 293 mod2\""
        ]);
        for (int stick = 0; stick < 2; stick++)
        {
            for (int button = 0; button < (stick == 0 ? 6 : 2); button++)
                lines.Add($"jbutton_{stick}_{button} \"stick_{stick} button {button}\"");
            for (int axis = 0; axis < (stick == 0 ? 4 : 2); axis++)
            {
                lines.Add($"jaxis_{stick}_{axis}- \"stick_{stick} axis {axis} 0\"");
                lines.Add($"jaxis_{stick}_{axis}+ \"stick_{stick} axis {axis} 1\"");
            }
        }
        return string.Join("\r\n", lines) + "\r\n";

        void Add(string key, int number) => lines.Add(FormattableString.Invariant($"{key} \"key {number}\""));
    }

    private const string SharedActions = """
        jaxis_0_0|Flight|Turn left / right
        jaxis_0_1|Flight|Pitch up / down
        jbutton_0_0|Weapons|Fire selected weapon
        jbutton_0_1|Flight|Target ahead / roll
        key_h|Flight|Hyperspace
        key_bspace|Throttle|Full throttle
        key_backslash|Throttle|Cut throttle
        key_lbracket|Throttle|One-third throttle
        key_rbracket|Throttle|Two-thirds throttle
        key_equals|Throttle|Increase throttle
        key_minus|Throttle|Reduce throttle
        key_enter|Throttle|Match target speed
        key_t|Targeting|Next target
        key_y|Targeting|Previous target
        key_r|Targeting|Nearest enemy fighter
        key_e|Targeting|Nearest fighter targeting you
        key_u|Targeting|Target most recent craft
        key_i|Targeting|Inspect current target
        key_s|Power and weapons|Adjust shield balance
        key_w|Power and weapons|Select weapon type
        key_x|Power and weapons|Select firing mode
        key_f9|Power and weapons|Change laser recharge
        key_f10|Power and weapons|Change shield recharge
        key_semicolon|Power and weapons|Move shield power to lasers
        key_quote|Power and weapons|Move laser power to shields
        key_m|Displays|Open tactical map
        key_d|Displays|Show damage report
        key_z|Displays|Show threats
        key_period|Displays|Toggle cockpit
        key_p|Game|Pause
        key_q|Game|Leave mission
        key_space|Game|Confirm command
        key_kp_1|Views|Look back and left
        key_kp_2|Views|Look behind
        key_kp_3|Views|Look back and right
        key_kp_4|Views|Look left
        key_kp_5|Views|Look up
        key_kp_6|Views|Look right
        key_kp_7|Views|Look forward and left
        key_kp_8|Views|Look forward
        key_kp_9|Views|Look forward and right
        """;
    private const string WingActions = """
        key_f|Flight|Toggle S-foils
        key_k|Displays|Keyboard reference
        key_c|Views|Record flight camera
        key_v|Views|Review flight recording
        key_f1|Views|Pilot view
        key_f2|Views|External craft view
        key_f3|Views|External target view
        key_f4|Views|Move external camera
        key_f5|Targeting|Recall target preset 1
        key_f6|Targeting|Recall target preset 2
        key_f7|Targeting|Recall target preset 3
        key_f8|Targeting|Recall target preset 4
        """;
    private const string TieActions = """
        key_b|Power and weapons|Toggle beam weapon
        key_c|Power and weapons|Launch countermeasure
        key_f8|Power and weapons|Change beam recharge
        key_k|Displays|Keyboard reference
        key_g|Displays|View mission goals
        key_f|Displays|View friendly craft
        key_o|Targeting|Nearest mission objective
        key_a|Targeting|Attacker of selected craft
        key_f5|Targeting|Recall target preset 1
        key_f6|Targeting|Recall target preset 2
        key_f7|Targeting|Recall target preset 3
        """;

    [GeneratedRegex(@"^\s*([a-z][a-z0-9_+-]*)(?=\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex EventRow();
    [GeneratedRegex("\"([^\"\r\n]+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex ValueField();
    [GeneratedRegex(@"^stick_0 button (\d{1,2})$", RegexOptions.CultureInvariant)]
    private static partial Regex HostButton();
    [GeneratedRegex(@"^stick_0 axis ([01]) [01]$", RegexOptions.CultureInvariant)]
    private static partial Regex HostAxis();
}
