using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace VisualControlsBinder.Games;

internal sealed record BindingSampleInput(Guid Device, int VirtualDevice, string Kind, int Number)
{
    public bool IsValid() => Device != Guid.Empty && VirtualDevice is >= 0 and <= 16 &&
        (Kind == "axis" && Number is >= 1 and <= 8 || Kind == "button" && Number is >= 1 and <= 128);
}

internal sealed record LearnedBinding(BindingSampleInput Input, string DeviceTable, bool Secondary, string Value, string? Axis)
{
    public bool IsValid() => Input?.IsValid() == true && DeviceTable is { Length: 64 } && DeviceTable.All(Uri.IsHexDigit) &&
        (Input.Kind == "axis" ? LearnedGameBindings.ValidName(Value) && LearnedGameBindings.NativeAxis(Axis) :
            LearnedGameBindings.JoystickButton(Value) && Axis is null);
}

internal sealed record BindingSaveSample(byte[] Bytes, string Text, ConfigNodeActionCatalog.Settings Settings, bool HasBom, bool IsText)
{
    private const int MaxLength = 16 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static BindingSaveSample Read(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MaxLength)
            throw new InvalidDataException("Choose a binding file between 1 byte and 16 MB.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        bool bom = bytes.AsSpan().StartsWith("\uFEFF"u8);
        try
        {
            string text = Utf8.GetString(bytes.AsSpan(bom ? 3 : 0));
            if (!text.Contains('\0'))
                return new(bytes, text, ConfigNodeActionCatalog.ReadSettings(text), bom, true);
        }
        catch (DecoderFallbackException) { }
        return new(bytes, "", ConfigNodeActionCatalog.Settings.Empty, false, false);
    }

    public byte[] Encode(string text) => HasBom ? [.. "\uFEFF"u8, .. Utf8.GetBytes(text)] : Utf8.GetBytes(text);
}

internal static partial class LearnedGameBindings
{
    internal sealed record Assignment(GameAction Action, BindingSampleInput Input);
    internal sealed record Change(string Id, string Name, bool Secondary, ConfigNodeActionCatalog.Slot Before, ConfigNodeActionCatalog.Slot After)
    {
        public override string ToString() => $"{Name} ({(Secondary ? "secondary" : "primary")}) · {Format(Before)} → {Format(After)}";
        private static string Format(ConfigNodeActionCatalog.Slot slot) => slot.Axis is null || slot.Input.Value == "None"
            ? slot.Input.Value : $"{slot.Input.Value}, axis {slot.Axis.Value}";
    }

    internal static IReadOnlyList<Change> Compare(BindingSaveSample before, BindingSaveSample after)
    {
        var changes = new List<Change>();
        foreach (var (id, previous) in before.Settings.Controls)
        {
            if (!after.Settings.Controls.TryGetValue(id, out var current) || current.Action.IsAxis != previous.Action.IsAxis)
                continue;
            if (!previous.Primary.Matches(current.Primary))
                changes.Add(new(id, previous.Action.Name, false, previous.Primary, current.Primary));
            if (!previous.Secondary.Matches(current.Secondary))
                changes.Add(new(id, previous.Action.Name, true, previous.Secondary, current.Secondary));
        }
        return changes;
    }

    public static LearnedBinding Learn(BindingSaveSample before, BindingSaveSample after, Assignment assignment, string deviceName)
    {
        var changes = Compare(before, after).Where(change => change.Id == assignment.Action.ConfigNodeId).ToArray();
        if (changes is not [var change])
            throw new InvalidDataException($"VCP needs exactly one changed binding slot for {assignment.Action.Name}. Save a new assignment for that action and compare again.");
        if (before.Settings.Controls.Count != after.Settings.Controls.Count || before.Settings.Controls.Any(pair =>
            !after.Settings.Controls.TryGetValue(pair.Key, out var control) || pair.Value.Action.IsAxis != control.Action.IsAxis))
            throw new InvalidDataException("Choose two saves with the same set of game actions.");
        string table = DeviceTableId(after.Settings);
        string input = change.After.Input.Value;
        string? axis = change.After.Axis?.Value;
        var learned = new LearnedBinding(assignment.Input, table, change.Secondary, input, axis);
        if (!learned.IsValid() || !IdentifiesDevice(after.Settings, learned, deviceName))
            throw new InvalidDataException($"The changed slot for {assignment.Action.Name} doesn't identify the chosen controller input.");
        string replay = Apply(before.Text, Fields(change.Before, learned));
        var verified = ConfigNodeActionCatalog.ReadSettings(replay).Controls[change.Id];
        if (!(change.Secondary ? verified.Secondary : verified.Primary).Matches(change.After))
            throw new InvalidDataException("The changed binding couldn't be reproduced on a copy of the original file.");
        return learned;
    }

    public static NativeBindingWrite? Prepare(string path, IReadOnlyList<LearnedBinding> learned, IReadOnlyList<Assignment> assignments,
        Func<ConfigNodeActionCatalog.Settings, BindingSampleInput, LearnedBinding?>? resolveNative = null)
    {
        var sample = BindingSaveSample.Read(path);
        var settings = sample.Settings;
        string table = DeviceTableId(settings);
        var patches = new List<(ConfigNodeActionCatalog.Field Field, string Value)>();
        var verified = new List<(string Id, bool Secondary, LearnedBinding Binding)>();
        var inputs = new Dictionary<(string Value, string? Axis), BindingSampleInput>();
        foreach (var group in assignments.GroupBy(assignment => assignment.Action.ConfigNodeId))
        {
            var first = group.First();
            if (group.Key is not { } id || !settings.Controls.TryGetValue(id, out var control) || control.Action.IsAxis != first.Action.IsAxis)
                throw new InvalidOperationException($"Find game actions again so VCP can locate {first.Action.Name} in this binding file.");
            if (group.Select(assignment => assignment.Input).Distinct().Count() != 1)
                throw new InvalidOperationException($"Choose one controller input for {first.Action.Name} in the plan.");
            var binding = Resolve(learned, first.Input, table) ?? resolveNative?.Invoke(settings, first.Input);
            if (binding is null || !binding.IsValid())
                throw new InvalidOperationException($"Use Learn game bindings to verify the controller input for {first.Action.Name} with the current device layout.");
            var nativeInput = (binding.Value, binding.Axis);
            if (!inputs.TryAdd(nativeInput, first.Input) && inputs[nativeInput] != first.Input)
                throw new InvalidOperationException("The game saves two selected controller inputs under the same ID. Choose devices with distinct inputs in the game.");

            var (primary, secondary) = (control.Primary, control.Secondary);
            if (Matches(primary, binding) || Matches(secondary, binding))
                continue;
            var preferred = binding.Secondary ? secondary : primary;
            var other = binding.Secondary ? primary : secondary;
            var slot = IsFree(preferred) ? preferred : IsFree(other) ? other :
                CanReplace(preferred, binding) ? preferred : CanReplace(other, binding) ? other : null;
            if (slot is null)
                throw new InvalidOperationException($"{first.Action.Name} has no free controller slot. Clear one of its bindings in the game first.");
            patches.AddRange(Fields(slot, binding));
            verified.Add((id, ReferenceEquals(slot, secondary), binding));
        }

        if (patches.Count == 0)
            return null;
        string text = Apply(sample.Text, patches);
        var result = ConfigNodeActionCatalog.ReadSettings(text);
        if (verified.Any(item => !result.Controls.TryGetValue(item.Id, out var control) ||
            !Matches(item.Secondary ? control.Secondary : control.Primary, item.Binding)))
            throw new InvalidDataException("The new controller assignments did not validate. No binding changes were saved.");
        return new(path, sample.Bytes, sample.Encode(text));
    }

    private static LearnedBinding? Resolve(IReadOnlyList<LearnedBinding> bindings, BindingSampleInput input, string table)
    {
        var exact = bindings.LastOrDefault(binding => binding.Input == input && binding.DeviceTable == table);
        if (exact is not null || input.Kind != "button" || input.Number > 20)
            return exact;
        // A verified legacy joystick key code establishes the device prefix and zero-based button numbering.
        var candidates = bindings.Where(binding => binding.DeviceTable == table && binding.Input.Kind == "button" &&
            binding.Input.Device == input.Device && binding.Input.VirtualDevice == input.VirtualDevice && binding.IsValid())
            .GroupBy(binding => ButtonCode().Match(binding.Value).Groups["device"].Value).ToArray();
        if (candidates is not [var device])
            return null;
        return device.Last() with { Input = input, Value = $"Joystick{device.Key}Button{input.Number - 1}" };
    }

    private static bool IdentifiesDevice(ConfigNodeActionCatalog.Settings settings, LearnedBinding binding, string deviceName)
    {
        bool NameMatches(string name) => binding.Input.VirtualDevice > 0
            ? name.StartsWith("vJoy", StringComparison.OrdinalIgnoreCase)
            : name.Equals(deviceName, StringComparison.OrdinalIgnoreCase);
        if (settings.Devices.Length == 0)
            return false;
        if (binding.Axis is not null)
            return NameMatches(binding.Value) && settings.Devices.Count(row => row.StartsWith(binding.Value + " = ", StringComparison.OrdinalIgnoreCase)) == 1;
        var match = ButtonCode().Match(binding.Value);
        int rawButton = int.Parse(match.Groups["button"].Value, CultureInfo.InvariantCulture);
        if (rawButton != binding.Input.Number - 1)
            return false;
        string index = match.Groups["device"].Value;
        return settings.Devices.Count(row =>
        {
            int equals = row.LastIndexOf(" = ", StringComparison.Ordinal);
            return equals > 0 && NameMatches(row[..equals]) && (index.Length == 0 ? settings.Devices.Length == 1 :
                int.TryParse(row.AsSpan(equals + 3), out int device) && device + 1 == int.Parse(index, CultureInfo.InvariantCulture));
        }) == 1;
    }

    internal static string DeviceTableId(ConfigNodeActionCatalog.Settings settings) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', settings.Devices))));

    private static bool Matches(ConfigNodeActionCatalog.Slot slot, LearnedBinding value) =>
        slot.Input.Value == value.Value && slot.Axis?.Value == value.Axis;

    private static bool IsFree(ConfigNodeActionCatalog.Slot slot) => slot.Input.Value is "None" or "";
    private static bool CanReplace(ConfigNodeActionCatalog.Slot slot, LearnedBinding binding)
    {
        if (binding.Axis is not null)
            return slot.Axis is not null && string.Equals(slot.Input.Value, binding.Value, StringComparison.OrdinalIgnoreCase);
        var existing = ButtonCode().Match(slot.Input.Value);
        var selected = ButtonCode().Match(binding.Value);
        return existing.Success && selected.Success && existing.Groups["device"].Value == selected.Groups["device"].Value;
    }

    private static IEnumerable<(ConfigNodeActionCatalog.Field Field, string Value)> Fields(ConfigNodeActionCatalog.Slot slot, LearnedBinding binding)
    {
        yield return (slot.Input, binding.Value);
        if (slot.Axis is { } axis && binding.Axis is { } value)
            yield return (axis, value);
    }

    private static string Apply(string text, IEnumerable<(ConfigNodeActionCatalog.Field Field, string Value)> patches)
    {
        var updated = new StringBuilder(text);
        foreach (var (field, value) in patches.OrderByDescending(patch => patch.Field.Offset))
            updated.Remove(field.Offset, field.Value.Length).Insert(field.Offset, value);
        return updated.ToString();
    }

    internal static bool ValidName(string? value) => value is { Length: > 0 and <= 128 } && value != "None" &&
        !value.Any(char.IsControl) && !value.Contains("//", StringComparison.Ordinal);
    internal static bool NativeAxis(string? value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int axis) && axis < 128;
    internal static bool JoystickButton(string? value) => value is { Length: <= 24 } && ButtonCode().IsMatch(value);

    [GeneratedRegex(@"\AJoyStick(?<device>[1-8])?Button(?<button>[0-9]|1[0-9])\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ButtonCode();
}
