using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using VisualControlsBinder.Inputs;

namespace VisualControlsBinder.Runtime;

internal sealed record GremlinImportDevice(Guid InstanceId, string Name);

internal sealed record GremlinImportResult(RuntimeProfile Profile, IReadOnlyList<string> Notices);

internal static class GremlinPlanImporter
{
    public static IReadOnlyList<GremlinImportDevice> GetDevices(string path) => ReadDevices(Load(path));

    public static GremlinImportResult Read(string path, IReadOnlyDictionary<Guid, string> deviceSlots)
    {
        var root = Load(path);
        var deviceNames = ReadDeviceNames(root);
        var inputs = root.Element("inputs")!.Elements("input").ToArray();
        var library = IndexActions(root.Element("library")!);
        var modes = ReadModes(root, inputs);
        var configuredStartup = Value(root.Element("settings"), "startup-mode");
        string baseMode = modes.Any(mode => mode.Name == configuredStartup) ? configuredStartup
            : modes.Any(mode => mode.Name == "Default" && mode.Parent is null) ? "Default" : modes.First(mode => mode.Parent is null).Name;
        var routes = new List<RuntimeRoute>();
        var shifts = new List<RuntimeShift>();
        var notices = new List<string>();
        var missingDevices = new HashSet<Guid>();

        if (configuredStartup is not ("" or "Use Heuristic") && configuredStartup != baseMode)
            notices.Add($"Startup mode '{configuredStartup}' is unavailable. The imported plan starts in '{baseMode}'.");
        if (root.Element("scripts")?.HasElements == true)
            notices.Add("Gremlin scripts are unsupported and were skipped.");

        foreach (var input in inputs)
        {
            var configurations = input.Elements("action-configuration").ToArray();
            if (configurations.Length == 0)
                continue;
            string kind = Value(input, "input-type");
            string inputId = Value(input, "input-id");
            string mode = Value(input, "mode");
            if (mode.Length == 0)
                mode = baseMode;
            if (!Guid.TryParse(Value(input, "device-id"), out var id) || id == Guid.Empty)
            {
                notices.Add($"{mode}, {kind} {inputId}: invalid source device ID.");
                continue;
            }
            string deviceName = deviceNames.GetValueOrDefault(id, id.ToString("D"));
            string context = $"{deviceName}, {mode}, {kind} {inputId}";
            if (SourceToken(kind, inputId) is not { } token)
            {
                notices.Add($"{context}: unsupported source input.");
                continue;
            }
            if (!deviceSlots.TryGetValue(id, out var slot) || string.IsNullOrWhiteSpace(slot))
            {
                if (missingDevices.Add(id))
                    notices.Add($"{deviceName}: no VCP device slot selected. Its routes were skipped.");
                continue;
            }
            var source = new RuntimeSource(slot, token);
            foreach (var configuration in configurations)
            {
                string behavior = Value(configuration, "behavior");
                if (behavior.Length > 0 && behavior != kind)
                {
                    notices.Add($"{context}: Gremlin's '{behavior}' input conversion was skipped.");
                    continue;
                }
                if (!Resolve(library, Value(configuration, "root-action"), out var action) || ActionType(action) != "root")
                {
                    notices.Add($"{context}: missing root action.");
                    continue;
                }
                ReadSequence(action, library, source, kind, mode, modes, context, routes, shifts, notices);
            }
        }

        return new GremlinImportResult(new RuntimeProfile { BaseMode = baseMode, Modes = modes, Routes = routes, Shifts = shifts }, notices);
    }

    private static XElement Load(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        var root = XDocument.Load(reader).Root;
        if (root is null || root.Name != "profile" || (string?)root.Attribute("version") != "14" ||
            root.Element("inputs") is null || root.Element("library") is null)
            throw new InvalidDataException("Choose a Joystick Gremlin schema 14 XML profile, such as one saved by Gremlin 16.2.");
        return root;
    }

    private static IReadOnlyList<GremlinImportDevice> ReadDevices(XElement root)
    {
        var names = ReadDeviceNames(root);
        return root.Element("inputs")!.Elements("input")
            .Where(input => input.Element("action-configuration") is not null && SourceToken(Value(input, "input-type"), Value(input, "input-id")) is not null)
            .Select(input => Guid.TryParse(Value(input, "device-id"), out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).Distinct().Select(id => new GremlinImportDevice(id, names.GetValueOrDefault(id, id.ToString("D")))).ToArray();
    }

    private static Dictionary<Guid, string> ReadDeviceNames(XElement root)
    {
        var names = new Dictionary<Guid, string>();
        foreach (var device in root.Element("devices")?.Elements("device") ?? [])
        {
            string name = Value(device, "device-name");
            if (Guid.TryParse(Value(device, "device-id"), out var id) && id != Guid.Empty && name.Length > 0)
                names.TryAdd(id, name);
        }
        return names;
    }

    private static Dictionary<Guid, XElement> IndexActions(XElement library)
    {
        var actions = new Dictionary<Guid, XElement>();
        foreach (var action in library.Elements("action"))
            if (Guid.TryParse((string?)action.Attribute("id"), out var id) && !actions.TryAdd(id, action))
                throw new InvalidDataException($"The Gremlin profile repeats action ID '{id}'.");
        return actions;
    }

    private static IReadOnlyList<RuntimeMode> ReadModes(XElement root, IReadOnlyList<XElement> inputs)
    {
        var modes = root.Element("modes")?.Elements("mode")
            .Select(element => new RuntimeMode(element.Value.Trim(), ((string?)element.Attribute("parent"))?.Trim() is { Length: > 0 } parent ? parent : null))
            .Where(mode => mode.Name.Length > 0).ToDictionary(mode => mode.Name, StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
        foreach (var name in inputs.Select(input => Value(input, "mode")).Where(name => name.Length > 0))
            modes.TryAdd(name, new RuntimeMode(name));
        if (modes.Count == 0)
            modes.Add("Default", new RuntimeMode("Default"));
        foreach (var mode in modes.Values)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { mode.Name };
            for (string? parent = mode.Parent; parent is not null;)
            {
                if (!seen.Add(parent) || !modes.TryGetValue(parent, out var ancestor))
                    throw new InvalidDataException($"The Gremlin mode '{mode.Name}' has invalid inheritance.");
                parent = ancestor.Parent;
            }
        }
        return modes.Values.ToArray();
    }

    private static string? SourceToken(string kind, string inputId)
    {
        if (!int.TryParse(inputId, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            return null;
        return (kind, index) switch
        {
            ("axis", >= 1 and <= 8) => InputSignal.Axis(index).Token,
            ("button", >= 1 and <= 128) => InputSignal.Button(index).Token,
            ("hat", >= 1 and <= 4) => $"hat{index}",
            _ => null
        };
    }

    private static void ReadSequence(XElement root, Dictionary<Guid, XElement> library, RuntimeSource source, string kind, string mode,
        IReadOnlyList<RuntimeMode> modes, string context, List<RuntimeRoute> routes, List<RuntimeShift> shifts, List<string> notices)
    {
        RuntimeAxisCurve? curve = null;
        foreach (var reference in root.Element("actions")?.Elements("action-id") ?? [])
        {
            if (!Resolve(library, reference.Value, out var action))
            {
                notices.Add($"{context}: the sequence stops at a missing action.");
                return;
            }
            string type = ActionType(action);
            switch (type)
            {
                case "description":
                    break;
                case "response-curve" when kind == "axis" && curve is null && TryCurve(action, out curve):
                    break;
                case "map-to-vjoy" when ReadVJoyRoute(action, source, kind, curve, mode) is { } vjoy:
                    routes.Add(vjoy);
                    break;
                case "map-to-keyboard" when kind == "button" && ReadKeyboardRoute(action, source, mode) is { } keyboard:
                    routes.Add(keyboard);
                    break;
                case "change-mode" when kind == "button" && ReadShift(action, source, mode, modes) is { } shift:
                    if (shifts.Any(item => item.Source == shift.Source && item.SourceMode == shift.SourceMode))
                        notices.Add($"{context}: only the first mode switch was imported.");
                    else
                        shifts.Add(shift);
                    break;
                default:
                    notices.Add($"{context}: the sequence stops at an unsupported '{type}' action or setting.");
                    return;
            }
        }
    }

    private static RuntimeRoute? ReadVJoyRoute(XElement action, RuntimeSource source, string kind, RuntimeAxisCurve? curve, string mode)
    {
        if (Property(action, "activation-mode") is not (null or "both") || Property(action, "vjoy-input-type") != kind ||
            !int.TryParse(Property(action, "vjoy-device-id"), out int device) || device is < 1 or > 16 ||
            !int.TryParse(Property(action, "vjoy-input-id"), out int index) || index < 1)
            return null;
        switch (kind)
        {
            case "axis" when index <= 8:
                var output = new RuntimeOutput(device, RuntimeOutputKind.Axis, index);
                return Property(action, "axis-mode") switch
                {
                    null or "absolute" => new RuntimeRoute(source, RuntimeRouteKind.PassThrough, output) { Mode = mode, Curve = curve },
                    // Gremlin applies 1/1000 of its scale every 10 ms. VCP rates are axis units per second.
                    "relative" when TryNumber(Property(action, "axis-scaling"), out var scaling) && scaling is >= 0 and <= 1000 =>
                        new RuntimeRoute(source, RuntimeRouteKind.RelativeAxis, output) { Mode = mode, Curve = curve, Rate = scaling / 10 },
                    _ => null
                };
            case "button" when index <= 128 && Property(action, "button-inverted")?.ToLowerInvariant() is null or "false":
                return new RuntimeRoute(source, RuntimeRouteKind.PassThrough, new RuntimeOutput(device, RuntimeOutputKind.Button, index)) { Mode = mode };
            case "hat" when index <= 4:
                return new RuntimeRoute(source, RuntimeRouteKind.PassThrough, new RuntimeOutput(device, RuntimeOutputKind.Hat, index)) { Mode = mode };
            default:
                return null;
        }
    }

    private static RuntimeRoute? ReadKeyboardRoute(XElement action, RuntimeSource source, string mode)
    {
        if (Property(action, "activation-mode") is not (null or "both"))
            return null;
        var keys = new List<RuntimeKey>();
        foreach (var input in action.Elements("input"))
        {
            if (!int.TryParse(Property(input, "scan-code"), out int code) || code is < 1 or > 127 ||
                !bool.TryParse(Property(input, "is-extended"), out var extended))
                return null;
            keys.Add(new RuntimeKey(code, extended));
        }
        return keys.Count is > 0 and <= 16 ? new RuntimeRoute(source, RuntimeRouteKind.PassThrough,
            new RuntimeOutput(0, RuntimeOutputKind.Keyboard, 0) { Keys = keys }) { Mode = mode } : null;
    }

    private static RuntimeShift? ReadShift(XElement action, RuntimeSource source, string mode, IReadOnlyList<RuntimeMode> modes)
    {
        if (Property(action, "activation-mode") is not (null or "press") ||
            Property(action.Element("target-mode"), "name") is not { Length: > 0 } target || !modes.Any(item => item.Name == target))
            return null;
        return Property(action, "change-type") switch
        {
            "Temporary" => new RuntimeShift(source, target, RuntimeShiftKind.Hold) { SourceMode = mode },
            "Switch" => new RuntimeShift(source, target, RuntimeShiftKind.Switch) { SourceMode = mode },
            _ => null
        };
    }

    private static bool TryCurve(XElement action, out RuntimeAxisCurve curve)
    {
        curve = null!;
        RuntimeCurveKind? kind = Property(action, "curve-type") switch
        {
            "PiecewiseLinear" => RuntimeCurveKind.Linear,
            "CubicSpline" => RuntimeCurveKind.CubicSpline,
            "CubicBezierSpline" => RuntimeCurveKind.CubicBezier,
            _ => null
        };
        var deadzone = action.Element("deadzone");
        if (kind is null || !TryNumber(Property(deadzone, "low"), out var minimum) ||
            !TryNumber(Property(deadzone, "center-low"), out var lower) || !TryNumber(Property(deadzone, "center-high"), out var upper) ||
            !TryNumber(Property(deadzone, "high"), out var maximum) || minimum is < -1 or > 0 || lower < minimum || lower > 0 ||
            upper < 0 || upper > maximum || maximum > 1)
            return false;
        var points = new List<RuntimeCurvePoint>();
        foreach (var property in action.Element("control-points")?.Elements("property") ?? [])
        {
            var coordinates = Value(property, "value").Split(',');
            if (Value(property, "name") != "point" || coordinates.Length != 2 ||
                !TryNumber(coordinates[0], out var x) || !TryNumber(coordinates[1], out var y))
                return false;
            points.Add(new RuntimeCurvePoint(x, y));
        }
        if (points.Count < 2)
            return false;
        var candidate = new RuntimeAxisCurve { Kind = kind.Value, Points = points, Minimum = minimum, LowerDeadzone = lower, UpperDeadzone = upper, Maximum = maximum };
        try
        {
            _ = new RuntimeAxisTransfer(candidate);
            curve = candidate;
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static bool Resolve(Dictionary<Guid, XElement> library, string text, out XElement action)
    {
        action = null!;
        if (!Guid.TryParse(text, out var id) || !library.TryGetValue(id, out var match))
            return false;
        action = match;
        return true;
    }

    private static string ActionType(XElement action) => (string?)action.Attribute("type") ?? "unknown";

    private static string Value(XElement? node, string name) => node?.Element(name)?.Value.Trim() ?? "";

    private static string? Property(XElement? node, string name) => node?.Elements("property")
        .FirstOrDefault(property => Value(property, "name") == name)?.Element("value")?.Value.Trim();

    private static bool TryNumber(string? text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
}
