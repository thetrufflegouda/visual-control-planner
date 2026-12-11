using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace VisualControlsBinder.Games;

public enum WarThunderAxisButtonRole { Minimum, Maximum, Reset, Enable }

public static class WarThunderAxisButtons
{
    public const string Map = "axis_buttons";

    public static string Id(string axisId, WarThunderAxisButtonRole role) =>
        $"{RequireAxisId(axisId)}:{role switch
        {
            WarThunderAxisButtonRole.Minimum => "minimum",
            WarThunderAxisButtonRole.Maximum => "maximum",
            WarThunderAxisButtonRole.Reset => "reset",
            WarThunderAxisButtonRole.Enable => "enable",
            _ => throw new ArgumentOutOfRangeException(nameof(role))
        }}";

    public static bool TryParse(string id, out string axisId, out WarThunderAxisButtonRole role)
    {
        int delimiter = id.LastIndexOf(':');
        axisId = delimiter < 0 ? "" : id[..delimiter];
        WarThunderAxisButtonRole? parsed = delimiter < 0 ? null : id[(delimiter + 1)..] switch
        {
            "minimum" => WarThunderAxisButtonRole.Minimum,
            "maximum" => WarThunderAxisButtonRole.Maximum,
            "reset" => WarThunderAxisButtonRole.Reset,
            "enable" => WarThunderAxisButtonRole.Enable,
            _ => null
        };
        role = parsed.GetValueOrDefault();
        return parsed.HasValue && IsAxisId(axisId);
    }

    // Enable uses the axis ID itself and requires catalog or profile context to recognize.
    public static bool TryParseNativeId(string id, out string axisId, out WarThunderAxisButtonRole role)
    {
        int delimiter = id.LastIndexOf('_');
        axisId = delimiter < 0 ? "" : id[..delimiter];
        WarThunderAxisButtonRole? parsed = delimiter < 0 ? null : id[(delimiter + 1)..] switch
        {
            "rangeMin" => WarThunderAxisButtonRole.Minimum,
            "rangeMax" => WarThunderAxisButtonRole.Maximum,
            "rangeSet" => WarThunderAxisButtonRole.Reset,
            _ => null
        };
        role = parsed.GetValueOrDefault();
        return parsed.HasValue && IsAxisId(axisId);
    }

    internal static string NativeId(string axisId, WarThunderAxisButtonRole role) => RequireAxisId(axisId) + (role switch
    {
        WarThunderAxisButtonRole.Minimum => "_rangeMin",
        WarThunderAxisButtonRole.Maximum => "_rangeMax",
        WarThunderAxisButtonRole.Reset => "_rangeSet",
        WarThunderAxisButtonRole.Enable => "",
        _ => throw new ArgumentOutOfRangeException(nameof(role))
    });

    private static string RequireAxisId(string axisId) => IsAxisId(axisId) ? axisId :
        throw new ArgumentException("Choose a valid War Thunder axis.", nameof(axisId));

    private static bool IsAxisId(string id) => id.Length > 0 && id.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
}

public sealed record WarThunderAxisSettings(bool? Relative = null, bool? Invert = null, double? RelativeStep = null,
    double? RelativeSensitivity = null, double? DeadZone = null, double? Multiplier = null,
    double? Nonlinearity = null, double? Correction = null, bool? KeepValueWhenDisabled = null);

public sealed partial class WarThunderProfile
{
    public WarThunderAxisSettings ReadAxisSettings(string axisId)
    {
        var (code, _, _, axis) = FindAxisSettings(axisId);
        return axis is null ? new WarThunderAxisSettings() : ReadAxisSettings(ReadAxisFields(code, axis));
    }

    public bool ApplyAxisSettings(string axisId, WarThunderAxisSettings settings)
    {
        var (code, controls, axes, axis) = FindAxisSettings(axisId);
        var fields = axis is null ? new Dictionary<string, Match>(StringComparer.Ordinal) : ReadAxisFields(code, axis);
        var previous = FormatSettings(ReadAxisSettings(fields));
        var requested = FormatSettings(settings);
        var edits = new List<(int Index, int Length, string Content)>();
        var additional = new List<string>();

        for (int i = 0; i < requested.Length; i++)
        {
            var (name, type, value) = requested[i];
            if (previous[i].Value == value)
                continue;
            if (!fields.TryGetValue(name, out var existing))
                additional.Add($"{name}:{type}={value}");
            else if (value is null)
            {
                int end = existing.Index + existing.Length;
                int separator = end;
                while (separator < text.Length && text[separator] is ' ' or '\t')
                    separator++;
                if (separator < text.Length && text[separator] is ';' or ',')
                    end = separator + 1;
                edits.Add((existing.Index, end - existing.Index, ""));
            }
            else
            {
                var valueSpan = existing.Groups["value"];
                edits.Add((valueSpan.Index, valueSpan.Length, value));
                var typeSpan = existing.Groups["type"];
                if (typeSpan.Value != type)
                    edits.Add((typeSpan.Index, typeSpan.Length, type));
            }
        }

        if (additional.Count > 0)
        {
            IReadOnlyList<string> lines = additional;
            if (axis is null)
                lines = WrapLines(axisId, lines);
            if (axes is null)
                lines = WrapLines("axes", lines);
            edits.Add(PlanAxisInsertion(axis ?? axes ?? controls, lines));
        }
        if (edits.Count == 0)
            return false;

        var updated = new StringBuilder(text);
        foreach (var (index, length, content) in edits.OrderByDescending(edit => edit.Index))
            updated.Remove(index, length).Insert(index, content);
        text = updated.ToString();
        return true;
    }

    private (string Code, Block Controls, Block? Axes, Block? Axis) FindAxisSettings(string axisId)
    {
        if (!ValidId().IsMatch(axisId))
            throw new ArgumentException("Choose a valid War Thunder axis.", nameof(axisId));
        var (code, sections) = ReadSections(out var controls, out _);
        var axes = sections.GetValueOrDefault("axes");
        var entries = axes is null ? [] : Blocks(code, axes.Open + 1, axes.Close)
            .Where(block => block.Name == axisId).Take(2).ToArray();
        if (entries.Length > 1)
            throw new InvalidDataException($"{axisId} has multiple axis blocks. Choose a profile with one axis definition.");
        return (code, controls, axes, entries.FirstOrDefault());
    }

    private static Dictionary<string, Match> ReadAxisFields(string code, Block axis)
    {
        var fields = new Dictionary<string, Match>(StringComparer.Ordinal);
        int position = axis.Open + 1;
        // Settings are immediate axis fields. Word-for-word unknown subblocks stay outside edits.
        foreach (var child in Blocks(code, position, axis.Close))
        {
            ReadFields(position, child.Start);
            position = child.Close + 1;
        }
        ReadFields(position, axis.Close);
        return fields;

        void ReadFields(int start, int end)
        {
            for (var match = AxisSettingField().Match(code, start, end - start); match.Success; match = match.NextMatch())
                if (!fields.TryAdd(match.Groups["name"].Value, match))
                    throw new InvalidDataException($"{axis.Name} has duplicate War Thunder axis settings.");
        }
    }

    private static WarThunderAxisSettings ReadAxisSettings(IReadOnlyDictionary<string, Match> fields)
    {
        return new WarThunderAxisSettings(ReadBool("relative"), ReadBool("inverse"), ReadReal("relStep"),
            ReadReal("relSens"), ReadReal("innerDeadzone"), ReadReal("kMul"), ReadReal("nonlinearity"), ReadReal("kAdd"),
            ReadBool("keepDisabledValue"));

        bool? ReadBool(string key) => !fields.TryGetValue(key, out var match) ? null :
            (match.Groups["type"].Value, match.Groups["value"].Value) switch
            {
                ("b", "yes") => true,
                ("b", "no") => false,
                _ => throw BadSetting(key)
            };

        double? ReadReal(string key)
        {
            if (!fields.TryGetValue(key, out var match))
                return null;
            string value = match.Groups["value"].Value;
            return match.Groups["type"].Value switch
            {
                "i" when int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number) => number,
                "r" when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) => number,
                _ => throw BadSetting(key)
            };
        }

        static InvalidDataException BadSetting(string key) => new($"The War Thunder axis has an invalid {key} value. Save the axis again in the game before editing it.");
    }

    private static (string Name, string Type, string? Value)[] FormatSettings(WarThunderAxisSettings values) =>
    [
        ("relative", "b", FormatBool(values.Relative)),
        ("inverse", "b", FormatBool(values.Invert)),
        ("relStep", "r", FormatReal(values.RelativeStep)),
        ("relSens", "r", FormatReal(values.RelativeSensitivity)),
        ("innerDeadzone", "r", FormatReal(values.DeadZone)),
        ("kMul", "r", FormatReal(values.Multiplier)),
        ("nonlinearity", "r", FormatReal(values.Nonlinearity)),
        ("kAdd", "r", FormatReal(values.Correction)),
        ("keepDisabledValue", "b", FormatBool(values.KeepValueWhenDisabled))
    ];

    private static string? FormatBool(bool? value) => value switch { true => "yes", false => "no", null => null };

    private static string? FormatReal(double? value) => value is null ? null : double.IsFinite(value.Value)
        ? value.Value.ToString("R", CultureInfo.InvariantCulture)
        : throw new ArgumentException("Choose a finite number for the War Thunder axis setting.");

    private static string[] WrapLines(string name, IReadOnlyList<string> lines) =>
        [$"{name}{{", .. lines.Select(line => "  " + line), "}"];

    private (int Index, int Length, string Content) PlanAxisInsertion(Block parent, IReadOnlyList<string> lines)
    {
        int lineStart = text.LastIndexOf('\n', parent.Close - 1) + 1;
        bool closingLine = text.AsSpan(lineStart, parent.Close - lineStart).Trim().IsEmpty;
        string indent = closingLine ? text[lineStart..parent.Close] :
            new string(' ', (IsMachineProfile ? 2 : 0) + (parent.Name == "controls" ? 0 : parent.Name == "axes" ? 2 : 4));
        string body = string.Join(newLine, lines.Select(line => indent + "  " + line));
        return closingLine ? (lineStart, 0, body + newLine) : (parent.Close, 0, newLine + body + newLine + indent);
    }

    [GeneratedRegex(@"(?<![\w.-])(?<name>relative|inverse|relStep|relSens|innerDeadzone|kMul|nonlinearity|kAdd|keepDisabledValue)\s*:\s*(?<type>[a-zA-Z0-9]+)?\s*(?:=\s*(?<value>[^\s;{},:=]+))?")]
    private static partial Regex AxisSettingField();
}
