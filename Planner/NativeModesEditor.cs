using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder.Planner;

internal sealed class NativeModesEditor : Window
{
    private readonly IReadOnlyDictionary<string, string> devices;
    private readonly ListBox modeList = new();
    private readonly ListBox shiftList = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly string? visualShiftName;
    private RuntimeProfile profile;

    public static RuntimeProfile? Edit(Window owner, RuntimeProfile profile, IReadOnlyDictionary<string, string> devices,
        string? visualShiftName = null)
    {
        var dialog = new NativeModesEditor(owner, profile, devices, visualShiftName);
        return dialog.ShowDialog() == true ? dialog.profile : null;
    }

    private NativeModesEditor(Window owner, RuntimeProfile original, IReadOnlyDictionary<string, string> devices, string? visualShiftName)
    {
        Owner = owner;
        Title = "Modes and shift";
        Width = 640;
        Height = 625;
        MinWidth = 475;
        MinHeight = 475;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        Background = owner.Background;
        this.devices = devices;
        this.visualShiftName = visualShiftName;
        profile = original.Modes.Any(mode => mode.Name == original.BaseMode) ? original :
            original with { Modes = [new RuntimeMode(original.BaseMode), .. original.Modes] };

        var layout = new DockPanel { Margin = new Thickness(20) };
        var title = new TextBlock { Text = "MODES AND SHIFT", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(title, Dock.Top);
        layout.Children.Add(title);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        footer.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 6, 0) });
        var save = Button("Save modes", () => { if (Validate(profile)) DialogResult = true; });
        save.IsDefault = true;
        save.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        footer.Children.Add(save);
        layout.Children.Add(footer);
        status.SetResourceReference(TextBlock.ForegroundProperty, "ShiftAccent");
        DockPanel.SetDock(status, Dock.Bottom);
        layout.Children.Add(status);

        var sections = new Grid();
        sections.RowDefinitions.Add(new RowDefinition());
        sections.RowDefinitions.Add(new RowDefinition());
        var modes = Section("Modes", modeList, Button("Add", () => ChangeMode(null), "Create another layer of input mappings."),
            Button("Edit", () => { if (SelectedMode is { } mode) ChangeMode(mode); }, "Change the selected mode and its parent mode."),
            Button("Set as startup", SetStartupMode, "Use the selected mode when you activate the plan."),
            Button("Remove", RemoveMode));
        sections.Children.Add(modes);
        var shifts = Section("Mode switches", shiftList,
            Button("Add", () => ChangeSwitch(null), "Assign a physical input that switches between mapping layers."),
            Button("Edit", () => { if (SelectedShift is { } shift) ChangeSwitch(shift); }, "Change the input or mode for the selected switch."),
            Button("Remove", RemoveSwitch));
        Grid.SetRow(shifts, 1);
        sections.Children.Add(shifts);
        layout.Children.Add(sections);
        Content = layout;
        Refresh();
    }

    private RuntimeMode? SelectedMode => (modeList.SelectedItem as ModeRow)?.Mode;
    private RuntimeShift? SelectedShift => (shiftList.SelectedItem as ShiftRow)?.Shift;

    private void Refresh(string? selectedMode = null, RuntimeShift? selectedShift = null)
    {
        selectedMode ??= SelectedMode?.Name;
        selectedShift ??= SelectedShift;
        var modes = profile.Modes.Select(mode => new ModeRow(mode, mode.Name == profile.BaseMode)).ToArray();
        modeList.ItemsSource = modes;
        modeList.SelectedItem = modes.FirstOrDefault(row => row.Mode.Name == selectedMode);
        if (modeList.SelectedIndex == -1)
            modeList.SelectedIndex = 0;
        var shifts = profile.Shifts.Select(shift => new ShiftRow(shift, devices.GetValueOrDefault(shift.Source.DeviceSlot, shift.Source.DeviceSlot))).ToArray();
        shiftList.ItemsSource = shifts;
        shiftList.SelectedItem = shifts.FirstOrDefault(row => row.Shift == selectedShift);
        if (shiftList.SelectedIndex == -1 && shifts.Length > 0)
            shiftList.SelectedIndex = 0;
    }

    private void ChangeMode(RuntimeMode? existing)
    {
        if (existing is not null && existing.Name == visualShiftName)
        {
            status.Text = "Manage the VCP Shift layer from the visual planner.";
            return;
        }
        var name = new TextBox { Text = existing?.Name ?? "" };
        var parentItems = new[] { new ParentChoice(null) }.Concat(profile.Modes.Where(mode => mode.Name != existing?.Name && mode.Name != visualShiftName)
            .Select(mode => new ParentChoice(mode.Name))).ToArray();
        var parents = new ComboBox { ItemsSource = parentItems, SelectedItem = parentItems.FirstOrDefault(choice => choice.Name == existing?.Parent) ?? parentItems[0] };
        var form = new StackPanel();
        AddField(form, "Mode name", name);
        AddField(form, "Inherit from", parents);
        if (!ReviewWindow.Show(this, existing is null ? "Add mode" : "Edit mode", form, "Save mode", 455, 300))
            return;
        string selectedName = name.Text.Trim();
        if (selectedName.Length == 0 || selectedName == visualShiftName ||
            profile.Modes.Any(mode => mode != existing && mode.Name == selectedName))
        {
            status.Text = "Enter a unique mode name.";
            return;
        }
        string? parentName = (parents.SelectedItem as ParentChoice)?.Name;
        var next = new RuntimeMode(selectedName, parentName);
        RuntimeProfile proposal;
        if (existing is null)
        {
            proposal = profile with { Modes = [.. profile.Modes, next] };
        }
        else
        {
            string? Rename(string? value) => value == existing.Name ? selectedName : value;
            proposal = profile with
            {
                BaseMode = Rename(profile.BaseMode)!,
                Modes = profile.Modes.Select(mode => mode == existing ? next : mode with { Parent = Rename(mode.Parent) }).ToArray(),
                Routes = profile.Routes.Select(route => route with { Mode = Rename(route.Mode) }).ToArray(),
                Shifts = profile.Shifts.Select(shift => shift with { TargetMode = Rename(shift.TargetMode)!, SourceMode = Rename(shift.SourceMode) }).ToArray()
            };
        }
        Apply(proposal, selectedMode: selectedName);
    }

    private void SetStartupMode()
    {
        if (SelectedMode is { } mode && mode.Name != visualShiftName)
            Apply(profile with
            {
                BaseMode = mode.Name,
                Routes = profile.Routes.Select(route => route.Mode is null ? route with { Mode = profile.BaseMode } : route).ToArray()
            }, selectedMode: mode.Name);
    }

    private void RemoveMode()
    {
        if (SelectedMode is not { } mode)
            return;
        if (mode.Name == profile.BaseMode || mode.Name == visualShiftName || profile.Modes.Any(other => other.Parent == mode.Name) ||
            profile.Routes.Any(route => route.Mode == mode.Name) || profile.Shifts.Any(shift => shift.TargetMode == mode.Name || shift.SourceMode == mode.Name))
        {
            status.Text = "This mode is in use. Change its routes, switches, inheritance, or startup setting before removing it.";
            return;
        }
        Apply(profile with { Modes = profile.Modes.Where(item => item != mode).ToArray() });
    }

    private void ChangeSwitch(RuntimeShift? existing)
    {
        if (devices.Count == 0)
        {
            status.Text = "Add a physical controller to the plan before creating a mode switch.";
            return;
        }
        var modes = profile.Modes.Where(mode => mode.Name != visualShiftName).Select(mode => mode.Name).ToArray();
        if (NativeRouteEditor.EditShift(this, existing, devices, modes) is not { } updated)
            return;
        IReadOnlyList<RuntimeShift> shifts = existing is null ? [.. profile.Shifts, updated] :
            profile.Shifts.Select(shift => shift == existing ? updated : shift).ToArray();
        Apply(profile with { Shifts = shifts }, selectedShift: updated);
    }

    private void RemoveSwitch()
    {
        if (SelectedShift is { } shift)
            Apply(profile with { Shifts = profile.Shifts.Where(item => item != shift).ToArray() });
    }

    private void Apply(RuntimeProfile proposed, string? selectedMode = null, RuntimeShift? selectedShift = null)
    {
        if (!Validate(proposed))
            return;
        profile = proposed;
        Refresh(selectedMode, selectedShift);
    }

    private bool Validate(RuntimeProfile candidate)
    {
        try
        {
            var validation = candidate;
            if (visualShiftName is { } name && !candidate.Modes.Any(mode => mode.Name == name))
                validation = candidate with { Modes = [.. candidate.Modes, new RuntimeMode(name, candidate.BaseMode)] };
            _ = new RuntimeEvaluator(validation);
            status.Text = "";
            return true;
        }
        catch (InvalidDataException error)
        {
            status.Text = error.Message;
            return false;
        }
    }

    private static DockPanel Section(string title, ListBox list, params Button[] buttons)
    {
        var section = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var header = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 5) };
        DockPanel.SetDock(header, Dock.Top);
        section.Children.Add(header);
        var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        foreach (var button in buttons)
        {
            button.Margin = new Thickness(0, 0, 6, 0);
            actions.Children.Add(button);
        }
        section.Children.Add(actions);
        AutomationProperties.SetName(list, title);
        section.Children.Add(list);
        return section;
    }

    private static Button Button(string title, Action action, string? tooltip = null)
    {
        var button = new Button { Content = title, ToolTip = tooltip };
        button.Click += (_, _) => action();
        return button;
    }

    private static void AddField(Panel form, string label, FrameworkElement field)
    {
        form.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 5, 0, 4) });
        AutomationProperties.SetName(field, label);
        form.Children.Add(field);
    }

    private sealed record ParentChoice(string? Name)
    {
        public override string ToString() => Name ?? "No parent";
    }

    private sealed record ModeRow(RuntimeMode Mode, bool Startup)
    {
        public override string ToString() => Mode.Name + (Startup ? " · Startup" : "") +
            (Mode.Parent is { } parent ? $" · Inherits {parent}" : "");
    }

    private sealed record ShiftRow(RuntimeShift Shift, string DeviceName)
    {
        public override string ToString() => $"{DeviceName} · {Shift.Source.Input} · {Shift.Kind} to {Shift.TargetMode}" +
            (Shift.SourceMode is { } mode ? $" from {mode}" : "");
    }
}
