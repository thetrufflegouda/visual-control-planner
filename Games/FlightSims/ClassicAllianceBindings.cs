using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using VisualControlsBinder.Inputs;

namespace VisualControlsBinder.Games;

internal sealed partial class ClassicAllianceBindings
{
    public const string FileName = "JoystickConfig.txt";
    public const string HookFileName = "Hook_Joystick_Ff.dll";
    private const string HatSetting = "UsePovControllerAsButtons";
    private readonly string _path;
    private readonly byte[]? _original;
    private readonly string _text;
    private readonly bool _directInput;
    private readonly Match _hatSetting;
    private readonly Dictionary<(int Controller, string Suffix), (int Code, int Start, int Length)> _slots = [];
    private readonly Dictionary<(int Controller, string Suffix), int> _edits = [];
    private bool _enableHat;

    private ClassicAllianceBindings(string path, byte[]? original, bool directInput)
    {
        _path = path;
        _original = original;
        _text = original is null ? "" : Encoding.Latin1.GetString(original);
        _directInput = directInput;
        _hatSetting = Setting(HatSetting).Match(_text);
        foreach (Match line in ButtonRow().Matches(_text))
        {
            int controller = int.Parse(line.Groups["device"].Value, CultureInfo.InvariantCulture);
            string suffix = line.Groups["suffix"].Value.ToLowerInvariant();
            var value = line.Groups["code"];
            if (!_slots.TryAdd((controller, suffix), (int.Parse(value.Value, CultureInfo.InvariantCulture), value.Index, value.Length)))
                throw new InvalidDataException("The XWA Upgrade joystick file defines the same input more than once.");
        }
    }

    public static ClassicAllianceBindings Load(string path)
    {
        var file = new FileInfo(path);
        if (file.Exists && file.Length > 1024 * 1024)
            throw new InvalidDataException("The XWA Upgrade joystick file is larger than 1 MB.");
        return new ClassicAllianceBindings(path, file.Exists ? File.ReadAllBytes(path) : null, UsesDirectInput(file.DirectoryName!));
    }

    public static int ControllerId(int vendor, int product) => unchecked((int)(((uint)vendor << 16) | (uint)product));

    public IEnumerable<GameBinding> Bindings(int controller, InputSignal signal, bool onlyController = false)
    {
        var key = InputKey(controller, signal, onlyController);
        if (key is { } slot && (signal.Kind != "hat" || IsEnabled(_hatSetting)) &&
            _slots.TryGetValue(slot, out var current) && current.Code != 0)
            yield return new GameBinding(ClassicStarWarsGame.Map, current.Code.ToString(CultureInfo.InvariantCulture), signal.Token);
    }

    public void Apply(int controller, InputSignal signal, GameAction action, bool remove, bool onlyController = false)
    {
        if (controller == 0)
            throw new InvalidOperationException("Windows did not identify this controller's vendor and product IDs.");
        if (_directInput && signal is { Kind: "hat", Index: 1 } && !onlyController)
            throw new InvalidOperationException("XWA Upgrade numbers hats by controller order in DirectInput mode. Leave one controller visible to Windows to write a hat binding.");
        var key = InputKey(controller, signal, onlyController) ??
            throw new InvalidOperationException($"This XWA Upgrade setup accepts buttons 1–{ButtonCount} and the four directions of the first hat.");
        if (action.Map != ClassicStarWarsGame.Map || !int.TryParse(action.Id, out int code) || code is <= 0 or > 255)
            throw new InvalidOperationException("Choose an action from Alliance's joystick command list.");
        if (remove && _edits.GetValueOrDefault(key, _slots.GetValueOrDefault(key).Code) != code)
            throw new InvalidOperationException("The game's binding changed. Reload the game and try again.");
        _edits[key] = remove ? 0 : code;
        if (signal.Kind == "hat" && !remove && !IsEnabled(_hatSetting))
            _enableHat = true;
    }

    public NativeBindingWrite Write()
    {
        var output = new StringBuilder(_text);
        var replacements = _edits.Where(edit => _slots.ContainsKey(edit.Key)).Select(edit =>
        {
            var slot = _slots[edit.Key];
            return (slot.Start, slot.Length, Value: edit.Value);
        }).ToList();
        if (_enableHat && _hatSetting.Success)
        {
            var value = _hatSetting.Groups["value"];
            replacements.Add((value.Index, value.Length, 1));
        }
        foreach (var edit in replacements.OrderByDescending(item => item.Start))
            output.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Value.ToString(CultureInfo.InvariantCulture));

        string newline = _text.Contains("\r\n", StringComparison.Ordinal) || _text.Length == 0 ? "\r\n" : "\n";
        if (_enableHat && !_hatSetting.Success)
            output.Insert(0, HatSetting + " = 1" + newline);
        foreach (var edit in _edits.Where(edit => !_slots.ContainsKey(edit.Key)))
        {
            if (output.Length > 0 && output[^1] != '\n')
                output.Append(newline);
            output.Append(FormattableString.Invariant($"joybutton_{edit.Key.Controller}_{edit.Key.Suffix} = {edit.Value}"));
            output.Append(newline);
        }
        return new NativeBindingWrite(_path, _original, Encoding.Latin1.GetBytes(output.ToString()));
    }

    private int ButtonCount => _directInput ? 128 : 32;

    private (int Controller, string Suffix)? InputKey(int controller, InputSignal signal, bool onlyController)
    {
        if (signal.Kind == "button" && signal.Index >= 1 && signal.Index <= ButtonCount)
            return (controller, signal.Index.ToString(CultureInfo.InvariantCulture));
        if (signal is not { Kind: "hat", Index: 1 } || _directInput && !onlyController)
            return null;
        // Current DirectInput hooks only look up POV entries by controller order.
        int hatController = _directInput ? 0 : controller;
        return signal.Direction switch
        {
            "up" => (hatController, "pov1"),
            "right" => (hatController, "pov2"),
            "down" => (hatController, "pov3"),
            "left" => (hatController, "pov4"),
            _ => null
        };
    }

    private static bool UsesDirectInput(string folder)
    {
        var hook = new FileInfo(Path.Combine(folder, HookFileName));
        if (!hook.Exists || hook.Length > 8 * 1024 * 1024 ||
            File.ReadAllBytes(hook.FullName).AsSpan().IndexOf("JoystickUseDirectInput"u8) < 0)
            return false;

        string standalone = Path.Combine(folder, "hook_joystick_ff.cfg");
        string lines = ReadHookSettings(standalone, "");
        if (lines.Length == 0)
            lines = ReadHookSettings(Path.Combine(folder, "hooks.ini"), "hook_joystick_ff");
        return IsEnabled(Setting("JoystickUseDirectInput").Match(lines));
    }

    private static string ReadHookSettings(string path, string section)
    {
        if (!File.Exists(path))
            return "";
        bool inSection = section.Length == 0;
        var result = new StringBuilder();
        foreach (string raw in File.ReadLines(path, Encoding.Latin1))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';') || line.StartsWith("//", StringComparison.Ordinal))
                continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
                inSection = line[1..^1].Equals(section, StringComparison.OrdinalIgnoreCase);
            else if (inSection)
                result.AppendLine(line);
        }
        return result.ToString();
    }

    private static Regex Setting(string key) => new(
        $@"(?im)^[ \t]*{key}[ \t]*=[ \t]*(?<value>[^ \t\r\n;#]*)", RegexOptions.CultureInvariant);

    private static bool IsEnabled(Match setting)
    {
        string value = setting.Groups["value"].Value.TrimStart('+', '-');
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint hex) && hex != 0;
        return uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out uint number) && number != 0;
    }

    [GeneratedRegex(@"(?im)^[ \t]*joybutton_(?<device>-?[0-9]{1,10})_(?<suffix>[1-9][0-9]{0,2}|pov[1-4])[ \t]*=[ \t]*(?<code>-?[0-9]{1,5})(?=[ \t\r\n;#]|$)",
        RegexOptions.CultureInvariant)]
    private static partial Regex ButtonRow();
}
