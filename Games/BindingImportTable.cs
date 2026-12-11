using System.Security.Cryptography;
using System.Text;

namespace VisualControlsBinder.Games;

internal sealed record BindingImportFields(string Name, string? Category = null, string? Type = null, string? Binding = null);

internal sealed class BindingImportTable(string path, string kind, IReadOnlyList<Dictionary<string, string>> rows)
{
    public string Path { get; } = path;
    public IReadOnlyList<Dictionary<string, string>> Rows { get; } = rows;
    public IReadOnlyList<string> Fields { get; } = rows.SelectMany(row => row.Keys).Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal).ToArray();

    public string LayoutKey => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join("\u001f", new[] { "1", kind, Path }.Concat(Fields)))));

    public BindingImportFields GuessFields() => new(
        Find("actionname", "displayname", "name", "command", "label", "action") ?? "",
        Find("category", "group", "context", "section"), Find("isaxis", "type", "inputtype", "kind"),
        Find("binding", "input", "key", "binding.key", "button", "axis"));

    public bool Fits(BindingImportFields fields) => Fields.Contains(fields.Name) &&
        new[] { fields.Category, fields.Type, fields.Binding }.All(field => field is null || Fields.Contains(field));

    public IEnumerable<GameAction> ReadNamedActions()
    {
        var fields = GuessFields();
        string? idField = ActionIdField();
        if (idField is null || fields.Name.Length == 0 || idField == fields.Name)
            yield break;
        foreach (var row in Rows)
        {
            if (row.GetValueOrDefault(idField) is not { Length: > 0 } id ||
                row.GetValueOrDefault(fields.Name) is not { Length: > 0 } label || id == label ||
                id.Any(char.IsControl) || label.Any(char.IsControl))
                continue;
            string category = fields.Category is { } categoryField ? row.GetValueOrDefault(categoryField, "Controls") : "Controls";
            string type = fields.Type is { } typeField ? row.GetValueOrDefault(typeField, "") : "";
            yield return new GameAction("Import", id, category, "", label, IsAxis(type));
        }
    }

    public BindingImportTable? UnnamedActionRows()
    {
        var fields = GuessFields();
        string? id = ActionIdField();
        if (id is null || fields.Binding is null ||
            !Rows.Any(row => row.GetValueOrDefault(id) is { Length: > 0 } key &&
                (row.GetValueOrDefault(fields.Name) is not { Length: > 0 } label || label == key)))
            return null;
        var rows = Rows.Where(row => row.GetValueOrDefault(id) is { Length: > 0 } value && !value.Any(char.IsControl))
            .GroupBy(row => row[id], StringComparer.Ordinal).Select(group =>
            {
                var inputs = group.Select(row => row.GetValueOrDefault(fields.Binding, "")).Where(input => input.Length > 0);
                bool axis = fields.Type is { } type && group.Any(row => IsAxis(row.GetValueOrDefault(type, "")));
                return new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Action ID"] = group.Key, ["Input"] = string.Join(" · ", inputs.Distinct().Take(8)), ["Type"] = axis ? "Axis" : "Button"
                };
            }).ToArray();
        return rows.Length > 0 ? new BindingImportTable(Path, kind, rows) : null;
    }

    public IEnumerable<(GameAction Action, string Input)> Read(BindingImportFields fields)
    {
        foreach (var row in Rows)
        {
            string? name = row.GetValueOrDefault(fields.Name);
            if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
                continue;
            string category = Value(fields.Category, "Controls");
            bool axis = IsAxis(Value(fields.Type, ""));
            yield return (new GameAction("Import", name, category, "", name, axis), Value(fields.Binding, ""));

            string Value(string? field, string fallback) =>
                field is not null && row.GetValueOrDefault(field) is { Length: > 0 } value ? value : fallback;
        }
    }

    public override string ToString() => $"{Path} · {Rows.Count} rows";

    private static bool IsAxis(string type) => type.ToLowerInvariant() is "axis" or "analog" or "vector2" or "vector3" or "true" or "1";

    private string? ActionIdField() => Find("actionid", "commandid", "inputactionid") ??
        (Path.EndsWith("/actions", StringComparison.OrdinalIgnoreCase) || Path.EndsWith("/action", StringComparison.OrdinalIgnoreCase)
            ? Find("id") : null);

    private string? Find(params string[] names) => names.Select(name => Fields.FirstOrDefault(field =>
        Normalize(field).Equals(Normalize(name), StringComparison.OrdinalIgnoreCase)))
        .FirstOrDefault(field => field is not null);

    private static string Normalize(string value) => string.Concat(value.Where(char.IsLetterOrDigit));
}
