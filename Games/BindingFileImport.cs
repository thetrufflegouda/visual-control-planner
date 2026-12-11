using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.VisualBasic.FileIO;

namespace VisualControlsBinder.Games;

internal sealed record BindingFileImport(
    IReadOnlyList<GameAction> Actions, IReadOnlyList<BindingImportTable> Tables, bool NeedsActionNames = false)
{
    public bool IsRewired { get; init; }
    public IReadOnlyList<RewiredSavedBinding> RewiredBindings { get; init; } = [];
    public ActionNameLookup? ActionNames { get; init; }
    public string? ResolvedGameExecutable { get; init; }
    private const int MaxBytes = 16 * 1024 * 1024;
    private const int MaxRows = 20_000;
    private static readonly EncoderFallback EncodeStrict = EncoderFallback.ExceptionFallback;
    private static readonly DecoderFallback DecodeStrict = DecoderFallback.ExceptionFallback;

    public static BindingFileImport Read(string path, bool includeGuided = true)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MaxBytes)
            throw new InvalidDataException("Choose a binding file between 1 byte and 16 MB.");
        using var textReader = new StreamReader(stream, Encoding.GetEncoding(65001, EncodeStrict, DecodeStrict),
            detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        string text;
        try { text = textReader.ReadToEnd(); }
        catch (DecoderFallbackException)
        { throw new InvalidDataException("This file uses an unrecognized binary format. Choose a game binding export or action list."); }
        var projectActions = ProjectInputActions.Read(path, text);
        if (projectActions.Count != 0)
            return new(projectActions, []);
        var start = text.AsSpan().TrimStart();
        try
        {
            if (start.StartsWith("{") || start.StartsWith("[") || start.StartsWith("\"{") || start.StartsWith("\" {"))
            {
                using var json = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 });
                var root = json.RootElement;
                if (RewiredControls(root) is { } rewired)
                    return rewired;
                var overrides = UnityInputOverrides.Read(root);
                if (overrides.Count > 0)
                    return new(overrides, []);
                var actions = DiscoveredGameCatalog.ReadActions(root);
                if (actions.Count > 0 && (!includeGuided || actions.All(action => action.Name != action.Id)))
                    return new(actions, []);
                var result = FromTables(includeGuided ? JsonTables(root) : [], actions);
                return actions.Count > 0 && !result.NeedsActionNames ? new(actions, []) : result;
            }
            if (start.StartsWith("<"))
            {
                stream.Position = 0;
                var root = DiscoveredGameCatalog.ReadXmlDocument(stream).Root!;
                var actions = EliteDangerousProfile.ReadActions(root);
                if (actions.Count == 0)
                    actions = DiscoveredGameCatalog.ReadActions(root);
                if (actions.Count > 0 && (!includeGuided || actions.All(action => action.Name != action.Id)))
                    return new(actions, []);
                var result = FromTables(includeGuided ? XmlTables(root) : [], actions);
                return actions.Count > 0 && !result.NeedsActionNames ? new(actions, []) : result;
            }
            if (Regex.IsMatch(text, @"(?m)^\s*(?:content|controls)\s*\{") &&
                Regex.IsMatch(text, @"\bversion\s*:\s*i\s*=\s*5\b"))
                return new(WarThunderGame.ReadSavedActions(WarThunderProfile.Load(path)), []);
        }
        catch (JsonException error) { throw new InvalidDataException("The game binding JSON could not be read.", error); }
        catch (XmlException error) { throw new InvalidDataException("The game binding XML could not be read.", error); }

        var configActions = ConfigNodeActionCatalog.Read(text);
        if (configActions.Count > 0)
            return new(configActions, []);
        if (!includeGuided)
            return new([], []);
        if (ReadDelimited(text) is { } table)
            return FromTables([table]);
        if (Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase) &&
            text.All(character => !char.IsControl(character) || character is '\r' or '\n' or '\t'))
            return new(text.Split('\n').Select(line => line.Trim()).Where(line => line.Length is > 0 and <= 512)
                .Take(MaxRows).Select(line => new GameAction("Custom", line, "Controls", "", line)).ToArray(), []);
        return new([], []);
    }

    private static BindingFileImport FromTables(IReadOnlyList<BindingImportTable> tables, IReadOnlyList<GameAction>? known = null)
    {
        var unnamed = tables.Select(table => table.UnnamedActionRows()).OfType<BindingImportTable>().Take(2).ToArray();
        if (unnamed.Length != 1)
            return new([], tables);
        var names = (known ?? []).Where(action => action.Name != action.Id).Concat(tables.SelectMany(table => table.ReadNamedActions()))
            .Distinct().ToArray();
        return new(names, unnamed, NeedsActionNames: true);
    }

    private static BindingFileImport? RewiredControls(JsonElement root)
    {
        if (RewiredBindingStorage.FindMapping(root) is not { } path)
            return null;
        var controls = root;
        foreach (string segment in path)
            controls = controls.GetProperty(segment);

        var rows = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var slots = new HashSet<RewiredSavedBinding>();
        foreach (var property in controls.EnumerateObject())
        {
            if (!RewiredBindingStorage.IsControllerMap(property.Name) ||
                property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not { } xml)
                continue;
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxBytes
            });
            var map = XDocument.Load(reader).Root;
            if (map is null)
                continue;
            bool hasCategory = int.TryParse(RewiredBindingStorage.Setting(property.Name, "categoryId") ?? map.Element(map.Name.Namespace + "categoryId")?.Value,
                NumberStyles.None, CultureInfo.InvariantCulture, out int category);
            foreach (var binding in map.Elements().Where(section => section.Name.LocalName is "axisMaps" or "buttonMaps")
                .SelectMany(section => section.Elements()))
            {
                XNamespace ns = binding.Name.Namespace;
                if (!int.TryParse(binding.Element(ns + "actionId")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int id))
                    continue;
                string key = id.ToString(CultureInfo.InvariantCulture);
                if (!rows.TryGetValue(key, out var row))
                    rows.Add(key, row = new(StringComparer.Ordinal) { ["Action ID"] = key, ["Input"] = "" });
                bool axis = binding.Parent?.Name.LocalName == "axisMaps";
                string type = axis ? "Axis" : "Button";
                if (hasCategory && int.TryParse(binding.Element(ns + "axisRange")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int range) &&
                    int.TryParse(binding.Element(ns + "axisContribution")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int contribution))
                    slots.Add(new(id, category, axis, range, contribution));
                if (row.GetValueOrDefault("Type") != "Axis")
                    row["Type"] = type;
                string? code = binding.Element(ns + "keyboardKeyCode")?.Value;
                bool keyboard = property.Name.Contains("controllerMapType=KeyboardMap", StringComparison.Ordinal);
                string input = keyboard && code is not null && code != "0" ? $"Keyboard {code}" :
                    $"{type} element {binding.Element(ns + "elementIdentifierId")?.Value}";
                if (!row["Input"].Split(" · ").Contains(input, StringComparer.Ordinal) && row["Input"].Length < 180)
                    row["Input"] = row["Input"].Length == 0 ? input : $"{row["Input"]} · {input}";
                if (rows.Count >= MaxRows)
                    throw new InvalidDataException("The binding file has too many action IDs.");
            }
        }
        return new([], rows.Count == 0 ? [] : [new BindingImportTable("Rewired controller maps", "rewired",
            rows.Values.OrderBy(row => int.Parse(row["Action ID"], CultureInfo.InvariantCulture)).ToArray())], NeedsActionNames: rows.Count > 0)
            { IsRewired = true, RewiredBindings = slots.ToArray() };
    }

    private static IReadOnlyList<BindingImportTable> JsonTables(JsonElement root)
    {
        var tables = new List<BindingImportTable>();
        Visit(root, "$", 0);
        return tables;

        void Visit(JsonElement element, string path, int depth)
        {
            if (tables.Count >= 64 || depth > 12)
                return;
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject().Where(property =>
                    property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array))
                    Visit(property.Value, $"{path}/{property.Name}", depth + 1);
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                var records = element.EnumerateArray().Where(row => row.ValueKind == JsonValueKind.Object).Take(MaxRows + 1).ToArray();
                if (records.Length > MaxRows)
                    throw new InvalidDataException("The selected action table exceeds 20,000 rows.");
                if (records.Length == 0)
                    return;
                var rows = records.Select(row =>
                {
                    var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                    Flatten(row, "", fields, 0);
                    return fields;
                }).Where(row => row.Count > 0).ToArray();
                if (rows.Length > 0)
                    tables.Add(new(path, "json", rows));
                Visit(records[0], $"{path}[]", depth + 1);
            }
        }

        static void Flatten(JsonElement element, string prefix, Dictionary<string, string> fields, int depth)
        {
            foreach (var property in element.EnumerateObject().Take(128))
            {
                string field = prefix + property.Name;
                if (property.Value.ValueKind == JsonValueKind.Object && depth < 3)
                    Flatten(property.Value, field + ".", fields, depth + 1);
                else if (property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                    AddField(fields, field, property.Value.ToString());
            }
        }
    }

    private static IReadOnlyList<BindingImportTable> XmlTables(XElement root)
    {
        var groups = root.DescendantsAndSelf().Where(element =>
                element.HasAttributes || element.Elements().Any(child => !child.HasElements))
            .GroupBy(element => string.Join('/', element.AncestorsAndSelf().Reverse().Select(parent => parent.Name.LocalName)));
        return groups.Where(group => group.Skip(1).Any()).Take(64).Select(group =>
        {
            if (group.Count() > MaxRows)
                throw new InvalidDataException("The selected action table exceeds 20,000 rows.");
            var rows = group.Select(row =>
            {
                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var attribute in row.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration))
                    AddField(fields, "@" + attribute.Name.LocalName, attribute.Value);
                foreach (var field in row.Elements().Where(field => !field.HasElements))
                    AddField(fields, field.Name.LocalName, field.Value);
                return fields;
            }).Where(row => row.Count > 0).ToArray();
            return new BindingImportTable(group.Key, "xml", rows);
        }).Where(table => table.Rows.Count > 0).ToArray();
    }

    private static BindingImportTable? ReadDelimited(string text)
    {
        int newline = text.IndexOf('\n');
        if (newline < 0 || newline > 4096)
            return null;
        string headerLine = text[..newline];
        string delimiter = headerLine.Contains('\t') ? "\t" : headerLine.Contains(',') ? "," : "";
        if (delimiter.Length == 0)
            return null;
        using var reader = new TextFieldParser(new StringReader(text)) { HasFieldsEnclosedInQuotes = true };
        reader.SetDelimiters(delimiter);
        try
        {
            var headers = reader.ReadFields();
            if (headers is not { Length: >= 2 and <= 64 } || headers.Any(name => name.Length == 0) ||
                headers.Distinct(StringComparer.Ordinal).Count() != headers.Length)
                return null;
            var rows = new List<Dictionary<string, string>>();
            while (!reader.EndOfData && reader.ReadFields() is { } values)
            {
                if (values.Length != headers.Length)
                    return null;
                if (rows.Count == MaxRows)
                    throw new InvalidDataException("The selected action table exceeds 20,000 rows.");
                var row = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int index = 0; index < headers.Length; index++)
                    AddField(row, headers[index], values[index]);
                rows.Add(row);
            }
            return rows.Count == 0 ? null : new BindingImportTable("Rows", delimiter == "," ? "csv" : "tsv", rows);
        }
        catch (MalformedLineException) { return null; }
    }

    private static void AddField(Dictionary<string, string> row, string field, string text)
    {
        if (row.Count < 128 && field.Length is > 0 and <= 180 && text.Length <= 512)
            row.TryAdd(field, text.Trim());
    }
}
