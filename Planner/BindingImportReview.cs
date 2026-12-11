using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;
using VisualControlsBinder.Games;

namespace VisualControlsBinder.Planner;

internal static class BindingImportReview
{
    private const string LayoutKey = @"Software\VisualControlsBinder\BindingImportLayouts";

    public static IReadOnlyList<GameAction>? Resolve(Window owner, BindingFileImport imported, out string? warning)
    {
        warning = null;
        if (imported.NeedsActionNames)
            return ReviewActionNames(owner, imported);
        if (imported.Actions.Count > 0)
            return imported.Actions;
        if (imported.Tables.Count == 0)
            throw new InvalidDataException("No actions or recognizable action tables were found in the selected file.");
        var saved = imported.Tables.Select(table => (Table: table, Fields: ReadLayout(table))).Where(item => item.Fields is not null)
            .Select(item => item.Table.Read(item.Fields!).Select(row => row.Action).ToArray()).Where(actions => actions.Length > 0)
            .ToArray();
        if (saved.Length == 1)
            return saved[0];
        return Guide(owner, imported.Tables, out warning);
    }

    private static IReadOnlyList<GameAction>? Guide(Window owner, IReadOnlyList<BindingImportTable> tables, out string? warning)
    {
        warning = null;
        var root = new DockPanel();
        var fields = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(fields, Dock.Top);
        root.Children.Add(fields);
        var tablesPicker = new ComboBox { ItemsSource = tables };
        AddField(fields, "Action table", tablesPicker);
        var names = new ComboBox();
        var categories = new ComboBox();
        var types = new ComboBox();
        var bindings = new ComboBox();
        var pairs = new UniformGrid { Columns = 2 };
        AddField(pairs, "Action name", names, marginRight: 8);
        AddField(pairs, "Input type", types);
        AddField(pairs, "Category", categories, marginRight: 8);
        AddField(pairs, "Existing binding", bindings);
        fields.Children.Add(pairs);
        var remember = new CheckBox { Content = "Remember this layout", IsChecked = true, Margin = new Thickness(0, 4, 0, 0),
            ToolTip = "Reuse the selected column layout the next time you import this kind of binding table." };
        fields.Children.Add(remember);
        var preview = new ListBox();
        AutomationProperties.SetName(preview, "Action and binding preview");
        root.Children.Add(preview);

        bool updating = false;
        IReadOnlyList<GameAction> actions = [];
        BindingImportFields ReadFields() => new(names.SelectedItem as string ?? "",
            Optional(categories), Optional(types), Optional(bindings));

        void UpdatePreview()
        {
            if (updating || tablesPicker.SelectedItem is not BindingImportTable table)
                return;
            var rows = table.Read(ReadFields()).ToArray();
            actions = rows.Select(row => row.Action).ToArray();
            preview.ItemsSource = rows.Take(150).Select(row => Display(row.Action, row.Input)).ToArray();
        }

        tablesPicker.SelectionChanged += (_, _) =>
        {
            if (tablesPicker.SelectedItem is not BindingImportTable table)
                return;
            var suggested = ReadLayout(table) ?? table.GuessFields();
            updating = true;
            SetField(names, table.Fields, suggested.Name, required: true);
            SetField(categories, table.Fields, suggested.Category);
            SetField(types, table.Fields, suggested.Type);
            SetField(bindings, table.Fields, suggested.Binding);
            updating = false;
            UpdatePreview();
        };
        foreach (var picker in new[] { names, categories, types, bindings })
            picker.SelectionChanged += (_, _) => UpdatePreview();
        tablesPicker.SelectedItem = tables.FirstOrDefault(table => table.GuessFields().Name.Length > 0) ?? tables[0];

        if (!ReviewWindow.Show(owner, "Review binding file", root, "Import actions", 735, 560,
            validate: () => actions.Count == 0 ? "Choose the field that contains the action name." : null))
            return null;

        if (remember.IsChecked == true && tablesPicker.SelectedItem is BindingImportTable selected)
        {
            try
            {
                using var store = Registry.CurrentUser.CreateSubKey(LayoutKey);
                store.SetValue(selected.LayoutKey, JsonSerializer.Serialize(ReadFields()), RegistryValueKind.String);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                warning = "The actions can be imported, but Windows could not save this layout.";
            }
        }
        return actions;
    }

    private static IReadOnlyList<GameAction>? ReviewActionNames(Window owner, BindingFileImport imported)
    {
        var source = imported.Tables[0].Read(new BindingImportFields("Action ID", Type: "Type", Binding: "Input")).ToArray();
        var labels = imported.ActionNames?.Confirmed.ToDictionary(StringComparer.Ordinal) ?? new Dictionary<string, GameAction>(StringComparer.Ordinal);
        var catalog = imported.IsRewired ? imported.Actions : [];
        var catalogIds = catalog.Select(action => action.Id).ToHashSet(StringComparer.Ordinal);
        if (labels.Count == source.Length)
            return MergeCatalog();

        var panel = new DockPanel();
        var header = new StackPanel();
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        var help = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
        };
        header.Children.Add(help);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        header.Children.Add(tools);
        var browse = new Button { Content = "Choose a names file…", Margin = new Thickness(0, 0, 8, 0),
            ToolTip = "Read an action catalog to match readable names to the IDs in the binding file." };
        tools.Children.Add(browse);
        var suggest = new Button { Content = "Choose suggested name…", IsEnabled = false,
            ToolTip = "Review possible names for an action whose name could not be confirmed from the game’s files." };
        if (imported.ActionNames?.Suggestions.Count > 0)
            tools.Children.Add(suggest);
        var preview = new ListBox();
        panel.Children.Add(preview);
        IReadOnlyList<GameAction> actions = [];

        GameAction Label(GameAction row)
        {
            if (!labels.TryGetValue(row.Id, out var label))
                return row with { Name = $"Action {row.Id}" };
            return label with { IsAxis = label.Map == "Rewired" ? label.IsAxis : row.IsAxis };
        }

        IReadOnlyList<GameAction> MergeCatalog() => catalog.Concat(source.Where(row => !catalogIds.Contains(row.Action.Id))
            .Select(row => Label(row.Action))).ToArray();

        IReadOnlyList<ActionNameCandidate> Suggestions(int index) =>
            index >= 0 && imported.ActionNames?.Suggestions.GetValueOrDefault(source[index].Action.Id) is { } matches ? matches : [];

        void ShowActions()
        {
            int selected = preview.SelectedIndex;
            actions = source.Select(row => Label(row.Action)).ToArray();
            preview.ItemsSource = actions.Select((action, index) => Display(action, source[index].Input) +
                (!labels.ContainsKey(action.Id) && Suggestions(index).Count > 0 ? " · has suggested names" : "")).ToArray();
            preview.SelectedIndex = selected;
            int matched = source.Count(row => labels.ContainsKey(row.Action.Id));
            help.Text = $"Matched {matched} of {source.Length} saved action names. Unmatched actions can be imported by ID.";
        }

        preview.SelectionChanged += (_, _) => suggest.IsEnabled = Suggestions(preview.SelectedIndex).Count > 0;
        suggest.Click += (_, _) =>
        {
            int selected = preview.SelectedIndex;
            if (selected < 0)
                return;
            var choice = ReviewWindow.Pick(Window.GetWindow(suggest), $"Suggested names for action {source[selected].Action.Id}", Suggestions(selected));
            if (choice is null)
                return;
            labels[choice.Action.Id] = choice.Action;
            ShowActions();
        };

        browse.Click += async (_, _) =>
        {
            var picker = new OpenFileDialog { Title = "Choose an action catalog with IDs and names", Filter = "All files|*.*" };
            if (picker.ShowDialog(Window.GetWindow(browse)) != true)
                return;
            try
            {
                browse.IsEnabled = false;
                var file = await Task.Run(() => BindingFileImport.Read(picker.FileName));
                var names = DiscoveredGameCatalog.NamedActions(file).GroupBy(action => action.Id, StringComparer.Ordinal)
                    .Where(group => group.Select(action => action.Name).Distinct().Count() == 1)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
                int matches = source.Count(row => names.ContainsKey(row.Action.Id));
                if (matches == 0)
                {
                    help.Text = "This file has no action IDs that match the binding file.";
                    return;
                }
                foreach (var row in source)
                {
                    if (names.TryGetValue(row.Action.Id, out var name))
                        labels.TryAdd(row.Action.Id, name);
                }
                ShowActions();
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
            { help.Text = error.Message; }
            finally { browse.IsEnabled = true; }
        };
        ShowActions();
        return ReviewWindow.Show(owner, "Review action names", panel, "Import actions", 715, 520)
            ? MergeCatalog() : null;
    }

    private static string Display(GameAction action, string binding) =>
        $"{action.Name} · {(action.IsAxis ? "Axis" : "Button")}" + (binding.Length == 0 ? "" : $" · {binding}");

    private const string Skip = "(None)";
    private static string? Optional(ComboBox picker) => picker.SelectedIndex <= 0 ? null : picker.SelectedItem as string;

    private static void SetField(ComboBox picker, IReadOnlyList<string> fields, string? selected, bool required = false)
    {
        picker.ItemsSource = new[] { required ? "Choose a field…" : Skip }.Concat(fields).ToArray();
        picker.SelectedIndex = selected is null || !fields.Contains(selected) ? 0 : Array.IndexOf((string[])picker.ItemsSource, selected);
    }

    private static void AddField(Panel panel, string title, ComboBox picker, int marginRight = 0)
    {
        var field = new StackPanel { Margin = new Thickness(0, 0, marginRight, 6) };
        field.Children.Add(new TextBlock { Text = title, Margin = new Thickness(0, 0, 0, 3) });
        field.Children.Add(picker);
        AutomationProperties.SetName(picker, title);
        panel.Children.Add(field);
    }

    private static BindingImportFields? ReadLayout(BindingImportTable table)
    {
        try
        {
            using var store = Registry.CurrentUser.OpenSubKey(LayoutKey);
            var saved = store?.GetValue(table.LayoutKey) as string;
            return saved is { Length: > 0 and <= 4096 } &&
                JsonSerializer.Deserialize<BindingImportFields>(saved) is { } fields && table.Fits(fields) ? fields : null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or System.Security.SecurityException)
        { return null; }
    }
}
