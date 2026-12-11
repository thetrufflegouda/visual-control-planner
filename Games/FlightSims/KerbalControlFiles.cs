using System.Globalization;
using System.IO;

namespace VisualControlsBinder.Games;

internal static class KerbalControlFiles
{
    public static string? FindBindings(string folder)
    {
        string path = Path.Combine(folder, "settings.cfg");
        return File.Exists(path) ? path : null;
    }

    internal static LearnedBinding? NativeBinding(ConfigNodeActionCatalog.Settings settings, BindingSampleInput input,
        string deviceName, int visibleDevices, bool standardAxisOrder)
    {
        // KSP stores the actual Unity device name and zero-based axis. Its button
        // bindings use Unity's one-based joystick number and zero-based button.
        if (!settings.Controls.ContainsKey("AXIS_PITCH") || !settings.Controls.ContainsKey("LAUNCH_STAGES"))
            return null;
        string? match = null;
        int deviceIndex = -1;
        foreach (string row in settings.Devices)
        {
            int separator = row.LastIndexOf(" = ", StringComparison.Ordinal);
            if (separator <= 0 || !int.TryParse(row.AsSpan(separator + 3), NumberStyles.None, CultureInfo.InvariantCulture, out int index))
                continue;
            string name = row[..separator];
            bool matches = input.VirtualDevice > 0
                ? name.Equals("vJoy Device", StringComparison.OrdinalIgnoreCase) ||
                  name.Equals("vJoy - Virtual Joystick", StringComparison.OrdinalIgnoreCase)
                : name.Equals(deviceName, StringComparison.OrdinalIgnoreCase);
            if (!matches)
                continue;
            if (match is not null || !LearnedGameBindings.ValidName(name))
                return null;
            match = name;
            deviceIndex = index;
        }
        if (match is null)
            return null;
        string table = LearnedGameBindings.DeviceTableId(settings);
        if (input.Kind == "axis" && standardAxisOrder)
            return new(input, table, false, match, (input.Number - 1).ToString(CultureInfo.InvariantCulture));
        if (input.Kind == "button" && input.Number is >= 1 and <= 20 && deviceIndex is >= 0 and < 8 &&
            visibleDevices == settings.Devices.Length && settings.Devices.Count(row =>
                row.EndsWith(" = " + deviceIndex.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)) == 1)
            return new(input, table, true, FormattableString.Invariant($"Joystick{deviceIndex + 1}Button{input.Number - 1}"), null);
        return null;
    }

    public static IReadOnlyList<GameAction> PlanningActions()
    {
        var actions = new List<GameAction>();
        Add("Flight", "Pitch Up", "Pitch Down", "Yaw Left", "Yaw Right", "Roll Left", "Roll Right", "Increase Throttle", "Decrease Throttle",
            "Full Throttle", "Cut Throttle", "Stage", "Toggle SAS", "Toggle RCS", "Toggle Landing Gear", "Brakes", "Toggle Lights", "Abort");
        Add("Translation", "Translate Forward", "Translate Backward", "Translate Left", "Translate Right", "Translate Up", "Translate Down");
        Add("View", "Toggle Map", "Change Camera Mode", "Next Vessel", "Previous Vessel");
        Add("Time", "Increase Time Warp", "Decrease Time Warp", "Quick Save", "Quick Load");
        Add("Action Groups", Enumerable.Range(1, 10).Select(number => $"Action Group {number}").ToArray());
        foreach (string axis in new[] { "Pitch", "Roll", "Yaw", "Throttle", "Wheel Steering", "Wheel Throttle" })
            actions.Add(new("Flight", $"Flight/{axis} Axis", "Flight", "", $"{axis} Axis", IsAxis: true));
        return actions;

        void Add(string group, params string[] names) =>
            actions.AddRange(names.Select(name => new GameAction(group, $"{group}/{name}", group, "", name)));
    }
}
