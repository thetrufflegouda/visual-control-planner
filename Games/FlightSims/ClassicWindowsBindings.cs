using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using VisualControlsBinder.Inputs;

namespace VisualControlsBinder.Games;

internal sealed partial class ClassicWindowsBindings
{
    private const int ButtonCount = 16;
    private static readonly string[] HatDirections = ["up", "right", "down", "left"];
    private readonly string _path;
    private readonly byte[] _original;
    private readonly string _text;
    private readonly Dictionary<int, (int Code, int Start, int Length)> _slots = [];
    private readonly Dictionary<int, int> _edits = [];

    private ClassicWindowsBindings(string path, byte[] original)
    {
        _path = path;
        _original = original;
        _text = Encoding.Latin1.GetString(original);
        foreach (Match line in ButtonRow().Matches(_text))
        {
            int button = int.Parse(line.Groups["button"].Value, CultureInfo.InvariantCulture);
            var value = line.Groups["code"];
            if (!_slots.TryAdd(button, (int.Parse(value.Value, CultureInfo.InvariantCulture), value.Index, value.Length)))
                throw new InvalidDataException($"Button {button} is listed twice in the game config.");
        }
        if (_slots.Count == 0)
            throw new InvalidDataException("The game config has no joystick button entries. Save controller settings in the game first.");
    }

    public static ClassicWindowsBindings Load(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"The game installation is missing {Path.GetFileName(path)}. Restore the game's files before writing bindings.", path);
        if (new FileInfo(path).Length > 1024 * 1024)
            throw new InvalidDataException("The game config is larger than 1 MB.");
        return new ClassicWindowsBindings(path, File.ReadAllBytes(path));
    }

    public IReadOnlyList<GameBinding> Bindings(IReadOnlyList<GameAction> actions)
    {
        var ids = actions.Select(action => action.Id).ToHashSet(StringComparer.Ordinal);
        return _slots.Where(slot => slot.Key <= ButtonCount + HatDirections.Length).Select(slot =>
            new GameBinding(ClassicStarWarsGame.Map, slot.Value.Code.ToString(CultureInfo.InvariantCulture),
                (slot.Key <= ButtonCount
                    ? InputSignal.Button(slot.Key)
                    : InputSignal.Hat(1, HatDirections[slot.Key - ButtonCount - 1])).Token))
            .Where(binding => ids.Contains(binding.Action)).ToArray();
    }

    public void Apply(InputSignal signal, GameAction action, bool remove)
    {
        int slot = 0;
        if (signal is { Kind: "button", Index: >= 1 and <= ButtonCount })
            slot = signal.Index;
        else if (signal is { Kind: "hat", Index: 1 })
        {
            int direction = Array.IndexOf(HatDirections, signal.Direction);
            if (direction >= 0)
                slot = ButtonCount + direction + 1;
        }
        if (slot == 0)
            throw new InvalidOperationException("This edition accepts joystick buttons 1–16 and the four directions of the first hat.");
        if (action.Map != ClassicStarWarsGame.Map || !int.TryParse(action.Id, out int code) || code is <= 0 or > 255)
            throw new InvalidOperationException("Choose an action from this edition's joystick command list.");
        int current = _edits.GetValueOrDefault(slot, _slots.GetValueOrDefault(slot).Code);
        if (remove && current != code)
            throw new InvalidOperationException("The game's binding changed. Reload the game and try again.");
        _edits[slot] = remove ? 0 : code;
    }

    public NativeBindingWrite Write()
    {
        var output = new StringBuilder(_text);
        foreach (var edit in _edits.Where(edit => _slots.ContainsKey(edit.Key)).OrderByDescending(item => _slots[item.Key].Start))
        {
            var slot = _slots[edit.Key];
            output.Remove(slot.Start, slot.Length).Insert(slot.Start, edit.Value.ToString(CultureInfo.InvariantCulture));
        }
        string newline = _text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        foreach (var edit in _edits.Where(edit => !_slots.ContainsKey(edit.Key)).OrderBy(edit => edit.Key))
        {
            if (output.Length > 0 && output[^1] != '\n')
                output.Append(newline);
            output.Append(FormattableString.Invariant($"joybutton{edit.Key} {edit.Value}")).Append(newline);
        }
        return new NativeBindingWrite(_path, _original, Encoding.Latin1.GetBytes(output.ToString()));
    }

    [GeneratedRegex(@"(?im)^[ \t]*joybutton(?<button>[1-9][0-9]?)[ \t]+(?<code>[0-9]{1,3})(?=[ \t\r\n;#]|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ButtonRow();
}
