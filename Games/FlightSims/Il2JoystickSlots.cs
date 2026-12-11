using System.Globalization;
using System.IO;
using System.Text;
using VisualControlsBinder.Inputs;

namespace VisualControlsBinder.Games;

internal sealed record Il2JoystickSlot(int Number, string InstancePrefix, string Name);

internal sealed class Il2JoystickSlots
{
    private const string Header = "configId,guid,model|";
    private static readonly char[] AxisLetters = ['x', 'y', 'z', 'w', 's', 't', 'p', 'q'];
    private static readonly string[] Directions = ["up", "right", "down", "left"];
    private readonly List<Il2JoystickSlot> slots;
    private readonly string path;
    private readonly byte[]? original;
    private readonly List<string> appended = [];

    private Il2JoystickSlots(string path, byte[]? original, List<Il2JoystickSlot> slots)
    {
        this.path = path;
        this.original = original;
        this.slots = slots;
    }

    internal static Il2JoystickSlots Load(string gameFolder)
    {
        var path = Path.Combine(gameFolder, "data", "input", "devices.txt");
        byte[]? original = File.Exists(path) ? File.ReadAllBytes(path) : null;
        using var reader = new StringReader(original is null ? "" : Encoding.UTF8.GetString(original).TrimStart('\uFEFF'));
        var slots = new List<Il2JoystickSlot>();
        while (reader.ReadLine() is { } line)
        {
            string[] fields = line.Trim().TrimEnd('|').Split(',', 3, StringSplitOptions.TrimEntries);
            if (fields.Length != 3 || !ReadNumber(fields[0], out int slot))
                continue;
            string instance = Uri.UnescapeDataString(fields[1]).Trim('"');
            string name = Uri.UnescapeDataString(fields[2]).Trim();
            if (instance.Length >= 18 && name.Length > 0)
                slots.Add(new(slot, instance[..18], name));
        }
        return new(path, original, slots);
    }

    internal int Register(JoystickDevice device, IReadOnlySet<int> reserved)
    {
        if (device.Id == Guid.Empty || string.IsNullOrWhiteSpace(device.Name) || device.Name.Any(char.IsControl))
            throw new InvalidOperationException("Windows did not expose an IL-2-compatible game controller identity.");
        string identity = NativeInstance(device.Id);
        string prefix = identity[..18];
        var existing = slots.Where(slot => slot.InstancePrefix.Equals(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (existing.Length == 1)
            return existing[0].Number;
        if (existing.Length > 1 || original is { Length: > 0 } source &&
            !Encoding.UTF8.GetString(source).TrimStart('\uFEFF').StartsWith(Header, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("IL-2's devices.txt is ambiguous. Save the controller in the game first.");

        int number = 0;
        while (reserved.Contains(number) || slots.Any(slot => slot.Number == number))
            number++;
        slots.Add(new(number, prefix, device.Name));
        appended.Add(FormattableString.Invariant($"{number},{Uri.EscapeDataString($"\"{identity}\"")},{Uri.EscapeDataString(device.Name)}"));
        return number;
    }

    internal NativeBindingWrite? ToWrite()
    {
        if (appended.Count == 0)
            return null;
        const string standardLineEnd = "\r\r\n";
        if (original is null || original.Length == 0)
            return new(path, original, Encoding.UTF8.GetBytes(Header + standardLineEnd + string.Join("|" + standardLineEnd, appended)));
        var bytes = original.AsSpan();
        int firstEnd = bytes.IndexOfAny((byte)'\r', (byte)'\n');
        int lastEnd = bytes.Length;
        while (lastEnd > 0 && IsLineEnd(bytes[lastEnd - 1]))
            lastEnd--;
        int afterHeader = firstEnd;
        while (afterHeader >= 0 && afterHeader < bytes.Length && IsLineEnd(bytes[afterHeader]))
            afterHeader++;
        string lineEnd = firstEnd < 0 ? standardLineEnd : Encoding.ASCII.GetString(bytes[firstEnd..afterHeader]);
        bool finalPipe = lastEnd > 0 && bytes[lastEnd - 1] == '|';
        string suffix = (finalPipe ? "" : "|") + lineEnd + string.Join("|" + lineEnd, appended) + (finalPipe ? "|" : "");
        return new(path, original, [.. bytes[..lastEnd], .. Encoding.UTF8.GetBytes(suffix), .. bytes[lastEnd..]]);

        static bool IsLineEnd(byte value) => value is (byte)'\r' or (byte)'\n';
    }

    internal static string NativeInstance(Guid instance)
    {
        Span<byte> bytes = stackalloc byte[16];
        instance.TryWriteBytes(bytes);
        bytes[8..].Reverse();
        return $"{instance.ToString("D")[..18]}-{Convert.ToHexString(bytes[8..]).ToLowerInvariant()}";
    }

    internal int? FindSlot(Guid? instance, string? name)
    {
        // The first three groups identify the DirectInput instance in the game's device roster.
        if (instance is { } id)
        {
            string prefix = id.ToString("D")[..18];
            var byInstance = slots.Where(slot => slot.InstancePrefix.Equals(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (byInstance.Length == 1)
                return byInstance[0].Number;
            if (byInstance.Length > 1)
                return UniqueByName(byInstance, name);
        }
        return UniqueByName(slots, name);
    }

    private static int? UniqueByName(IEnumerable<Il2JoystickSlot> candidates, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var matching = candidates.Where(slot => slot.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matching.Length == 1 ? matching[0].Number : null;
    }

    internal static string? Encode(int slot, InputSignal signal)
    {
        if (signal.Kind == "button" && signal.Index is >= 1 and <= 128)
            return $"joy{slot}_b{signal.Index - 1}";
        if (signal.Kind == "axis" && signal.Index is >= 1 and <= 8)
            return $"joy{slot}_axis_{AxisLetters[signal.Index - 1]}";
        int direction = Array.IndexOf(Directions, signal.Direction);
        if (signal.Kind == "hat" && signal.Index is >= 1 and <= 4 && direction >= 0)
            return $"joy{slot}_pov{signal.Index - 1}_{direction * 90}";
        return null;
    }

    internal static (int Slot, InputSignal Signal)? Decode(string input)
    {
        var fields = input.Split('_');
        if (fields.Length is < 2 or > 3 || !fields[0].StartsWith("joy", StringComparison.Ordinal) ||
            !ReadNumber(fields[0].AsSpan(3), out int slot))
            return null;

        string control = fields[1];
        if (fields.Length == 2 && control.StartsWith('b') &&
            ReadNumber(control.AsSpan(1), out int button) && button < 128)
            return (slot, InputSignal.Button(button + 1));
        if (fields.Length == 3 && control == "axis" && fields[2].Length == 1 &&
            Array.IndexOf(AxisLetters, fields[2][0]) is int axis && axis >= 0)
            return (slot, InputSignal.Axis(axis + 1));
        if (fields.Length == 3 && control.StartsWith("pov", StringComparison.Ordinal) &&
            ReadNumber(control.AsSpan(3), out int hat) && hat < 4 &&
            ReadNumber(fields[2], out int angle) && angle < 360 && angle % 90 == 0)
            return (slot, InputSignal.Hat(hat + 1, Directions[angle / 90]));
        return null;
    }

    private static bool ReadNumber(ReadOnlySpan<char> text, out int number) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number);
}
