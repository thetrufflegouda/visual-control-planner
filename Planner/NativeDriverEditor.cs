using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder.Planner;

internal static class NativeDriverEditor
{
    private static readonly string[] AxisNames = ["X", "Y", "Z", "Rx", "Ry", "Rz", "Slider 1", "Slider 2"];

    public static NativePlanSettings? EditVirtual(Window owner, NativePlanSettings settings, DriverVJoyState current)
    {
        var window = EditorWindow(owner, "vJoy Settings", 700);
        var body = new StackPanel { Margin = new Thickness(0, 0, 9, 0) };
        var enabled = Choice(["Keep Windows setting", "Enable vJoy for this plan", "Disable vJoy for this plan"],
            settings.VJoyEnabled is true ? 1 : settings.VJoyEnabled is false ? 2 : 0, "vJoy driver state");
        enabled.ToolTip = "Use the current Windows driver setting, or have this plan enable or disable vJoy.";
        enabled.Width = 260;
        enabled.HorizontalAlignment = HorizontalAlignment.Left;
        body.Children.Add(Label(current.Installed ? current.Enabled ? "vJoy is enabled in Windows." : "vJoy is disabled in Windows."
            : "vJoy is unavailable. You can prepare this plan before installing it."));
        body.Children.Add(enabled);
        body.Children.Add(Label("Save to plan also applies vJoy changes in Windows when the driver is installed. Close the game before changing a layout."));

        var layouts = current.Devices.ToDictionary(device => device.Id);
        var staged = settings.VirtualDevices.ToDictionary(device => device.Id);
        var rows = Enumerable.Range(1, 16).Select(id =>
        {
            layouts.TryGetValue(id, out var existing);
            staged.TryGetValue(id, out var pending);
            return AddVirtualRow(body, id, existing, pending, settings.DisabledVirtualDevices.Contains(id));
        }).ToArray();
        foreach (var row in rows)
            row.Action.SelectionChanged += (_, _) =>
            {
                if (row.Action.SelectedIndex == 1)
                    enabled.SelectedIndex = 1;
            };

        return ShowEditor(window, body, () =>
        {
            var configuration = new List<DriverVJoyDevice>();
            var removal = new List<int>();
            foreach (var row in rows)
            {
                if (row.Action.SelectedIndex == 2)
                    removal.Add(row.Id);
                if (row.Action.SelectedIndex != 1)
                    continue;
                if (!int.TryParse(row.Buttons.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int buttons) || buttons > 128 ||
                    !int.TryParse(row.Hats.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int hats) || hats > 4)
                    throw new InvalidOperationException($"vJoy {row.Id} needs a button count from 0 to 128 and a hat count from 0 to 4.");
                var axes = row.Axes.Select((axis, index) => (axis, index)).Where(item => item.axis.IsChecked is true)
                    .Select(item => item.index + 1).ToArray();
                if (axes.Length + buttons + hats == 0)
                    throw new InvalidOperationException($"Add at least one control to vJoy {row.Id}.");
                configuration.Add(new DriverVJoyDevice(row.Id, buttons, axes, hats, row.HatType.SelectedIndex == 0,
                    row.PendingEffects));
            }
            return settings with
            {
                VJoyEnabled = enabled.SelectedIndex switch { 1 => true, 2 => false, _ => null },
                VirtualDevices = configuration,
                DisabledVirtualDevices = removal
            };
        });
    }

    public static NativePlanSettings? EditVisibility(Window owner, NativePlanSettings settings,
        IReadOnlyDictionary<string, string> slots, IReadOnlyDictionary<string, Guid> pairings,
        IReadOnlyList<DriverHidHideDevice> devices, DriverHidHideState current,
        IReadOnlyList<string> detectedGameExecutables, string? liveStatusMessage = null, bool hasSpaceMouse = false)
    {
        var window = EditorWindow(owner, "HidHide Settings", 760);
        window.MinWidth = 560;
        var body = new StackPanel { Margin = new Thickness(0, 0, 9, 0) };
        body.Children.Add(Label(liveStatusMessage ?? (current.Available
            ? current.Active ? "HidHide is active in Windows." : "HidHide is installed and currently inactive."
            : "HidHide is unavailable. You can still choose which controllers this plan should hide.")));
        body.Children.Add(Label(current.Available && !current.Inverse
            ? "HidHide will hide checked controllers from all programs except its allowed apps. VCP keeps access while the plan is active."
            : "Check the physical controllers you want to hide from the game when you activate this plan. " +
              "To show only vJoy from this setup, check every controller you route through vJoy."));

        string? chosenExecutable = settings.GameExecutable;
        // Importing a file-based game can already have supplied its executable.
        // Returning to automatic detection must keep that binding source intact.
        var source = settings.CustomActionOrigin?.Executable;
        if (string.Equals(source, chosenExecutable, StringComparison.OrdinalIgnoreCase))
            chosenExecutable = null;
        if (detectedGameExecutables.Count > 0 && !File.Exists(chosenExecutable))
            chosenExecutable = null;
        var target = new StackPanel();
        var heading = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold };
        target.Children.Add(heading);
        var targetPath = Secondary("");
        targetPath.Margin = new Thickness(0, 0, 0, 8);
        AutomationProperties.SetLiveSetting(targetPath, AutomationLiveSetting.Polite);
        target.Children.Add(targetPath);
        var targetActions = new WrapPanel();
        var browse = new Button { Margin = new Thickness(0, 0, 8, 4) };
        var automatic = new Button { Content = "Use automatic detection", Margin = new Thickness(0, 0, 0, 4),
            ToolTip = "Clear the manually selected program and let VCP look for the game on activation." };
        void RefreshTarget()
        {
            bool manual = chosenExecutable is not null && File.Exists(chosenExecutable);
            bool found = detectedGameExecutables.Count > 0;
            heading.Text = manual ? "Game executable · manual" : found ? "Game detected automatically" : "Game not found";
            targetPath.Text = manual ? chosenExecutable! : found ? string.Join(Environment.NewLine, detectedGameExecutables)
                : "Choose the game executable if it’s installed. VCP will check again on activation.";
            targetPath.ToolTip = targetPath.Text;
            browse.Content = manual ? "Change executable…" : found ? "Override…" : "Choose executable…";
            browse.ToolTip = found ? "Use one specific game executable instead of automatic detection."
                : "Choose the program that receives controller input in the game.";
            automatic.Visibility = chosenExecutable is null ? Visibility.Collapsed : Visibility.Visible;
        }
        browse.Click += (_, _) =>
        {
            var picker = new OpenFileDialog { Title = "Choose the game executable", Filter = "Windows application (*.exe)|*.exe" };
            if (Path.GetDirectoryName(chosenExecutable ?? detectedGameExecutables.FirstOrDefault()) is { } directory && Directory.Exists(directory))
                picker.InitialDirectory = directory;
            if (picker.ShowDialog(window) == true)
            {
                chosenExecutable = picker.FileName;
                RefreshTarget();
            }
        };
        automatic.Click += (_, _) =>
        {
            chosenExecutable = null;
            RefreshTarget();
        };
        RefreshTarget();
        targetActions.Children.Add(browse);
        targetActions.Children.Add(automatic);
        target.Children.Add(targetActions);
        body.Children.Add(Card(target));

        var (table, collect) = VisibilityDeviceTable(settings, slots, pairings, devices, current.HiddenDevices);
        body.Children.Add(Card(table));
        CheckBox? pauseThreeDxWare = null;
        if (hasSpaceMouse || !settings.PauseThreeDxWare)
        {
            var spaceMouse = new StackPanel();
            pauseThreeDxWare = Check("Close 3DxWare while this plan is active", settings.PauseThreeDxWare);
            AutomationProperties.SetName(pauseThreeDxWare, "Close 3DxWare while this plan is active");
            spaceMouse.Children.Add(pauseThreeDxWare);
            var note = Secondary("Stops 3DxWare's keyboard and mouse emulation reaching the game alongside VCP. " +
                "Deactivate starts 3DxWare again. Leave this off to keep 3DxWare running for other apps.");
            note.Margin = new Thickness(24, 2, 0, 0);
            spaceMouse.Children.Add(note);
            body.Children.Add(Card(spaceMouse));
        }
        return ShowEditor(window, body, () => collect() with
        {
            GameExecutable = chosenExecutable ?? (File.Exists(source) ? source : null),
            PauseThreeDxWare = pauseThreeDxWare?.IsChecked ?? settings.PauseThreeDxWare
        });
    }

    internal static (Grid Table, Func<NativePlanSettings> Collect) VisibilityDeviceTable(NativePlanSettings settings,
        IReadOnlyDictionary<string, string> slots, IReadOnlyDictionary<string, Guid> pairings,
        IReadOnlyList<DriverHidHideDevice> devices, IReadOnlyList<string> hiddenDevices)
    {
        var instanceComparer = StringComparer.OrdinalIgnoreCase;
        var planDevices = slots.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var slot in settings.HiddenSlots.Where(slot => !planDevices.ContainsKey(slot)))
            planDevices.Add(slot, slot);

        var devicesByPairing = devices.ToLookup(device => device.DirectInputId, device => device.InstanceId);
        var instancesBySlot = pairings.ToDictionary(pair => pair.Key, pair => devicesByPairing[pair.Value].ToArray(), StringComparer.Ordinal);
        var currentInstances = instancesBySlot.Values.SelectMany(ids => ids).ToHashSet(instanceComparer);
        var locallyHidden = settings.HiddenInstances.ToHashSet(instanceComparer);
        var alreadyListed = hiddenDevices.ToHashSet(instanceComparer);
        foreach (var (slot, instances) in instancesBySlot)
            if (instances.Any(alreadyListed.Contains) && planDevices.TryGetValue(slot, out string? name))
                planDevices[slot] = $"{name} · already listed in HidHide";
        var currentLocalSelections = instancesBySlot.Where(pair => pair.Value.Any(locallyHidden.Contains))
            .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        var currentSelections = settings.HiddenSlots.Concat(currentLocalSelections).ToHashSet(StringComparer.Ordinal);
        var (planColumn, slotChoices) = VisibilityColumn("CURRENT DEVICES", "Pair these controllers on each PC.", planDevices,
            currentSelections, "Add a controller to the plan to choose it here.");

        var localDevices = devices.Where(device => !currentInstances.Contains(device.InstanceId))
            .DistinctBy(device => device.InstanceId, instanceComparer)
            .ToDictionary(device => device.InstanceId, device => alreadyListed.Contains(device.InstanceId)
                ? $"{device.Name} · already listed in HidHide" : device.Name, instanceComparer);
        foreach (var instance in settings.HiddenInstances.Where(instance => !currentInstances.Contains(instance)))
            localDevices.TryAdd(instance, $"Disconnected controller · {instance}");
        var (otherColumn, localChoices) = VisibilityColumn("OTHER", "These selections apply only on this PC.", localDevices,
            locallyHidden, "No other controllers detected.");

        var table = new Grid();
        table.ColumnDefinitions.Add(new ColumnDefinition());
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(25) });
        table.ColumnDefinitions.Add(new ColumnDefinition());
        table.Children.Add(planColumn);
        var divider = new Border { Width = 1, Background = Brush("PanelBorder"), HorizontalAlignment = HorizontalAlignment.Center };
        Grid.SetColumn(divider, 1);
        table.Children.Add(divider);
        Grid.SetColumn(otherColumn, 2);
        table.Children.Add(otherColumn);
        return (table, Collect);

        NativePlanSettings Collect()
        {
            var checkedSlots = slotChoices.Where(choice => choice.Check.IsChecked is true).Select(choice => choice.Id).ToHashSet(StringComparer.Ordinal);
            var keptPairedInstances = instancesBySlot.Where(pair => checkedSlots.Contains(pair.Key))
                .SelectMany(pair => pair.Value).ToHashSet(instanceComparer);
            return settings with
            {
                // Keep saved Windows selections local when the paired controller's row is left checked.
                HiddenSlots = planDevices.Keys.Where(slot => checkedSlots.Contains(slot) &&
                    (settings.HiddenSlots.Contains(slot, StringComparer.Ordinal) || !currentLocalSelections.Contains(slot))).ToArray(),
                HiddenInstances = settings.HiddenInstances.Where(keptPairedInstances.Contains)
                    .Concat(localChoices.Where(choice => choice.Check.IsChecked is true).Select(choice => choice.Id))
                    .Distinct(instanceComparer).ToArray()
            };
        }
    }

    private static VirtualRow AddVirtualRow(StackPanel body, int id, DriverVJoyDevice? existing, DriverVJoyDevice? pending, bool remove)
    {
        var fields = new StackPanel();
        var buttons = new TextBox { Text = (pending?.Buttons ?? existing?.Buttons ?? 32).ToString(CultureInfo.InvariantCulture), Width = 64 };
        var hats = new TextBox { Text = (pending?.Hats ?? existing?.Hats ?? 0).ToString(CultureInfo.InvariantCulture), Width = 52 };
        var hatType = Choice(["Continuous (8 directions)", "Discrete (4 directions)"],
            (pending?.ContinuousHats ?? existing?.ContinuousHats ?? true) ? 0 : 1, $"vJoy {id} hat type");
        hatType.Width = 196;
        var counts = new WrapPanel { Margin = new Thickness(0, 10, 0, 4) };
        AddField(counts, "Buttons", buttons, $"vJoy {id} button count");
        AddField(counts, "Hats", hats, $"vJoy {id} hat count");
        AddField(counts, "Hat type", hatType, $"vJoy {id} hat type");
        fields.Children.Add(counts);
        var axisGroup = new WrapPanel { Margin = new Thickness(0, 4, 0, 3) };
        axisGroup.Children.Add(new TextBlock { Text = "Axes", Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center });
        var axes = AxisNames.Select((name, index) =>
        {
            var axis = Check(name, (pending?.Axes ?? existing?.Axes ?? [1, 2, 3, 4, 5, 6, 7, 8]).Contains(index + 1));
            axis.Margin = new Thickness(0, 2, 11, 2);
            axisGroup.Children.Add(axis);
            return axis;
        }).ToArray();
        fields.Children.Add(axisGroup);

        var content = new StackPanel();
        var header = new DockPanel();
        var action = Choice(["Keep Windows setting", "Enable and set layout", "Disable this device"], pending is not null ? 1 : remove ? 2 : 0,
            $"vJoy {id} plan action");
        action.ToolTip = "Choose whether this individual vJoy device keeps its Windows settings, uses a layout from this plan, or is disabled.";
        action.Width = 205;
        DockPanel.SetDock(action, Dock.Right);
        header.Children.Add(action);
        var heading = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        heading.Children.Add(new TextBlock { Text = $"vJoy {id}", FontWeight = FontWeights.SemiBold });
        heading.Children.Add(Secondary(existing is null ? "No device reported" :
            $"{existing.Buttons} buttons · {existing.Axes.Count} axes · {existing.Hats} hats"));
        header.Children.Add(heading);
        fields.Visibility = action.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        action.SelectionChanged += (_, _) => fields.Visibility = action.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        content.Children.Add(header);
        content.Children.Add(fields);
        body.Children.Add(Card(content));
        return new VirtualRow(id, action, buttons, hats, hatType, axes, pending?.ForceFeedbackEffects);
    }

    private static (StackPanel Panel, IReadOnlyList<(string Id, CheckBox Check)> Checks) VisibilityColumn(
        string title, string help, IReadOnlyDictionary<string, string> choices, IReadOnlySet<string> selected, string noChoices)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(Label(help));
        if (choices.Count == 0)
            panel.Children.Add(Secondary(noChoices));
        var duplicateNames = choices.Values.GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var checks = new List<(string, CheckBox)>();
        foreach (var (id, name) in choices)
        {
            var label = duplicateNames.Contains(name) ? $"{name} · {id}" : name;
            var choice = Check(label, selected.Contains(id));
            choice.ToolTip = id;
            choice.Margin = new Thickness(0, 2, 0, 5);
            panel.Children.Add(choice);
            checks.Add((id, choice));
        }
        return (panel, checks);
    }

    private static Window EditorWindow(Window owner, string title, double width) => new()
    {
        Owner = owner, Title = title, Icon = owner.Icon, Width = width, Height = 680,
        MinWidth = 490, MinHeight = 360, FontFamily = new FontFamily("Segoe UI"), FontSize = 14,
        Background = Brush("WindowBackground"), Foreground = Brush("TextPrimary"), WindowStartupLocation = WindowStartupLocation.CenterOwner,
        ShowInTaskbar = false
    };

    private static NativePlanSettings? ShowEditor(Window window, StackPanel body, Func<NativePlanSettings> collect)
    {
        NativePlanSettings? result = null;
        var frame = new DockPanel { Margin = new Thickness(20) };
        var title = new TextBlock { Text = window.Title, FontWeight = FontWeights.SemiBold, FontSize = 25, Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(title, Dock.Top);
        frame.Children.Add(title);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(buttons, Dock.Right);
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var save = new Button { Content = "Save to plan", IsDefault = true, Style = (Style)Application.Current.FindResource("PrimaryButton") };
        var error = Secondary("");
        error.Foreground = Brush("ShiftAccent");
        error.Margin = new Thickness(0, 0, 12, 0);
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        save.Click += (_, _) =>
        {
            try
            {
                result = collect();
                window.DialogResult = true;
            }
            catch (InvalidOperationException problem) { error.Text = problem.Message; }
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        footer.Children.Add(buttons);
        footer.Children.Add(error);
        frame.Children.Add(footer);
        frame.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        window.Content = frame;
        return window.ShowDialog() is true ? result : null;
    }

    private static Border Card(UIElement content) => new()
    {
        Background = Brush("PanelBackground"), BorderBrush = Brush("PanelBorder"), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 4, 0, 4),
        Child = content
    };

    private static TextBlock Label(string text)
    {
        var label = Secondary(text);
        label.Margin = new Thickness(0, 5, 0, 7);
        return label;
    }

    private static TextBlock Secondary(string text) => new()
    {
        Text = text, Style = (Style)Application.Current.FindResource("SecondaryText"), FontSize = 12
    };

    private static ComboBox Choice(string[] choices, int index, string automationName)
    {
        var choice = new ComboBox { ItemsSource = choices, SelectedIndex = index };
        AutomationProperties.SetName(choice, automationName);
        return choice;
    }

    private static CheckBox Check(string title, bool value) => new()
    {
        Content = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap }, IsChecked = value, Foreground = Brush("TextPrimary"),
        VerticalAlignment = VerticalAlignment.Center
    };

    private static void AddField(WrapPanel panel, string label, Control field, string automationName)
    {
        var group = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 12, 4) };
        group.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
        AutomationProperties.SetName(field, automationName);
        group.Children.Add(field);
        panel.Children.Add(group);
    }

    private static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);

    private sealed record VirtualRow(int Id, ComboBox Action, TextBox Buttons, TextBox Hats, ComboBox HatType,
        CheckBox[] Axes, IReadOnlyList<string>? PendingEffects);
}
