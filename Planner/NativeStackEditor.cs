using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder.Planner;

internal static class NativeStackEditor
{
    private static RuntimeAxisCurve? copiedCurve;

    public static RuntimeRoute? Edit(Window owner, RuntimeRoute route, IReadOnlyDictionary<string, string> devices,
        IReadOnlyList<string> modes, Func<RuntimeSnapshot> snapshot, bool startEmpty = false)
    {
        IReadOnlyList<RuntimeStackStep> initial = startEmpty ? [] : route.Stack.Count > 0
            ? route.Stack : [new RuntimeStackStep(route with { Mode = null, Stack = [] })];
        var input = InputSignal.Parse(route.Source.Input)?.ToString() ?? route.Source.Input;
        string detail = $"{devices.GetValueOrDefault(route.Source.DeviceSlot, route.Source.DeviceSlot)} · {input}";
        var editor = new Editor(owner, "Edit remapping", route.Source, initial, devices, modes, route, snapshot, detail,
            steps => route with { Mode = null, Stack = steps }, []);
        return editor.ShowDialog() == true ? editor.Result : null;
    }

    private sealed class Editor : Window
    {
        private readonly List<RuntimeStackStep> _steps;
        private readonly ListBox _rows = new();
        private readonly Button _edit = new() { Content = "Edit step…", ToolTip = "Change the settings for the selected step." };
        private readonly Button _curve = new() { Content = "Add curve…", ToolTip = "Shape the axis response with draggable points." };
        private readonly Button _branch = new() { Content = "Second branch…", ToolTip = "Edit the steps and output for the second path from this split." };
        private readonly Button _output = new() { Content = "Change output…", ToolTip = "Choose the vJoy axis that receives this curve’s result." };
        private readonly Button _remove = new() { Content = "Remove step", ToolTip = "Remove the selected step from this mapping." };
        private readonly Button _earlier = new() { Content = "Move up", ToolTip = "Run this step before the one above it." };
        private readonly Button _later = new() { Content = "Move down", ToolTip = "Run this step after the one below it." };
        private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _empty = new() { Text = "Add a step to build this stack.", IsHitTestVisible = false };
        private readonly Border _dropLine = new() { Height = 2, Visibility = Visibility.Collapsed };
        private readonly ComboBox? _mode;
        private readonly RuntimeSource _source;
        private readonly RuntimeRoute? _route;
        private readonly IReadOnlyDictionary<string, string> _devices;
        private readonly IReadOnlyList<string> _modes;
        private readonly Func<RuntimeSnapshot> _snapshot;
        private readonly Func<IReadOnlyList<RuntimeStackStep>, RuntimeRoute> _assemblePreview;
        private readonly IReadOnlyList<bool> _branchPath;
        private readonly string? _detail;
        private Point _dragOrigin;
        private int _dragIndex = -1;
        private readonly string _dragFormat = $"VCP.RouteStack.{Guid.NewGuid():N}";

        public RuntimeRoute? Result { get; private set; }
        public IReadOnlyList<RuntimeStackStep> ResultSteps { get; private set; } = [];

        public Editor(Window owner, string title, RuntimeSource source, IReadOnlyList<RuntimeStackStep> steps,
            IReadOnlyDictionary<string, string> devices, IReadOnlyList<string> modes, RuntimeRoute? route,
            Func<RuntimeSnapshot> snapshot, string? detail,
            Func<IReadOnlyList<RuntimeStackStep>, RuntimeRoute> assemblePreview, IReadOnlyList<bool> branchPath)
        {
            _source = source;
            _steps = [.. steps];
            _devices = devices;
            _modes = modes;
            _route = route;
            _snapshot = snapshot;
            _assemblePreview = assemblePreview;
            _branchPath = branchPath;
            _detail = detail;
            Owner = owner;
            Title = title;
            Width = 700;
            Height = 480;
            MinWidth = 515;
            MinHeight = 390;
            FontFamily = owner.FontFamily;
            FontSize = owner.FontSize;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            SetResourceReference(BackgroundProperty, "WindowBackground");
            SetResourceReference(ForegroundProperty, "TextPrimary");
            if (route is not null)
            {
                _mode = new ComboBox { ItemsSource = modes, SelectedItem = route.Mode ?? modes.FirstOrDefault(), Width = 165 };
                AutomationProperties.SetName(_mode, "Route mode");
            }
            Content = BuildLayout();
            RenderRows(0);
        }

        private UIElement BuildLayout()
        {
            var root = new DockPanel { Margin = new Thickness(19) };
            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 11) };
            header.Children.Add(new TextBlock { Text = Title, FontWeight = FontWeights.SemiBold, FontSize = 21,
                TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = Title });
            if (_detail is not null)
            {
                var detail = new TextBlock { Text = _detail, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = _detail,
                    Margin = new Thickness(0, 4, 0, 5) };
                detail.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                header.Children.Add(detail);
            }
            if (_mode is not null)
            {
                var field = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
                field.Children.Add(new TextBlock { Text = "Mode", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
                field.Children.Add(_mode);
                header.Children.Add(field);
            }
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 7) };
            AddButton(tools, new Button { Content = "Add step…", ToolTip = "Add another operation after the current steps." }, () => EditStep(append: true));
            AddButton(tools, _curve, AddCurve);
            DockPanel.SetDock(tools, Dock.Top);
            root.Children.Add(tools);

            var bottom = new DockPanel { Margin = new Thickness(0, 9, 0, 0) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(actions, Dock.Right);
            AddButton(actions, new Button { Content = "Cancel", IsCancel = true }, null);
            var save = new Button { Content = _route is null ? "Save branch" : "Save route", IsDefault = true };
            save.SetResourceReference(StyleProperty, "PrimaryButton");
            AddButton(actions, save, Save);
            bottom.Children.Add(actions);
            _message.SetResourceReference(TextBlock.ForegroundProperty, "ShiftAccent");
            AutomationProperties.SetLiveSetting(_message, AutomationLiveSetting.Polite);
            bottom.Children.Add(_message);
            DockPanel.SetDock(bottom, Dock.Bottom);
            root.Children.Add(bottom);

            var selectedActions = new StackPanel { Margin = new Thickness(9, 0, 0, 0) };
            AddButton(selectedActions, _edit, () => EditStep(append: false));
            AddButton(selectedActions, _output, ChangeCurveOutput);
            AddButton(selectedActions, _branch, EditBranch);
            AddButton(selectedActions, _earlier, () => MoveSelected(-1));
            AddButton(selectedActions, _later, () => MoveSelected(1));
            AddButton(selectedActions, _remove, RemoveStep);
            DockPanel.SetDock(selectedActions, Dock.Right);
            root.Children.Add(selectedActions);

            AutomationProperties.SetName(_rows, "Ordered route steps");
            _rows.AllowDrop = true;
            _rows.SelectionChanged += (_, _) => UpdateButtons();
            _rows.MouseDoubleClick += (_, e) =>
            {
                if (e.OriginalSource is DependencyObject source &&
                    ItemsControl.ContainerFromElement(_rows, source) is ListBoxItem)
                    EditStep(append: false);
            };
            _rows.PreviewMouseLeftButtonDown += BeginDrag;
            _rows.PreviewMouseLeftButtonUp += (_, _) => _dragIndex = -1;
            _rows.PreviewMouseMove += DragStep;
            _rows.PreviewMouseRightButtonDown += OpenStepMenu;
            _rows.DragOver += DragOverStep;
            _rows.DragLeave += (_, _) => _dropLine.Visibility = Visibility.Collapsed;
            _rows.Drop += DropStep;
            var list = new Grid();
            list.Children.Add(_rows);
            _empty.VerticalAlignment = VerticalAlignment.Center;
            _empty.HorizontalAlignment = HorizontalAlignment.Center;
            _empty.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            list.Children.Add(_empty);
            var marker = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
            _dropLine.SetResourceReference(Border.BackgroundProperty, "Accent");
            marker.Children.Add(_dropLine);
            list.Children.Add(marker);
            var border = new Border { Child = list, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5) };
            border.SetResourceReference(Border.BackgroundProperty, "CanvasBackground");
            border.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
            root.Children.Add(border);
            return root;
        }

        private static void AddButton(Panel tools, Button button, Action? invoke)
        {
            button.Margin = new Thickness(0, 0, 6, 4);
            if (invoke is not null)
                button.Click += (_, _) => invoke();
            tools.Children.Add(button);
        }

        private void RenderRows(int index)
        {
            _rows.ItemsSource = _steps.Select((step, position) =>
            {
                var transform = step.Transform;
                string name = NativePlayWindow.Describe(transform);
                var details = new List<string>();
                if (position == _steps.Count - 1)
                    details.Add(NativePlayWindow.Describe(transform.Output));
                if (transform.Curve is not null && transform.Kind != RuntimeRouteKind.PassThrough)
                    details.Add("Response curve");
                if (step.SecondaryBranch.Count > 0)
                    details.Add($"Second branch · {step.SecondaryBranch.Count} steps");
                else if (transform.SecondaryOutput is { } other)
                    details.Add(NativePlayWindow.Describe(other));
                var row = new StackPanel { Margin = new Thickness(0, 3, 0, 3) };
                row.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold });
                if (details.Count > 0)
                {
                    var summary = new TextBlock { Text = string.Join("  ·  ", details), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
                    summary.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                    row.Children.Add(summary);
                }
                AutomationProperties.SetName(row, details.Count == 0 ? name : $"{name}, {string.Join(", ", details)}");
                return row;
            }).ToArray();
            _empty.Visibility = _steps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _rows.SelectedIndex = _steps.Count == 0 ? -1 : Math.Clamp(index, 0, _steps.Count - 1);
            UpdateButtons();
        }

        private void UpdateButtons()
        {
            int index = _rows.SelectedIndex;
            _edit.IsEnabled = _remove.IsEnabled = index >= 0;
            _edit.Content = index >= 0 && IsCurveStep(_steps[index]) ? "Edit curve…" : "Edit step…";
            _output.Visibility = index >= 0 && index == _steps.Count - 1 && IsCurveStep(_steps[index])
                ? Visibility.Visible : Visibility.Collapsed;
            _branch.IsEnabled = index >= 0 && CanBranch(_steps[index].Transform.Kind);
            _branch.Visibility = _branch.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            _curve.IsEnabled = CurvePosition() >= 0;
            _earlier.IsEnabled = index > 0;
            _later.IsEnabled = index >= 0 && index < _steps.Count - 1;
        }

        private RuntimeSource Incoming(int index)
        {
            if (index == 0)
                return _source;
            string input = _source.Input;
            for (int i = 0; i < index; i++)
                input = TransformOutput(_steps[i].Transform.Kind, input);
            return new RuntimeSource("__stack_signal", input);
        }

        private void EditStep(bool append)
        {
            int index = append ? _steps.Count : _rows.SelectedIndex;
            if (index < 0)
                return;
            var source = Incoming(index);
            var current = append ? null : _steps[index];
            var template = current?.Transform ?? NewStep(source, append && index > 0 ? _steps[index - 1].Transform.Output : null);
            if (current is not null && IsCurveStep(current))
            {
                if (NativeRouteEditor.EditCurve(this, template.Curve!, AxisReader(index)) is { } curve)
                {
                    _steps[index] = current with { Transform = template with { Curve = curve } };
                    RenderRows(index);
                }
                return;
            }
            bool branchOnly = current is { SecondaryBranch.Count: > 0 } && template.SecondaryOutput is null;
            if (branchOnly)
                template = template with { SecondaryOutput = BranchPlaceholder(template) };
            if (NativeRouteEditor.Edit(this, template, _devices, _modes, fixedPrimarySource: source,
                    readStepAxis: AxisReader(index), stackStep: true) is not { } edited)
                return;
            if (current is { SecondaryBranch.Count: > 0 } && !CanBranch(edited.Kind))
            {
                _message.Text = "Clear this step’s second branch before changing it to a single-output transform.";
                return;
            }
            if (current is { SecondaryBranch.Count: > 0 } && edited.SecondaryOutput is null)
            {
                _message.Text = "The second output feeds its branch. Clear the branch before turning off the second output.";
                return;
            }
            if (branchOnly)
                edited = edited with { SecondaryOutput = null };
            var step = new RuntimeStackStep(edited with { Mode = null, Stack = [] })
            {
                SecondaryBranch = current?.SecondaryBranch ?? []
            };
            if (append)
                _steps.Add(step);
            else
                _steps[index] = step;
            _message.Text = "";
            RenderRows(index);
        }

        private void EditBranch()
        {
            int index = _rows.SelectedIndex;
            if (index < 0 || !CanBranch(_steps[index].Transform.Kind))
                return;
            var parent = _steps[index];
            var source = new RuntimeSource("__stack_signal", TransformOutput(parent.Transform.Kind, Incoming(index).Input));
            var initial = parent.SecondaryBranch.Count > 0 || parent.Transform.SecondaryOutput is not { } output
                ? parent.SecondaryBranch : [new RuntimeStackStep(NewStep(source, output))];
            string title = parent.Transform.Kind switch
            {
                RuntimeRouteKind.SplitAxis => "Low axis branch",
                RuntimeRouteKind.AxisDeltaToButtons => "Decreasing movement branch",
                RuntimeRouteKind.TapHold => "Hold branch",
                _ => parent.Transform.AxisButtonDirection == RuntimeAxisButtonDirection.High ? "Low range branch" : "High range branch"
            };
            var editor = new Editor(this, title, source, initial, _devices, _modes, null, _snapshot, _detail,
                branch => _assemblePreview(_steps.Select((step, position) =>
                    position == index ? step with { SecondaryBranch = branch } : step).ToArray()),
                [.. _branchPath, .. Enumerable.Repeat(false, index), true]);
            if (editor.ShowDialog() != true)
                return;
            _steps[index] = parent with { SecondaryBranch = editor.ResultSteps };
            _message.Text = "";
            RenderRows(index);
        }

        private void RemoveStep()
        {
            int index = _rows.SelectedIndex;
            if (index < 0)
                return;
            var destination = _steps[^1].Transform.Output;
            _steps.RemoveAt(index);
            PreserveMainDestination(destination);
            RenderRows(index);
        }

        private void Save()
        {
            if (_route is null)
            {
                try
                {
                    if (_steps.Count > 0)
                        Validate(NewStep(_source, null) with { Stack = _steps.ToArray() });
                    ResultSteps = _steps.ToArray();
                    DialogResult = true;
                }
                catch (InvalidDataException error) { _message.Text = error.Message; }
                return;
            }
            if (_steps.Count == 0)
            {
                _message.Text = "Add at least one step, or remove the route from vJoy Settings.";
                return;
            }
            var first = _steps[0].Transform;
            var revised = first with
            {
                Source = _source, Label = _route.Label, Mode = _mode?.SelectedItem as string,
                Stack = _steps.ToArray()
            };
            try
            {
                Validate(revised);
                Result = revised;
                DialogResult = true;
            }
            catch (InvalidDataException error) { _message.Text = error.Message; }
        }

        private static void Validate(RuntimeRoute route) =>
            _ = new RuntimeEvaluator(new RuntimeProfile { Routes = [route with { Mode = null }] });

        private static RuntimeRoute NewStep(RuntimeSource source, RuntimeOutput? destination)
        {
            var kind = SourceType(source.Input);
            bool allowed = destination is not null &&
                (kind == RuntimeOutputKind.Button ? destination.Kind != RuntimeOutputKind.Axis : destination.Kind == kind);
            return new RuntimeRoute(source, RuntimeRouteKind.PassThrough,
                allowed ? destination! : new RuntimeOutput(1, kind, 1));
        }

        private static RuntimeOutputKind SourceType(string input)
        {
            if (input.StartsWith("button", StringComparison.Ordinal) || input.Contains('_'))
                return RuntimeOutputKind.Button;
            return input.StartsWith("hat", StringComparison.Ordinal) ? RuntimeOutputKind.Hat : RuntimeOutputKind.Axis;
        }

        private static string TransformOutput(RuntimeRouteKind kind, string incoming) => kind switch
        {
            RuntimeRouteKind.AxisToButtons or RuntimeRouteKind.AxisDeltaToButtons or RuntimeRouteKind.TapHold => "button1",
            RuntimeRouteKind.PassThrough => incoming,
            _ => "x"
        };

        private static RuntimeOutput BranchPlaceholder(RuntimeRoute route) =>
            new(Math.Max(1, route.Output.DeviceId), route.Kind == RuntimeRouteKind.SplitAxis ? RuntimeOutputKind.Axis : RuntimeOutputKind.Button,
                route.Output.Index == 1 ? 2 : 1);

        private static bool CanBranch(RuntimeRouteKind kind) => kind is RuntimeRouteKind.SplitAxis or
            RuntimeRouteKind.AxisToButtons or RuntimeRouteKind.AxisDeltaToButtons or RuntimeRouteKind.TapHold;

        private static bool IsCurveStep(RuntimeStackStep step) =>
            step.Transform is { Kind: RuntimeRouteKind.PassThrough, Curve: not null };

        private Func<double?>? AxisReader(int index)
        {
            var incoming = Incoming(index);
            if (SourceType(incoming.Input) != RuntimeOutputKind.Axis)
                return null;
            var probe = new RuntimeStackStep(NewStep(incoming, null));
            try
            {
                var route = _assemblePreview([.. _steps.Take(index), probe]);
                var reader = new RuntimeEvaluator.AxisPreview(route, [.. _branchPath, .. Enumerable.Repeat(false, index)]);
                return () => reader.Read(_snapshot());
            }
            catch (InvalidDataException)
            {
                // An unfinished stack can still be edited. A live preview needs a valid path to the curve.
                return () => null;
            }
        }

        private int CurvePosition()
        {
            for (int index = _steps.Count; index >= 0; index--)
                if (SourceType(Incoming(index).Input) == RuntimeOutputKind.Axis)
                    return index;
            return -1;
        }

        private void AddCurve()
        {
            int index = CurvePosition();
            if (index >= 0 && NativeRouteEditor.EditCurve(this, new RuntimeAxisCurve(), AxisReader(index)) is { } curve)
                InsertCurve(index, curve);
        }

        private void ChangeCurveOutput()
        {
            int index = _rows.SelectedIndex;
            if (index < 0 || index != _steps.Count - 1 || !IsCurveStep(_steps[index]))
                return;
            var step = _steps[index];
            if (NativeRouteEditor.EditAxisOutput(this, step.Transform.Output) is not { } output)
                return;
            _steps[index] = step with { Transform = step.Transform with { Output = output } };
            _message.Text = "";
            RenderRows(index);
        }

        private void InsertCurve(int index, RuntimeAxisCurve curve)
        {
            var destination = _steps.Count == 0 ? null : _steps[^1].Transform.Output;
            var step = NewStep(Incoming(index), destination) with { Curve = curve with { Points = curve.Points.ToArray() } };
            _steps.Insert(index, new RuntimeStackStep(step));
            _message.Text = "";
            RenderRows(index);
            if (_rows.SelectedItem is { } selected)
                _rows.ScrollIntoView(selected);
        }

        private void OpenStepMenu(object sender, MouseButtonEventArgs e)
        {
            int index = ItemUnder(e.OriginalSource);
            if (index >= 0)
                _rows.SelectedIndex = index;
            var menu = new ContextMenu { PlacementTarget = _rows, Placement = PlacementMode.MousePoint };
            if (index >= 0 && _steps[index].Transform.Curve is { } curve)
            {
                var copy = new MenuItem { Header = "Copy response curve", ToolTip = "Copy just this curve and its dead zones for use on another axis." };
                copy.Click += (_, _) =>
                {
                    copiedCurve = curve with { Points = curve.Points.ToArray() };
                    _message.Text = "Response curve copied.";
                };
                menu.Items.Add(copy);
            }
            int destination = index >= 0 && SourceType(Incoming(index).Input) == RuntimeOutputKind.Axis ? index : CurvePosition();
            var paste = new MenuItem
            {
                Header = "Paste response curve",
                IsEnabled = copiedCurve is not null && destination >= 0,
                ToolTip = copiedCurve is null ? "Copy a response curve first." : destination < 0
                    ? "Choose a spot in the stack that receives an axis." : "Insert a copy of the saved curve into this stack."
            };
            paste.Click += (_, _) =>
            {
                if (copiedCurve is { } copied)
                    InsertCurve(destination, copied);
            };
            menu.Items.Add(paste);
            menu.IsOpen = true;
            e.Handled = true;
        }

        private void MoveSelected(int delta)
        {
            int from = _rows.SelectedIndex;
            int to = from + delta;
            if (from >= 0 && to >= 0 && to < _steps.Count)
                Move(from, to);
        }

        private void Move(int from, int to)
        {
            var destination = _steps[^1].Transform.Output;
            var step = _steps[from];
            _steps.RemoveAt(from);
            _steps.Insert(to, step);
            PreserveMainDestination(destination);
            RenderRows(to);
            if (_rows.SelectedItem is { } selected)
                _rows.ScrollIntoView(selected);
        }

        private void PreserveMainDestination(RuntimeOutput destination)
        {
            if (_steps.Count == 0)
                return;
            int last = _steps.Count - 1;
            var terminal = _steps[last];
            var signal = SourceType(TransformOutput(terminal.Transform.Kind, Incoming(last).Input));
            bool fits = signal == RuntimeOutputKind.Button ? destination.Kind != RuntimeOutputKind.Axis : signal == destination.Kind;
            if (fits)
                _steps[last] = terminal with { Transform = terminal.Transform with { Output = destination } };
        }

        private void BeginDrag(object sender, MouseButtonEventArgs e)
        {
            _dragOrigin = e.GetPosition(_rows);
            _dragIndex = ItemUnder(e.OriginalSource);
        }

        private void DragStep(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragIndex < 0)
                return;
            var point = e.GetPosition(_rows);
            if (Math.Abs(point.Y - _dragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance &&
                Math.Abs(point.X - _dragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance)
                return;
            int index = _dragIndex;
            _dragIndex = -1;
            try { DragDrop.DoDragDrop(_rows, new DataObject(_dragFormat, index), DragDropEffects.Move); }
            finally { _dropLine.Visibility = Visibility.Collapsed; }
        }

        private void DragOverStep(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(_dragFormat) ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
            var (_, position) = DropTarget(e);
            if (e.Effects == DragDropEffects.None || position is null)
            {
                _dropLine.Visibility = Visibility.Collapsed;
                return;
            }
            _dropLine.Width = Math.Max(0, _rows.ActualWidth - 20);
            Canvas.SetLeft(_dropLine, 4);
            Canvas.SetTop(_dropLine, Math.Clamp(position.Value, 0, Math.Max(0, _rows.ActualHeight - 2)));
            _dropLine.Visibility = Visibility.Visible;
        }

        private (int Index, double? LinePosition) DropTarget(DragEventArgs e)
        {
            int index = ItemUnder(e.OriginalSource);
            if (index < 0)
            {
                var last = _rows.ItemContainerGenerator.ContainerFromIndex(_steps.Count - 1) as ListBoxItem;
                return (_steps.Count, last?.TranslatePoint(new Point(0, last.ActualHeight), _rows).Y);
            }
            if (_rows.ItemContainerGenerator.ContainerFromIndex(index) is not ListBoxItem item)
                return (index, null);
            bool after = e.GetPosition(item).Y >= item.ActualHeight / 2;
            return (index + (after ? 1 : 0), item.TranslatePoint(new Point(0, after ? item.ActualHeight : 0), _rows).Y);
        }

        private void DropStep(object sender, DragEventArgs e)
        {
            _dropLine.Visibility = Visibility.Collapsed;
            if (e.Data.GetData(_dragFormat) is not int from || from < 0 || from >= _steps.Count)
                return;
            var (index, _) = DropTarget(e);
            int to = Math.Clamp(index - (from < index ? 1 : 0), 0, _steps.Count - 1);
            if (from != to)
                Move(from, to);
            e.Handled = true;
        }

        private int ItemUnder(object source) => source is DependencyObject element &&
            ItemsControl.ContainerFromElement(_rows, element) is ListBoxItem item
            ? _rows.ItemContainerGenerator.IndexFromContainer(item) : -1;
    }
}
