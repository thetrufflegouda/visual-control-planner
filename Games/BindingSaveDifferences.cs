using System.IO;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace VisualControlsBinder.Games;

internal static class BindingSaveDifferences
{
    public static string[] Describe(BindingSaveSample before, BindingSaveSample after)
    {
        if (before.IsText && after.IsText)
            return Describe(before.Text, after.Text);
        var changes = new List<string> { $"File size · {before.Bytes.Length:N0} → {after.Bytes.Length:N0} bytes" };
        int length = Math.Min(before.Bytes.Length, after.Bytes.Length);
        for (int index = 0; index < length && changes.Count <= 40; index++)
        {
            if (before.Bytes[index] == after.Bytes[index])
                continue;
            int start = index;
            while (index + 1 < length && before.Bytes[index + 1] != after.Bytes[index + 1])
                index++;
            changes.Add($"Offset 0x{start:X} · {index - start + 1:N0} changed byte(s)");
        }
        return changes.ToArray();
    }

    public static string[] Describe(string before, string after)
    {
        var oldFields = ReadFields(before);
        var newFields = ReadFields(after);
        if (oldFields.Count == 0 || newFields.Count == 0)
            return ["No comparable settings could be read from these saves."];
        var changes = oldFields.Keys.Union(newFields.Keys).Where(key => oldFields.GetValueOrDefault(key) != newFields.GetValueOrDefault(key))
            .Take(41).Select(key => $"{Trim(key)} · {Trim(oldFields.GetValueOrDefault(key))} → {Trim(newFields.GetValueOrDefault(key))}").ToArray();
        return changes.Length == 0 ? ["No differences in the settings that VCP could read."] : changes.Length > 40 ?
            [.. changes.Take(40), "More differences are present in the files."] : changes;
    }

    private static Dictionary<string, string> ReadFields(string text)
    {
        const int maxFields = 40_000;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var start = text.AsSpan().TrimStart();
        try
        {
            if (start.StartsWith("{") || start.StartsWith("[") || start.StartsWith("\"{"))
            {
                using var json = JsonDocument.Parse(text);
                if (json.RootElement.ValueKind == JsonValueKind.String && json.RootElement.GetString() is { } payload)
                {
                    using var nested = JsonDocument.Parse(payload);
                    WalkJson(nested.RootElement, "");
                }
                else
                    WalkJson(json.RootElement, "");
                return fields;
            }
            if (start.StartsWith("<"))
            {
                using var source = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
                if (DiscoveredGameCatalog.ReadXmlDocument(source).Root is { } root)
                    WalkXml(root, $"/{root.Name}");
                return fields;
            }
        }
        catch (Exception error) when (error is JsonException or XmlException or InvalidDataException) { fields.Clear(); }

        using var reader = new StringReader(text);
        int line = 0;
        while (fields.Count < maxFields && reader.ReadLine() is { } value)
            fields.Add($"Line {++line}", value);
        return fields;

        void WalkJson(JsonElement value, string path)
        {
            if (fields.Count >= maxFields)
                return;
            if (value.ValueKind == JsonValueKind.Object)
                foreach (var member in value.EnumerateObject())
                    WalkJson(member.Value, $"{path}/{member.Name.Replace("~", "~0").Replace("/", "~1")}");
            else if (value.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (var member in value.EnumerateArray())
                    WalkJson(member, $"{path}/{index++}");
            }
            else
                fields[path] = value.GetRawText();
        }

        void WalkXml(XElement element, string path)
        {
            if (fields.Count >= maxFields)
                return;
            foreach (var attribute in element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration))
                fields[$"{path}/@{attribute.Name}"] = attribute.Value;
            if (!element.HasElements)
                fields[path] = element.Value;
            foreach (var children in element.Elements().GroupBy(child => child.Name))
            {
                int index = 0;
                foreach (var child in children)
                    WalkXml(child, $"{path}/{child.Name}[{++index}]");
            }
        }
    }

    private static string Trim(string? value) => value is null ? "(absent)" : value.Length > 140 ? value[..140] + "…" : value;
}
