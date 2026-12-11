using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VisualControlsBinder.Games;

namespace VisualControlsBinder.Planner;

internal sealed partial class CustomActionsWindow : Window
{
    private readonly ObservableCollection<Draft> _rows;
    private readonly string? _gameExecutable;
    private readonly CustomActionSource? _initialSource;
    private bool _closed;

    public CustomActionsWindow(IEnumerable<GameAction> actions, string? gameExecutable, CustomActionSource? initialSource)
    {
        _rows = new(actions.Select(action => Draft.FromAction(action)));
        _gameExecutable = gameExecutable;
        _initialSource = initialSource;
        InitializeComponent();
        ActionList.ItemsSource = _rows;
        Closed += (_, _) => _closed = true;
    }

    public IReadOnlyList<GameAction> Result { get; private set; } = [];
    public CustomActionSource? ImportedSource { get; private set; }
    public bool ImportedRewired { get; private set; }
    public bool ReplacedActions { get; private set; }

    private void AddAction(object sender, RoutedEventArgs e)
    {
        var row = new Draft("Controls", "", "Button");
        _rows.Add(row);
        ActionList.ScrollIntoView(row);
        EditorStatus.Text = "";
    }

    private void RemoveAction(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Draft row })
            _rows.Remove(row);
    }

    private async void ImportActions(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a game binding file or action list",
            Filter = "All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != true || sender is not Button import)
            return;
        var path = dialog.FileName;
        try
        {
            import.IsEnabled = false;
            EditorStatus.Text = "Reading the binding file…";
            var previous = ImportedSource ?? _initialSource;
            bool sameFile = string.Equals(path, previous?.File, StringComparison.OrdinalIgnoreCase);
            string? configuredExecutable = sameFile ? previous?.Executable ?? _gameExecutable : null;
            var file = await Task.Run(() => DiscoveredGameCatalog.ResolveActionNames(BindingFileImport.Read(path), path, configuredExecutable));
            if (_closed)
                return;
            var actions = BindingImportReview.Resolve(this, file, out string? warning);
            if (actions is null)
            {
                EditorStatus.Text = "";
                return;
            }
            var source = new CustomActionSource(path, file.ResolvedGameExecutable ?? configuredExecutable);
            bool replace = !source.Matches(previous);
            var existing = replace ? [] : _rows.Select(row => row.Action()).ToArray();
            var (newActions, renamed) = CustomActionList.Import(existing, actions, file.IsRewired);
            if (replace && newActions.Length == 0)
            {
                EditorStatus.Text = "The selected file has no actions to import.";
                return;
            }
            if (replace)
                _rows.Clear();
            ImportedSource = source;
            ImportedRewired = file.IsRewired;
            ReplacedActions |= replace;
            for (int i = 0; i < existing.Length; i++)
                if (renamed.TryGetValue(existing[i].Id, out var renamedAction))
                    _rows[i] = Draft.FromAction(renamedAction);
            foreach (var action in newActions)
                _rows.Add(Draft.FromAction(action));
            EditorStatus.Text = warning ?? (replace ? $"Loaded {newActions.Length} actions from {Path.GetFileName(path)}." :
                renamed.Count > 0 ? $"Updated {renamed.Count} action names and added {newActions.Length} actions." :
                newActions.Length == 0 ? "These actions are already in your list." :
                $"Added {newActions.Length} actions from {Path.GetFileName(path)}.");
        }
        catch (Exception error) { EditorStatus.Text = error.Message; }
        finally { import.IsEnabled = true; }
    }

    private void SaveActions(object sender, RoutedEventArgs e)
    {
        var actions = _rows.Select(row => row.Action()).ToArray();
        if (actions.Any(action => action.Name.Length == 0))
        {
            EditorStatus.Text = "Enter a name for each action.";
            return;
        }
        if (actions.Distinct(CustomActionList.ByLabel).Count() != actions.Length)
        {
            EditorStatus.Text = "Give duplicate actions a different name or category.";
            return;
        }
        Result = actions;
        DialogResult = true;
    }

    private sealed class Draft(string category, string name, string type, string? id = null, RewiredActionAddress? rewired = null, string? configNode = null)
    {
        private readonly string _id = id ?? Guid.NewGuid().ToString("N");
        public string Category { get; set; } = category;
        public string Name { get; set; } = name;
        public string InputType { get; set; } = type;
        public string[] InputTypes { get; } = ["Button", "Axis"];

        public GameAction Action() => new("Custom", _id, string.IsNullOrWhiteSpace(Category) ? "Controls" : Category.Trim(),
            "", Name.Trim(), InputType == "Axis") { Rewired = rewired, ConfigNodeId = configNode };

        public static Draft FromAction(GameAction action) => new(
            string.Join(" / ", new[] { action.Category, action.Section }.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct()),
            action.Name, action.IsAxis ? "Axis" : "Button", action.Id, action.Rewired, action.ConfigNodeId);
    }
}
