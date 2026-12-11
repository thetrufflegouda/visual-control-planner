using System.Globalization;
using System.IO;
using VisualControlsBinder.Inputs;

namespace VisualControlsBinder.Games;

internal sealed record ClassicBinaryJoystickLayout(string FileName, int Size, int FirstButton, int ButtonCount = 16,
    bool HasHat = false);

internal sealed class ClassicBinaryJoystickBindings
{
    private static readonly string[] HatDirections = ["up", "right", "down", "left"];
    private readonly string _path;
    private readonly byte[] _original;
    private readonly byte[] _bytes;
    private readonly ClassicBinaryJoystickLayout _layout;

    private ClassicBinaryJoystickBindings(string path, byte[] original, ClassicBinaryJoystickLayout layout)
    {
        _path = path;
        _original = original;
        _bytes = original.ToArray();
        _layout = layout;
    }

    public static ClassicBinaryJoystickBindings Load(string path, ClassicBinaryJoystickLayout layout)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"The game installation is missing {layout.FileName}. Restore the game's files before writing bindings.", path);
        if (new FileInfo(path).Length != layout.Size)
            throw new InvalidDataException($"This edition's {layout.FileName} uses an unrecognized layout.");
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length != layout.Size)
            throw new IOException("The game settings changed while being read.");
        return new ClassicBinaryJoystickBindings(path, bytes, layout);
    }

    public IReadOnlyList<GameBinding> Bindings(IReadOnlyList<GameAction> actions)
    {
        var known = actions.Select(action => action.Id).ToHashSet(StringComparer.Ordinal);
        var signals = Enumerable.Range(1, _layout.ButtonCount).Select(InputSignal.Button);
        if (_layout.HasHat)
            signals = signals.Concat(HatDirections.Select(direction => InputSignal.Hat(1, direction)));
        return signals.Select((signal, index) => new GameBinding(ClassicStarWarsGame.Map,
            _bytes[_layout.FirstButton + index].ToString(CultureInfo.InvariantCulture), signal.Token))
            .Where(binding => known.Contains(binding.Action)).ToArray();
    }

    public void Apply(InputSignal signal, GameAction action, bool remove)
    {
        int slot = -1;
        if (signal.Kind == "button" && signal.Index >= 1 && signal.Index <= _layout.ButtonCount)
            slot = signal.Index - 1;
        else if (_layout.HasHat && signal is { Kind: "hat", Index: 1 })
        {
            int direction = Array.IndexOf(HatDirections, signal.Direction);
            if (direction >= 0)
                slot = _layout.ButtonCount + direction;
        }
        if (slot < 0)
        {
            string hats = _layout.HasHat ? " and four directions of the first hat" : "";
            throw new InvalidOperationException($"VCP supports direct assignment of joystick buttons 1–{_layout.ButtonCount}{hats} for this edition.");
        }
        if (action.Map != ClassicStarWarsGame.Map || !byte.TryParse(action.Id, out byte code) || code == 0)
            throw new InvalidOperationException("Choose an action from this edition's joystick command list.");
        int offset = _layout.FirstButton + slot;
        if (remove && _bytes[offset] != code)
            throw new InvalidOperationException("The game's binding changed. Reload the game and try again.");
        _bytes[offset] = remove ? (byte)0 : code;
    }

    public NativeBindingWrite Write() => new(_path, _original, _bytes.ToArray());
}
