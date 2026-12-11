using System.Globalization;
using System.Windows;
using VisualControlsBinder.Games;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder.Planner;

internal sealed class NativeMonitorWindow : Window
{
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(50);
    private readonly DispatcherTimer _timer = new() { Interval = SampleInterval };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _keys = new() { TextWrapping = TextWrapping.Wrap };
    private readonly MonitorPane _physical = new("Physical inputs", "Connect a controller to see its inputs.");
    private readonly MonitorPane _virtual = new("vJoy outputs", "Activate remapping to see its outputs.");
    private readonly Func<(string State, RuntimeSnapshot Snapshot, IReadOnlyDictionary<string, string> Names)> _read;

    public NativeMonitorWindow(Func<(string State, RuntimeSnapshot Snapshot, IReadOnlyDictionary<string, string> Names)> read)
    {
        _read = read;
        Title = "VCP · Live Monitor";
        Width = 840;
        Height = 640;
        MinWidth = 600;
        MinHeight = 390;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "WindowBackground");
        SetResourceReference(ForegroundProperty, "TextPrimary");
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;

        var root = new DockPanel { Margin = new Thickness(20) };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 13) };
        DockPanel.SetDock(_status, Dock.Right);
        _status.MaxWidth = 245;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        header.Children.Add(_status);
        header.Children.Add(new TextBlock { Text = "Live Monitor", FontSize = 23, FontWeight = FontWeights.SemiBold });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        _keys.Margin = new Thickness(0, 12, 0, 0);
        DockPanel.SetDock(_keys, Dock.Bottom);
        root.Children.Add(_keys);

        var panels = new Grid();
        panels.ColumnDefinitions.Add(new ColumnDefinition());
        panels.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        panels.ColumnDefinitions.Add(new ColumnDefinition());
        panels.Children.Add(_physical.Content);
        Grid.SetColumn(_virtual.Content, 2);
        panels.Children.Add(_virtual.Content);
        root.Children.Add(panels);
        Content = root;

        _timer.Tick += (_, _) => Update();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                Update();
                _timer.Start();
            }
            else
                _timer.Stop();
        };
        Closed += (_, _) => _timer.Stop();
    }

    private void Update()
    {
        var (state, snapshot, names) = _read();
        _status.Text = state;
        var inputs = snapshot.Inputs.GroupBy(input => input.DeviceSlot).Select(group => new DeviceSignals(
            new DeviceChoice(group.Key, names.GetValueOrDefault(group.Key, group.Key)),
            group.Select(input =>
            {
                var control = InputSignal.Parse(input.Input);
                var kind = control?.Kind == "button" ? RuntimeOutputKind.Button :
                    input.Input.StartsWith("hat", StringComparison.Ordinal) ? RuntimeOutputKind.Hat : RuntimeOutputKind.Axis;
                return new Signal(input.Input,
                    control?.ToString() ?? $"POV {input.Input[3..]}", kind, input.Value, control?.Index ?? int.MaxValue);
            }).OrderBy(signal => signal.Kind).ThenBy(signal => signal.Index).ToArray())).ToArray();
        var outputs = snapshot.Outputs.GroupBy(output => output.DeviceId).OrderBy(group => group.Key)
            .Select(group => new DeviceSignals(new DeviceChoice(group.Key.ToString(CultureInfo.InvariantCulture), $"vJoy {group.Key}"),
                group.OrderBy(output => output.Kind).ThenBy(output => output.Index).Select(output =>
                    new Signal($"{output.Kind}{output.Index}", output.Kind == RuntimeOutputKind.Axis
                        ? GremlinOutput.AxisLabel(output.Index) : $"{output.Kind} {output.Index}", output.Kind, output.Value, output.Index)).ToArray()))
            .ToArray();
        _physical.Update(inputs);
        _virtual.Update(outputs);
        _keys.Visibility = snapshot.HeldKeys.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (snapshot.HeldKeys.Count > 0)
            _keys.Text = $"Keyboard · {string.Join(" + ", snapshot.HeldKeys.Select(key => $"0x{key.Code:X2}"))}";
    }

    private sealed record DeviceChoice(string Id, string Name);
    private sealed record DeviceSignals(DeviceChoice Device, Signal[] Signals);
    private sealed record Signal(string Id, string Name, RuntimeOutputKind Kind, double Value, int Index);
    private sealed record SignalDisplay(TextBlock Value, AxisMeter? Meter, Border? Button);

    private sealed class MonitorPane
    {
        private readonly ComboBox _picker = new() { DisplayMemberPath = nameof(DeviceChoice.Name) };
        private readonly StackPanel _signals = new();
        private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        private readonly TextBlock _empty;
        private readonly Dictionary<string, SignalDisplay> _displays = new(StringComparer.Ordinal);
        private DeviceChoice[] _choices = [];
        private string? _shownDevice;
        private string? _preferredDevice;
        private bool _selecting;

        public FrameworkElement Content { get; }

        public MonitorPane(string title, string empty)
        {
            var panel = new DockPanel();
            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 11) };
            var label = new TextBlock { Text = title, Margin = new Thickness(0, 0, 0, 8) };
            label.SetResourceReference(StyleProperty, "SectionTitle");
            header.Children.Add(label);
            AutomationProperties.SetName(_picker, title);
            header.Children.Add(_picker);
            DockPanel.SetDock(header, Dock.Top);
            panel.Children.Add(header);

            _empty = new TextBlock { Text = empty, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) };
            _empty.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            _scroll.Content = _signals;
            panel.Children.Add(new Grid { Children = { _empty, _scroll } });

            var frame = new Border
            {
                Child = panel, Padding = new Thickness(13), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7)
            };
            frame.SetResourceReference(Border.BackgroundProperty, "PanelBackground");
            frame.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
            Content = frame;
            _picker.SelectionChanged += (_, _) =>
            {
                if (!_selecting && _picker.SelectedItem is DeviceChoice device)
                    _preferredDevice = device.Id;
            };
        }

        public void Update(DeviceSignals[] groups)
        {
            var choices = groups.Select(group => group.Device).ToArray();
            if (!_choices.SequenceEqual(choices))
            {
                _choices = choices;
                _selecting = true;
                _picker.ItemsSource = choices;
                _picker.SelectedItem = choices.FirstOrDefault(choice => choice.Id == _preferredDevice) ?? choices.FirstOrDefault();
                _selecting = false;
            }

            var selected = _picker.SelectedItem as DeviceChoice;
            var device = groups.FirstOrDefault(group => group.Device.Id == selected?.Id);
            _picker.Visibility = _scroll.Visibility = device is null ? Visibility.Collapsed : Visibility.Visible;
            _empty.Visibility = device is null ? Visibility.Visible : Visibility.Collapsed;
            if (device is null)
            {
                _shownDevice = null;
                return;
            }

            if (_shownDevice != device.Device.Id || _displays.Count != device.Signals.Length ||
                device.Signals.Any(signal => !_displays.ContainsKey(signal.Id)))
                Rebuild(device);
            foreach (var signal in device.Signals)
            {
                var display = _displays[signal.Id];
                switch (signal.Kind)
                {
                    case RuntimeOutputKind.Axis:
                        display.Value.Text = signal.Value.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture);
                        display.Meter!.Record(signal.Value);
                        break;
                    case RuntimeOutputKind.Hat:
                        display.Value.Text = signal.Value < 0 ? "Center" : $"{signal.Value / 100:0}°";
                        break;
                    case RuntimeOutputKind.Button:
                        var button = display.Button!;
                        bool down = signal.Value > 0;
                        if (button.Tag is bool last && last == down)
                            break;
                        button.Tag = down;
                        button.SetResourceReference(Border.BackgroundProperty, down ? "Accent" : "ControlBackground");
                        display.Value.SetResourceReference(TextBlock.ForegroundProperty, down ? "CanvasBackground" : "TextSecondary");
                        AutomationProperties.SetHelpText(button, down ? "Pressed" : "Released");
                        break;
                }
            }
        }

        private void Rebuild(DeviceSignals device)
        {
            if (_shownDevice != device.Device.Id)
                _scroll.ScrollToTop();
            _shownDevice = device.Device.Id;
            _signals.Children.Clear();
            _displays.Clear();
            var buttons = new WrapPanel();
            foreach (var signal in device.Signals)
            {
                if (signal.Kind == RuntimeOutputKind.Button)
                {
                    if (buttons.Children.Count == 0)
                    {
                        _signals.Children.Add(new TextBlock { Text = "Buttons", Margin = new Thickness(0, 1, 0, 5) });
                        _signals.Children.Add(buttons);
                    }
                    var number = new TextBlock { Text = signal.Name["Button ".Length..], HorizontalAlignment = HorizontalAlignment.Center };
                    var chip = new Border
                    {
                        Child = number, Padding = new Thickness(4, 3, 4, 3), MinWidth = 28, CornerRadius = new CornerRadius(4),
                        Margin = new Thickness(0, 0, 4, 4), ToolTip = signal.Name
                    };
                    AutomationProperties.SetName(chip, signal.Name);
                    _displays.Add(signal.Id, new SignalDisplay(number, null, chip));
                    buttons.Children.Add(chip);
                    continue;
                }

                var row = new StackPanel { Margin = new Thickness(0, 0, 0, 9) };
                var line = new DockPanel();
                var value = new TextBlock { FontFamily = new FontFamily("Consolas"), Margin = new Thickness(8, 0, 0, 0) };
                value.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
                DockPanel.SetDock(value, Dock.Right);
                line.Children.Add(value);
                line.Children.Add(new TextBlock { Text = signal.Name });
                row.Children.Add(line);
                AxisMeter? meter = null;
                if (signal.Kind == RuntimeOutputKind.Axis)
                {
                    meter = new AxisMeter { Height = 24, Margin = new Thickness(0, 3, 0, 0), ToolTip = "Current value and recent movement" };
                    row.Children.Add(meter);
                }
                _displays.Add(signal.Id, new SignalDisplay(value, meter, null));
                _signals.Children.Add(row);
            }
        }
    }

    private sealed class AxisMeter : FrameworkElement
    {
        private readonly double[] _samples = new double[100];
        private int _next;
        private int _count;

        public void Record(double value)
        {
            _samples[_next] = Math.Clamp(value, -1, 1);
            _next = (_next + 1) % _samples.Length;
            _count = Math.Min(_count + 1, _samples.Length);
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (_count == 0 || ActualWidth <= 12 || ActualHeight <= 2)
                return;
            double height = ActualHeight;
            double barWidth = (ActualWidth - 8) * .48;
            double chartLeft = barWidth + 8;
            double center = barWidth / 2;
            double x = center + _samples[(_next + _samples.Length - 1) % _samples.Length] * center;
            var accent = (Brush)FindResource("Accent");
            var border = new Pen((Brush)FindResource("PanelBorder"), 1);
            var background = (Brush)FindResource("CanvasBackground");
            dc.DrawRoundedRectangle(background, null, new Rect(0, 7, barWidth, height - 14), 2, 2);
            dc.DrawRectangle(accent, null, new Rect(Math.Min(center, x), 8, Math.Abs(x - center), height - 16));
            dc.DrawLine(border, new Point(center, 5), new Point(center, height - 5));
            dc.DrawRoundedRectangle(background, null, new Rect(chartLeft, 0, ActualWidth - chartLeft, height), 3, 3);
            dc.DrawLine(border, new Point(chartLeft, height / 2), new Point(ActualWidth, height / 2));

            double step = (ActualWidth - chartLeft - 4) / (_samples.Length - 1);
            var path = new StreamGeometry();
            using (var trace = path.Open())
            {
                for (int sample = 0; sample < _count; sample++)
                {
                    int index = (_next - _count + sample + _samples.Length) % _samples.Length;
                    var point = new Point(ActualWidth - 2 - (_count - 1 - sample) * step,
                        height / 2 - _samples[index] * (height / 2 - 2));
                    if (sample == 0)
                        trace.BeginFigure(point, false, false);
                    else
                        trace.LineTo(point, true, false);
                }
            }
            dc.DrawGeometry(null, new Pen(accent, 1.2), path);
        }
    }
}
