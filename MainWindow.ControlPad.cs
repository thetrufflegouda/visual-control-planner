using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using VisualControlsBinder.Hardware;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private static readonly IReadOnlyDictionary<string, (int Row, int Column, string Glyph)> PadPositions =
        new Dictionary<string, (int, int, string)>(StringComparer.Ordinal)
        {
            ["up"] = (0, 1, "▲"),
            ["left"] = (1, 0, "◀"),
            ["press"] = (1, 1, "●"),
            ["right"] = (1, 2, "▶"),
            ["down"] = (2, 1, "▼")
        };

    private readonly Dictionary<string, Button> _padGestureButtons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _padLayerButtons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _padAxisButtons = new(StringComparer.Ordinal);
    private HardwareDefinition? _padHardware;
    private string? _padLocation;
    private bool _updatingHardwareShiftToggle;

    private void RefreshControlPad()
    {
        if (ControlPadPanel is null)
            return;
        RefreshSelectByInputButton();
        RefreshControllerReadButton();
        ControlPadPanel.Visibility = _hardware is null ? Visibility.Collapsed : Visibility.Visible;
        bool selected = _control is not null;
        var selectionVisibility = selected ? Visibility.Visible : Visibility.Collapsed;
        ControlPadPanel.Width = selected ? 310 : 180;
        ControlPadSelectionHeader.Visibility = selectionVisibility;
        ControlPadAssignments.Visibility = selected && !IsGremlinModifier(CurrentAddress) ? Visibility.Visible : Visibility.Collapsed;
        ControlPadInputButtons.Visibility = selected && !IsGuidedLearning ? Visibility.Visible : Visibility.Collapsed;
        ClearPadSelectionButton.IsEnabled = !IsGuidedLearning;
        var location = _control?.Location ?? _control?.Id;
        bool hardwareChanged = !ReferenceEquals(_hardware, _padHardware);
        if (hardwareChanged)
        {
            _padHardware = _hardware;
            UpdatePadLayers();
            UpdatePadAxes();
        }
        if (hardwareChanged || !string.Equals(location, _padLocation, StringComparison.Ordinal))
        {
            _padLocation = location;
            UpdatePadGestures();
        }
        bool showGestures = ControlPadGestures.Visibility == Visibility.Visible;
        Grid.SetColumn(ControlPadLayers, showGestures ? 1 : 0);
        Grid.SetColumnSpan(ControlPadLayers, showGestures ? 1 : 2);
        ControlPadAxes.Visibility = _padAxisButtons.Count > 0 && _control?.Kind.Equals("Axis", StringComparison.OrdinalIgnoreCase) == true
            ? Visibility.Visible : Visibility.Collapsed;
        _updatingHardwareShiftToggle = true;
        ShiftLayerToggle.IsChecked = Layer == "Shift";
        _updatingHardwareShiftToggle = false;
        foreach (var (id, button) in _padLayerButtons)
            MarkCurrent(button, id == Layer);
        foreach (var (id, button) in _padGestureButtons)
            MarkCurrent(button, id == _control?.Id);
        foreach (var (id, button) in _padAxisButtons)
        {
            button.IsEnabled = !IsGuidedLearning;
            MarkCurrent(button, id == _control?.Id);
        }
    }

    private void UpdatePadGestures()
    {
        _padGestureButtons.Clear();
        ControlPadGestures.Children.Clear();
        HardwareControl[] controls = GesturePicker.Items.OfType<HardwareControl>()
            .Where(control => !_padAxisButtons.ContainsKey(control.Id)).ToArray();
        ControlPadGestures.Visibility = controls.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (controls.Length < 2)
            return;

        var directions = controls.Select(control => GesturePart(control.Id)).ToHashSet(StringComparer.Ordinal);
        if (directions.IsSupersetOf(["up", "left", "right", "down"]) &&
            controls.All(control => PadPositions.ContainsKey(GesturePart(control.Id))))
        {
            var pad = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
            KeyboardNavigation.SetDirectionalNavigation(pad, KeyboardNavigationMode.Contained);
            for (int index = 0; index < 3; index++)
            {
                pad.RowDefinitions.Add(new RowDefinition { Height = new GridLength(31) });
                pad.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(31) });
            }
            foreach (var control in controls)
            {
                var (row, column, glyph) = PadPositions[GesturePart(control.Id)];
                var button = CreateGestureButton(control, glyph);
                button.FontFamily = new FontFamily("Segoe UI Symbol");
                button.FontSize = 14;
                button.Margin = new Thickness(1);
                Grid.SetRow(button, row);
                Grid.SetColumn(button, column);
                pad.Children.Add(button);
            }
            ControlPadGestures.Children.Add(pad);
            return;
        }

        var gestures = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        foreach (var control in controls)
        {
            var button = CreateGestureButton(control, GestureLabel(control));
            button.Margin = new Thickness(1);
            gestures.Children.Add(button);
        }
        ControlPadGestures.Children.Add(gestures);
    }

    private void UpdatePadAxes()
    {
        _padAxisButtons.Clear();
        ControlPadAxisButtons.Children.Clear();
        if (_hardware is not { Manufacturer: "VKB", Controls: var controls } ||
            !controls.Any(control => control.Id is "stick-x" or "stick-y"))
            return;

        foreach (var (id, label) in new[] { ("stick-x", "X"), ("stick-y", "Y"), ("twist", "TWIST") })
        {
            if (controls.FirstOrDefault(control => control.Id == id && control.Kind.Equals("axis", StringComparison.OrdinalIgnoreCase)) is not { } axis)
                continue;
            var button = CreatePadButton(label, id == "stick-y" ? "Stick Y axis (forward/back)" : axis.Name);
            SetControlTooltip(button, axis);
            button.Margin = new Thickness(1);
            button.MinHeight = 26;
            button.Click += (_, _) => SelectPadAxis(axis);
            _padAxisButtons.Add(id, button);
            ControlPadAxisButtons.Children.Add(button);
        }
    }

    private void ClearPadSelection(object sender, RoutedEventArgs e)
    {
        if (!IsGuidedLearning)
            SelectControl(null);
    }

    private void SelectPadAxis(HardwareControl axis) => RevealControl(axis);

    private void UpdatePadLayers()
    {
        _padLayerButtons.Clear();
        ControlPadModeButtons.Children.Clear();
        bool hasModes = _hardware?.ModelId == "virpil-cm3";
        ShiftLayerToggle.Visibility = hasModes ? Visibility.Collapsed : Visibility.Visible;
        ControlPadModes.Visibility = hasModes ? Visibility.Visible : Visibility.Collapsed;
        if (!hasModes)
            return;

        foreach (string layer in HardwareLayers(_hardware))
        {
            var button = CreatePadButton(layer["Mode ".Length..], layer);
            button.Padding = new Thickness(0);
            button.Margin = new Thickness(1);
            button.MinHeight = 25;
            button.Click += (_, _) => LayerPicker.SelectedItem = layer;
            _padLayerButtons.Add(layer, button);
            ControlPadModeButtons.Children.Add(button);
        }
    }

    private void ShiftLayerChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingHardwareShiftToggle)
            return;
        string layer = ShiftLayerToggle.IsChecked == true ? "Shift" : "Normal";
        if (LayerPicker is not null && Layer != layer && LayerPicker.Items.Contains(layer))
            LayerPicker.SelectedItem = layer;
    }

    private Button CreateGestureButton(HardwareControl control, string content)
    {
        var button = CreatePadButton(content, control.Name);
        button.MinHeight = 26;
        SetControlTooltip(button, control);
        button.Click += (_, _) => GesturePicker.SelectedItem = control;
        _padGestureButtons.Add(control.Id, button);
        return button;
    }

    private void SetControlTooltip(Button button, HardwareControl control, bool includeGestures = false)
    {
        string heading = button.ToolTip as string ?? control.Name;
        var text = new TextBlock { Text = heading, TextWrapping = TextWrapping.Wrap, MaxWidth = 380 };
        var tooltip = new ToolTip { Content = text };
        button.ToolTip = tooltip;
        tooltip.Opened += (_, _) =>
        {
            if (_hardware is not { } hardware)
                return;
            string Details(HardwareControl gesture, string title)
            {
                var address = new Planner.ControlAddress(hardware.Id, gesture.Id, Layer);
                var signal = _plan.GetPhysicalSignal(PhysicalAddress(address, hardware));
                var hint = signal is null ? ReferenceSignal(address, hardware) : null;
                var routes = SelectedGame is { } game && UsesVirtualRoutes(game)
                    ? ControlRoutes(game, address) : [];
                var lines = new List<string>();
                if (_plan.IsHardwareShift(address))
                    lines.Add("Hardware shift modifier");
                if (signal is not null)
                    lines.Add($"Physical: {signal}");
                else if (hint is not null && gesture == control && !_plan.IsHardwareShift(address))
                    lines.Add($"Physical reference: {hint}");
                lines.AddRange(routes.Select(DescribeRoute).Distinct());
                return gesture == control || lines.Count > 0
                    ? string.Join(Environment.NewLine, lines.Prepend(title)) : "";
            }

            var sections = new List<string> { Details(control, heading) };
            if (includeGestures && control.Location is { } location)
                sections.AddRange(hardware.Controls.Where(gesture => gesture.Id != control.Id && gesture.Location == location)
                    .Select(gesture => Details(gesture, gesture.Name)).Where(details => details.Length > 0));
            text.Text = string.Join(Environment.NewLine + Environment.NewLine, sections);
        };
    }

    private static Button CreatePadButton(string text, string name)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
            Padding = new Thickness(5, 3, 5, 3),
            ToolTip = name,
            FontSize = 12
        };
        AutomationProperties.SetName(button, name);
        return button;
    }

    private static void MarkCurrent(Button button, bool current)
    {
        if (current)
            button.SetResourceReference(StyleProperty, "PrimaryButton");
        else
            button.ClearValue(StyleProperty);
        AutomationProperties.SetItemStatus(button, current ? "Selected" : "");
    }

    private static string GesturePart(string id) => id[(id.LastIndexOf('-') + 1)..];

    private static string GestureLabel(HardwareControl control) => control.GestureLabel ?? (GesturePart(control.Id) switch
    {
        "first" => "First detent",
        "second" => "Second detent",
        "cw" => "Clockwise",
        "ccw" => "Counterclockwise",
        "press" => "Press",
        "center" => "Center",
        "up" => "Up",
        "down" => "Down",
        "left" => "Left",
        "right" => "Right",
        "x" or "horizontal" when control.Kind == "Axis" => "Horizontal axis",
        "y" or "vertical" when control.Kind == "Axis" => "Vertical axis",
        _ => control.Name
    });
}
