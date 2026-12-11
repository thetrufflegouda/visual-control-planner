using System.Buffers.Binary;
using System.IO;
using VisualControlsBinder.Hardware;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder.Inputs;

internal static class ControllerInputMap
{
    private const byte Cm3Normal = 0;
    private const byte Cm3Encoder = 6;
    private const byte Cm3ClickOnPush = 8;

    // Gunfighter SCG grip wiring, using VKB's one-based physical lines.
    private static readonly (string Control, int Line)[] ScgButtons =
    [
        ("trigger-second", 1), ("trigger-first", 2), ("d1", 3), ("a2", 4), ("a3-press", 6), ("a4-press", 7), ("b1", 8),
        ("a1-down", 9), ("a1-up", 10), ("a1-left", 11), ("a1-right", 12),
        ("a3-down", 13), ("a3-up", 14), ("a3-left", 15), ("a3-right", 16),
        ("a4-down", 17), ("a4-up", 18), ("a4-left", 19), ("a4-right", 20), ("c1", 25), ("a1-press", 26)
    ];

    // Physical lines are independent of the Windows numbering in the profile.
    private static readonly (string Control, byte Line)[] Cm3Buttons =
    [
        ("index-button", 1), ("index-encoder-ccw", 2), ("index-encoder-cw", 3), ("index-rocker-press", 4),
        ("index-rocker-up", 5), ("index-encoder-press", 6), ("index-rocker-down", 7),
        ("index-hat-press", 9), ("index-hat-up", 10), ("index-hat-left", 11), ("index-hat-down", 12), ("index-hat-right", 13),
        ("slew-press", 14), ("thumb-outer-encoder-ccw", 15), ("thumb-outer-encoder-cw", 16),
        // Thumb-side directions face the hat: up is toward the ceiling and right is toward the front.
        ("thumb-outer-hat-press", 17), ("thumb-outer-hat-down", 18), ("thumb-outer-hat-left", 19),
        ("thumb-outer-hat-up", 20), ("thumb-outer-hat-right", 21), ("thumb-front-button", 22),
        ("thumb-rear-button", 23), ("grip-under-button", 24),
        ("thumb-upper-hat-press", 25), ("thumb-upper-hat-right", 26), ("thumb-upper-hat-down", 27),
        ("thumb-upper-hat-left", 28), ("thumb-upper-hat-up", 29), ("thumb-lower-hat-press", 30),
        ("thumb-lower-hat-right", 31), ("thumb-lower-hat-down", 32), ("thumb-lower-hat-left", 33), ("thumb-lower-hat-up", 34),
        ("b1", 49), ("b2", 50), ("b3", 51), ("b4", 52), ("b5", 53), ("b6", 54),
        ("t5-up", 56), ("t5-down", 55), ("t6-up", 58), ("t6-down", 57), ("t7-up", 60), ("t7-down", 59),
        ("e1-press", 61), ("e1-ccw", 62), ("e1-cw", 63), ("e2-press", 64), ("e2-ccw", 66), ("e2-cw", 65),
        ("mode-1", 67), ("mode-2", 68), ("mode-3", 69), ("mode-4", 70), ("mode-5", 71)
    ];

    private static readonly string[] HatDirections = ["up", "right", "down", "left"];

    public static bool Supports(HardwareDefinition layout, JoystickDevice device) => layout.ModelId switch
    {
        "vkb-left" or "vkb-right" => device.Matches(0x231d, 0x0126) || device.Matches(0x231d, 0x0127),
        "virpil-cm3" => device.Matches(0x3344, 0x8194),
        _ => false
    };

    public static Dictionary<ControlAddress, InputSignal> Read(HardwareDefinition layout, JoystickDevice device)
    {
        if (!Supports(layout, device))
            throw new NotSupportedException("Use Input Configurator for this controller layout.");
        return layout.ModelId == "virpil-cm3" ? DecodeCm3(layout.Id, ControllerProfileReader.ReadVirpil(device)) :
            DecodeScg(layout.Id, ControllerProfileReader.ReadVkb(device));
    }

    internal static Dictionary<ControlAddress, InputSignal> DecodeScg(string slot, byte[] block)
    {
        if (block.Length != 1024 || block[2] != 0x0c || block[3] != 0xff ||
            BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(8)) is not (0x2025 or 0x2196))
            throw new NotSupportedException("This Gunfighter firmware layout is unsupported. Use Input Configurator.");
        var result = new Dictionary<ControlAddress, InputSignal>();
        if ((block[0x0e] & 0xc0) == 0 && (block[0x13] & 0x20) == 0)
        {
            // High-bit entries are button mappings. Their low bits can look like a Shift1 function.
            bool shift1 = Enumerable.Range(0, 128).Any(line => (block[0x10c + line * 2] & 0xf9) == 0x49);
            foreach (var (control, line) in ScgButtons)
            {
                int physical = 0x10c + (line - 1) * 2;
                byte function = block[physical];
                byte parameter = block[physical + 1];
                if (function is >= 0x38 and <= 0x3b && parameter < 4)
                {
                    result.Add(new(slot, control, "Normal"), InputSignal.Hat(parameter + 1, HatDirections[function - 0x38]));
                    continue;
                }
                bool plain = function >= 0x80 || function == 0x48;
                bool trackedShift = function is >= 0x4d and <= 0x4f;
                if ((plain || trackedShift) && ScgLogicalButton(block, line - 1) is { } normal)
                    result.Add(new(slot, control, "Normal"), normal);
                int shiftedLine = function & 0x7f;
                if (shift1 && function >= 0x80 && shiftedLine != 0x7f && shiftedLine != line - 1 &&
                    ScgLogicalButton(block, shiftedLine) is { } shifted)
                    result.Add(new(slot, control, "Shift"), shifted);
            }
        }
        AddScgAxis(result, block, slot, "stick-x", 0);
        AddScgAxis(result, block, slot, "stick-y", 1);
        AddScgAxis(result, block, slot, "twist", 4);
        return result;
    }

    private static InputSignal? ScgLogicalButton(byte[] block, int line)
    {
        int offset = 0x20c + line * 2;
        byte button = block[offset];
        return block[offset + 1] == 0xff && button >= 0x80
            ? InputSignal.Button(button == 0xff ? line + 1 : (button & 0x7f) + 1) : null;
    }

    private static void AddScgAxis(Dictionary<ControlAddress, InputSignal> result, byte[] block, string slot, string control, int physical)
    {
        var usages = new List<int>();
        for (int axis = 0; axis < 8; axis++)
        {
            int offset = 0x3c + axis * 8;
            if ((block[offset] & 0x3f) == (0x30 | physical) && (block[offset + 5] & 0x78) == 0)
                usages.Add(block[offset + 1] & 0x0f);
        }
        if (usages is [>= 0 and < 8 and var usage])
            result.Add(new(slot, control, "Normal"), InputSignal.Axis(usage + 1));
    }

    internal static Dictionary<ControlAddress, InputSignal> DecodeCm3(string slot, byte[] block)
    {
        if (block.Length != 0x380 || BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(0x31b)) != 0x81943344)
            throw new NotSupportedException("The CM3 profile format could not be verified. Use Input Configurator.");
        var result = new Dictionary<ControlAddress, InputSignal>();
        ReadOnlySpan<byte> hats = block.AsSpan(0x26e, 30);
        // The group type may be set to four- or eight-way. Its wired line numbers must match.
        if (hats[1..6].SequenceEqual(new byte[] { 4, 5, 7, 0, 0 }) &&
            hats[7..12].SequenceEqual(new byte[] { 9, 10, 11, 12, 13 }) &&
            hats[13..18].SequenceEqual(new byte[] { 17, 18, 19, 20, 21 }) &&
            hats[19..24].SequenceEqual(new byte[] { 25, 26, 27, 28, 29 }) &&
            hats[25..30].SequenceEqual(new byte[] { 30, 31, 32, 33, 34 }))
        {
            var sources = Enumerable.Range(0, 128).Where(button => block[0x1b + button] > 0)
                .ToLookup(button => block[0x1b + button]);
            foreach (var (control, line) in Cm3Buttons)
                if (sources[line].ToArray() is [var button] && block[0x9b + button] is Cm3Normal or Cm3Encoder or Cm3ClickOnPush)
                    result.Add(new(slot, control, "Mode 1"), InputSignal.Button(button + 1));
            for (int toggle = 1; toggle <= 4; toggle++)
            {
                // The two contacts are consecutive physical lines. A stock profile maps only the even contact.
                byte down = (byte)(39 + toggle * 2);
                byte up = (byte)(down + 1);
                AddTogglePosition($"t{toggle}-up", up, down);
                AddTogglePosition($"t{toggle}-down", down, up);
            }

            void AddTogglePosition(string control, byte line, byte opposite)
            {
                var address = new ControlAddress(slot, control, "Mode 1");
                if (sources[line].ToArray() is [var button] && block[0x9b + button] is Cm3Normal or Cm3ClickOnPush)
                    result.Add(address, InputSignal.Button(button + 1));
                else if (!sources[line].Any() && sources[opposite].ToArray() is [var paired])
                {
                    // A Click on Push pulse ends while the switch is still up, so its falling edge cannot identify Down.
                    if (block[0x9b + paired] == Cm3Normal)
                        result.Add(address, InputSignal.ButtonRelease(paired + 1));
                    else if (block[0x9b + paired] == Cm3ClickOnPush)
                        result.Add(address, InputSignal.ButtonOffPosition(paired + 1));
                }
            }
        }

        var axisInputs = new (string? Control, int Usage)[8];
        for (int index = 0; index < axisInputs.Length; index++)
        {
            ReadOnlySpan<byte> axis = block.AsSpan(0x11b + index * 19, 19);
            if (axis[0] is < 1 or > 8)
                continue;
            int sensor = axis[1] == 4 ? axis[2] : axis[1] == 0 && axis[15] == 0 ? axis[2] >> 4 : 0;
            // Sensor ports name the physical controls. The profile can assign each one any HID axis.
            string? control = sensor switch { 1 => "left-throttle", 2 => "right-throttle", 3 => "aux-axis", _ => null };
            if (axis[1] == 5)
                control = axis[2] switch { 0x12 => "slew-horizontal", 0x22 => "slew-vertical", 0x32 => "grip-slider", _ => null };
            axisInputs[index] = (control, axis[0]);
        }
        foreach (var (control, usage) in axisInputs.Where(item => item.Control is not null))
            if (axisInputs.Count(item => item.Control == control || item.Usage == usage) == 1)
                result.Add(new(slot, control!, "Mode 1"), InputSignal.Axis(usage));
        return result;
    }
}
