using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VisualControlsBinder.Games;
using VisualControlsBinder.Runtime;
using VisualControlsBinder.Inputs;

namespace VisualControlsBinder.Planner;

public partial class NativePlayWindow : Window
{
    private readonly MainWindow _main;
    private RouteRow[] _routeRows = [];
    private DeviceTab[] _deviceTabs = [];
    private RuntimeRoute[] _copiedRoutes = [];
    private bool _refreshingTabs;
    private IReadOnlyDictionary<string, string> _names = new Dictionary<string, string>();

    internal NativePlayWindow(MainWindow main)
    {
        _main = main;
        InitializeComponent();
    }

    internal void SetPlan(string game, NativePlanSettings settings, IReadOnlyDictionary<string, string> names,
        int paired, int connected, bool selectedOutput, string? preferredDeviceSlot,
        IReadOnlyList<NativeReservationResolution> reservations,
        IReadOnlyList<NativePlanControl> controls, IReadOnlySet<string> importedSlots)
    {
        bool sameGame = GameName.Text == game;
        GameName.Text = game;
        _names = names;
        _routeRows = settings.Profile.Routes
            .Select(route =>
            {
                var sources = RuntimeStack.Sources(route).Distinct().ToArray();
                return new RouteRow(route,
                    string.Join(" + ", sources.Select(SourceName).Distinct()),
                    string.Join(" + ", sources.Select(SourceInput)),
                    Describe(route) + (route.Mode is { } mode && mode != settings.Profile.BaseMode ? $" · {mode}" : ""),
                    string.Join(" + ", RuntimeStack.Outputs(route).Select(Describe).Distinct()));
            }).Concat(reservations.Select(item => new RouteRow(null,
                names.GetValueOrDefault(item.Reservation.Address.Device, item.Reservation.Address.Device),
                $"{item.ControlName} · {item.Reservation.Address.Layer}" + (item.Signal is { } signal ? $" · {signal}" : ""),
                item.PendingReason is { } pending ? $"Reserved · {pending}" : "Direct · From learned input",
                item.Reservation.Output.ToString(), item.Reservation, ReservedSignal: item.Signal))).ToArray();
        var routedSources = settings.Profile.Routes.SelectMany(RuntimeStack.Sources).ToHashSet();
        var reservedControls = reservations.Select(item => (item.Reservation.Address.Device, item.Reservation.Address.Control)).ToHashSet();
        _routeRows = [.. _routeRows, .. controls.Where(control =>
                !reservedControls.Contains((control.Address.Device, control.Address.Control)) &&
                (control.Source is null || !routedSources.Contains(control.Source)))
            .Select(control => new RouteRow(null, names[control.Address.Device], control.Name,
                control.Description, "", Control: control))];
        UpdateDeviceTabs(names, importedSlots, sameGame ? (DeviceTabs.SelectedItem as DeviceTab)?.Slot ?? preferredDeviceSlot : preferredDeviceSlot);
        FilterRoutes();
        DeviceSummary.Text = $"{connected} connected · {paired} of {names.Count} paired\n" +
            $"{settings.VirtualDevices.Count} virtual device layouts saved";
        int pendingCount = reservations.Count(item => item.PendingReason is not null);
        if (pendingCount > 0)
            DeviceSummary.Text += $"\n{pendingCount} reserved vJoy outputs need attention";
        PatchBayButton.IsEnabled = selectedOutput;
    }

    internal void SetMessage(string message) => Message.Text = message;
    private string SourceName(RuntimeSource source) => _names.GetValueOrDefault(source.DeviceSlot, source.DeviceSlot);

    private static string SourceInput(RuntimeSource source) => InputSignal.Parse(source.Input)?.ToString() ?? source.Input.ToUpperInvariant();

    private void UpdateDeviceTabs(IReadOnlyDictionary<string, string> names, IReadOnlySet<string> importedSlots, string? selected)
    {
        var tabs = names.Select(device => new DeviceTab(device.Key, device.Value, TabLabel(device.Value),
            importedSlots.Contains(device.Key))).ToArray();
        _refreshingTabs = true;
        try
        {
            if (!_deviceTabs.SequenceEqual(tabs))
            {
                _deviceTabs = tabs;
                DeviceTabs.ItemsSource = tabs;
            }
            DeviceTabs.Visibility = tabs.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            DeviceTabs.SelectedItem = _deviceTabs.FirstOrDefault(tab => tab.Slot == selected) ?? _deviceTabs.FirstOrDefault();
        }
        finally { _refreshingTabs = false; }
    }

    private static string TabLabel(string name)
    {
        int separator = name.IndexOf(" — ", StringComparison.Ordinal);
        if (separator < 0)
            return name;
        var suffix = name[(separator + 3)..];
        int copyNumber = suffix.LastIndexOf(" · ", StringComparison.Ordinal);
        string copy = copyNumber < 0 ? "" : suffix[copyNumber..];
        if (suffix.StartsWith("LEFT", StringComparison.OrdinalIgnoreCase))
            return "Left" + copy + " · " + name[..separator];
        if (suffix.StartsWith("RIGHT", StringComparison.OrdinalIgnoreCase))
            return "Right" + copy + " · " + name[..separator];
        return name[..separator];
    }

    private void DeviceTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingTabs || !ReferenceEquals(e.Source, DeviceTabs))
            return;
        if (DeviceTabs.SelectedItem is { } selected && DeviceTabs.ItemContainerGenerator.ContainerFromItem(selected) is TabItem item)
            item.BringIntoView();
        FilterRoutes();
    }

    private void RouteFilterChanged(object sender, TextChangedEventArgs e) => FilterRoutes();

    private void FilterRoutes()
    {
        if (Routes is null || ConnectImportedButton is null)
            return;
        var current = Routes.SelectedItem as RouteRow;
        var filter = RouteFilter.Text.Trim();
        var selected = DeviceTabs.SelectedItem as DeviceTab;
        string? slot = selected?.Slot;
        ConnectImportedButton.Visibility = selected?.IsImported == true ? Visibility.Visible : Visibility.Collapsed;
        var forDevice = (slot is null ? _routeRows : _routeRows.Where(row => row.Reservation?.Address.Device == slot ||
            row.Control?.Address.Device == slot ||
            row.Route is { } route && ContainsDevice(route, slot)))
            .OrderBy(row => InputOrder(row, slot)).ToArray();
        var rows = filter.Length == 0 ? forDevice : forDevice.Where(row =>
            $"{row.Device} {row.Input} {row.Transform} {row.Output}".Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        Routes.ItemsSource = rows;
        if (current is not null)
            Routes.SelectedItem = rows.FirstOrDefault(row => current.Reservation is { } reserve
                ? row.Reservation?.Address == reserve.Address : current.Control is { } control
                    ? row.Control?.Address == control.Address : row.Route == current.Route);
        NoRoutes.Text = forDevice.Length == 0
            ? slot is null ? "Add a device from the Device Library or import a Gremlin profile." : "Add a route for this controller."
            : "No inputs match this filter.";
        NoRoutes.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RouteSummary.Text = filter.Length > 0 ? $"{rows.Length} of {forDevice.Length} inputs" :
            forDevice.Length == 1 ? "1 input" : $"{forDevice.Length} inputs";
        PasteRouteButton.IsEnabled = _copiedRoutes.Length > 0 && slot is not null;
    }

    private static (int Kind, int Index) InputOrder(RouteRow row, string? device)
    {
        var source = row.Route is { } route
            ? RuntimeStack.Sources(route).FirstOrDefault(input => device is null || input.DeviceSlot == device)
            : null;
        var signal = InputSignal.Parse(source?.Input) ?? row.Control?.Signal ?? row.ReservedSignal;
        string? kind = signal?.Kind ?? row.Control?.Kind ?? row.Reservation?.Output.Kind ??
            (source?.Input.StartsWith("hat", StringComparison.Ordinal) == true ? "hat" : null);
        return (InputSignal.KindOrder(kind), signal?.Index ?? int.MaxValue);
    }

    internal static string Describe(RuntimeOutput output) => output.Kind switch
    {
        RuntimeOutputKind.Keyboard when output.Macro is { } macro => $"Keyboard macro · {macro.Steps.Count} steps",
        RuntimeOutputKind.Keyboard => $"Keyboard · {string.Join("+", output.Keys.Select(key => $"0x{key.Code:X2}"))}",
        RuntimeOutputKind.Axis => $"vJoy {output.DeviceId} · {GremlinOutput.AxisLabel(output.Index)}",
        _ => $"vJoy {output.DeviceId} · {output.Kind} {output.Index}"
    };

    private static bool ContainsDevice(RuntimeRoute route, string slot) =>
        RuntimeStack.Sources(route).Any(source => source.DeviceSlot == slot);

    internal static string Describe(RuntimeRoute route) => route.Stack.Count > 0
        ? string.Join(" → ", route.Stack.Select(step => Describe(step.Transform))) : route.Script is { } script ? "Python · " + script.Name : DescribeTransform(route);

    private static string DescribeTransform(RuntimeRoute route) => route.Kind switch
    {
        RuntimeRouteKind.PassThrough when route.Curve is not null => "Response curve",
        RuntimeRouteKind.PassThrough => "Direct",
        RuntimeRouteKind.MergeAxes => "Merge axes",
        RuntimeRouteKind.SplitAxis => "Split axis",
        RuntimeRouteKind.AxisToButtons => route.SecondaryOutput is null
            ? $"Hold on {route.AxisButtonDirection.ToString().ToLowerInvariant()}" : "High / low holds",
        RuntimeRouteKind.AxisDeltaToButtons => "Movement pulses",
        RuntimeRouteKind.ButtonsToAxis => "Buttons to axis",
        RuntimeRouteKind.AxesToRelativeAxis => "Axes increase / decrease",
        RuntimeRouteKind.RelativeAxis => "Relative axis",
        RuntimeRouteKind.TapHold => "Tap / hold",
        RuntimeRouteKind.PulsedAxis => "Pulsed axis",
        _ => route.Kind.ToString()
    };

    private void RouteSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RemoveButton.IsEnabled = Routes.SelectedItem is RouteRow { Control: null };
        CopyRouteButton.IsEnabled = Routes.SelectedItem is RouteRow { Route: not null };
    }

    private async void ImportGremlin(object sender, RoutedEventArgs e) => await _main.ImportNativeGremlin(this);
    private void AddRoute(object sender, RoutedEventArgs e) =>
        SelectRoute(_main.EditNativeRoute(this, null, (DeviceTabs.SelectedItem as DeviceTab)?.Slot));
    private void EditRoute(object sender, RoutedEventArgs e)
    {
        if (e is MouseButtonEventArgs { OriginalSource: DependencyObject source } &&
            ItemsControl.ContainerFromElement(Routes, source) is not ListBoxItem)
            return;
        if (Routes.SelectedItem is RouteRow row)
            EditRow(row);
    }

    private void InlineEditRoute(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RouteRow row })
        {
            e.Handled = true;
            EditRow(row);
        }
    }

    private void EditRow(RouteRow row)
    {
        if (row.Reservation is { } reservation)
            _main.EditNativeOutputReservation(this, reservation);
        else if (row.Route is { } route)
            SelectRoute(_main.EditNativeRoute(this, route));
        else if (row.Control?.Source is { } source)
            SelectRoute(_main.EditNativeRoute(this, null, fixedSource: source));
    }

    private void CopyRoute(object sender, RoutedEventArgs e)
    {
        if (Routes.SelectedItem is not RouteRow { Route: { } selected })
            return;
        _copiedRoutes = _routeRows.Select(row => row.Route).OfType<RuntimeRoute>().Where(route =>
            route.Source == selected.Source && route.Mode == selected.Mode).ToArray();
        PasteRouteButton.IsEnabled = DeviceTabs.SelectedItem is not null;
        SetMessage($"Copied settings for {SourceInput(selected.Source)}.");
    }

    private void PasteRoute(object sender, RoutedEventArgs e)
    {
        if (DeviceTabs.SelectedItem is not DeviceTab device)
            return;
        SelectRoute(_main.PasteNativeRoutes(this, device.Slot, _copiedRoutes,
            (Routes.SelectedItem as RouteRow)?.Route));
    }

    private void SelectRoute(RuntimeRoute? route)
    {
        if (route is null)
            return;
        if (DeviceTabs.SelectedItem is not DeviceTab current || !ContainsDevice(route, current.Slot))
            DeviceTabs.SelectedItem = _deviceTabs.FirstOrDefault(tab => tab.Slot == route.Source.DeviceSlot);
        var row = Routes.Items.OfType<RouteRow>().FirstOrDefault(item => item.Route == route);
        if (row is null && RouteFilter.Text.Length > 0)
        {
            RouteFilter.Clear();
            row = Routes.Items.OfType<RouteRow>().FirstOrDefault(item => item.Route == route);
        }
        if (row is not null)
        {
            Routes.SelectedItem = row;
            Routes.ScrollIntoView(row);
        }
    }

    private void RemoveRoute(object sender, RoutedEventArgs e)
    {
        if (Routes.SelectedItem is RouteRow { Reservation: { } reservation })
            _main.RemoveNativeOutputReservation(reservation);
        else if (Routes.SelectedItem is RouteRow { Route: { } route })
            _main.RemoveNativeRoute(route);
    }

    private void ConnectImportedController(object sender, RoutedEventArgs e)
    {
        if (DeviceTabs.SelectedItem is DeviceTab { IsImported: true } tab)
            _main.ConnectImportedNativeController(this, tab.Slot, tab.Name);
    }
    private async void VirtualDevices(object sender, RoutedEventArgs e) => await _main.EditNativeVirtualDevices(this);
    private void OpenScripts(object sender, RoutedEventArgs e) => _main.EditNativeScripts(this);

    private void OpenPatchBay(object sender, RoutedEventArgs e) => _main.OpenPatchBay(sender, e);
    private void EditModes(object sender, RoutedEventArgs e) => _main.EditNativeModes(this);

    private sealed record DeviceTab(string Slot, string Name, string Label, bool IsImported);
    private sealed record RouteRow(RuntimeRoute? Route, string Device, string Input, string Transform, string Output,
        NativeOutputReservation? Reservation = null, NativePlanControl? Control = null, InputSignal? ReservedSignal = null)
    {
        public bool CanEdit => Control is null || Control.Source is not null;
        public string EditAction => Reservation is not null ? "Edit…" : Control is not null ? "Map…" : "Edit…";
    }
}

internal sealed record NativePlanControl(ControlAddress Address, string Name, string Description, RuntimeSource? Source,
    string Kind, InputSignal? Signal);
