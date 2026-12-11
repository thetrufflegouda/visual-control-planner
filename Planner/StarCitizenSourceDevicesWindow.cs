using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using VisualControlsBinder.Games;

namespace VisualControlsBinder.Planner;

internal sealed record StarCitizenSourceDeviceChoice(string SlotId, string DisplayName);

internal static class StarCitizenSourceDevicesWindow
{
    public static IReadOnlyDictionary<int, string>? Choose(Window owner, IReadOnlyList<StarCitizenDevice> slots,
        IReadOnlyList<StarCitizenSourceDeviceChoice> choices, IReadOnlyDictionary<int, string> recommended)
    {
        if (slots.Count == 0)
            return new Dictionary<int, string>();

        var window = new Window
        {
            Owner = owner, Title = "Match Star Citizen devices", Width = 696, Height = 442,
            MinWidth = 520, MinHeight = 320, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, FontFamily = owner.FontFamily, FontSize = owner.FontSize, Background = owner.Background
        };
        var content = new DockPanel { Margin = new Thickness(18) };
        window.Content = content;

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(new TextBlock
        {
            Text = "MATCH STAR CITIZEN DEVICES", FontSize = 19, FontWeight = FontWeights.SemiBold
        });
        header.Children.Add(Secondary("Choose the controller in your plan that produced each joystick slot in the Star Citizen profile.",
            new Thickness(0, 5, 0, 0)));
        DockPanel.SetDock(header, Dock.Top);
        content.Children.Add(header);

        var status = Secondary("", new Thickness(0, 0, 12, 0));
        status.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var apply = new Button { Content = "Use these devices", IsDefault = true,
            ToolTip = "Use these matches to transfer the selected Star Citizen profile’s controls to the new vJoy plan." };
        apply.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(cancel);
        buttons.Children.Add(apply);
        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(status);
        DockPanel.SetDock(footer, Dock.Bottom);
        content.Children.Add(footer);

        var options = new[] { new StarCitizenSourceDeviceChoice("", "Choose a plan device…") }.Concat(choices).ToArray();
        var recommendations = slots.Where(slot => recommended.ContainsKey(slot.Instance))
            .ToLookup(slot => recommended[slot.Instance], StringComparer.Ordinal);
        var list = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        content.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var rows = new List<(int Instance, ComboBox Picker)>();
        foreach (var slot in slots.OrderBy(slot => slot.Instance))
        {
            string label = $"Joystick {slot.Instance}";
            string product = ProductName(slot);
            var picker = new ComboBox
            {
                ItemsSource = options, DisplayMemberPath = nameof(StarCitizenSourceDeviceChoice.DisplayName),
                SelectedValuePath = nameof(StarCitizenSourceDeviceChoice.SlotId), SelectedIndex = 0, VerticalAlignment = VerticalAlignment.Center
            };
            if (recommended.TryGetValue(slot.Instance, out string? recommendedSlot) &&
                recommendations[recommendedSlot].Count() == 1 && choices.Count(choice => choice.SlotId == recommendedSlot) == 1)
                picker.SelectedValue = recommendedSlot;
            AutomationProperties.SetName(picker, $"{label} · {product}");

            var source = new StackPanel { Margin = new Thickness(0, 0, 12, 0), ToolTip = slot.Product };
            source.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold });
            source.Children.Add(Secondary(product, new Thickness(0, 2, 0, 0)));
            var row = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(source);
            Grid.SetColumn(picker, 1);
            row.Children.Add(picker);
            list.Children.Add(row);
            rows.Add((slot.Instance, picker));
        }

        void Refresh()
        {
            var selected = rows.Select(row => row.Picker.SelectedValue as string).ToArray();
            status.Text = choices.Count < rows.Count ? "Add more physical controllers to the plan to match every joystick slot."
                : selected.Any(string.IsNullOrEmpty) ? "Choose a plan device for every joystick slot."
                : selected.Distinct(StringComparer.Ordinal).Count() != rows.Count ? "Choose a different plan device for each joystick slot."
                : "";
            apply.IsEnabled = status.Text.Length == 0;
        }

        foreach (var row in rows)
            row.Picker.SelectionChanged += (_, _) => Refresh();
        apply.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) => (rows.Select(row => row.Picker).FirstOrDefault(picker => picker.SelectedIndex == 0)
            ?? rows[0].Picker).Focus();
        Refresh();
        return window.ShowDialog() == true ? rows.ToDictionary(row => row.Instance, row => (string)row.Picker.SelectedValue) : null;
    }

    private static string ProductName(StarCitizenDevice slot)
    {
        var product = slot.ProductGuid is not null ? slot.Product[..slot.Product.LastIndexOf('{')].Trim() : slot.Product.Trim();
        return product.Length > 0 ? product : "Unknown controller";
    }

    private static TextBlock Secondary(string text, Thickness margin)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = margin };
        label.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryText");
        return label;
    }
}
