using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using VisualControlsBinder.Games;

namespace VisualControlsBinder.Planner;

internal static class WarThunderAxisSettingsWindow
{
    internal static WarThunderAxisSettings? Edit(Window owner, string actionName, WarThunderAxisSettings current)
    {
        var window = new Window
        {
            Owner = owner, Title = "War Thunder axis settings", Icon = owner.Icon, Width = 535, Height = 575,
            MinWidth = 450, MinHeight = 330, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, FontFamily = owner.FontFamily, FontSize = owner.FontSize, Background = owner.Background
        };
        var frame = new DockPanel { Margin = new Thickness(18) };
        window.Content = frame;

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 13) };
        header.Children.Add(new TextBlock { Text = actionName, TextWrapping = TextWrapping.Wrap, FontSize = 20, FontWeight = FontWeights.SemiBold });
        header.Children.Add(Secondary("Blank values use the game's default."));
        DockPanel.SetDock(header, Dock.Top);
        frame.Children.Add(header);

        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        frame.Children.Add(footer);
        var error = Secondary("");
        error.SetResourceReference(TextBlock.ForegroundProperty, "ShiftAccent");
        error.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        footer.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var save = new Button { Content = "Save to plan", IsDefault = true };
        save.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        footer.Children.Add(buttons);

        var body = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        frame.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var relative = Toggle(body, "Relative control", current.Relative);
        var keepValue = Toggle(body, "Keep value for disabled axis", current.KeepValueWhenDisabled);
        var sensitivity = Number(body, "Relative control sensitivity", current.RelativeSensitivity, "%");
        var step = Number(body, "Relative control step", current.RelativeStep, "%");
        body.Children.Add(new Separator { Margin = new Thickness(0, 7, 0, 7) });
        var invert = Toggle(body, "Invert axis", current.Invert);
        var deadZone = Number(body, "Dead zone", current.DeadZone);
        var nonlinearity = Number(body, "Nonlinearity", current.Nonlinearity);
        var multiplier = Number(body, "Multiplier", current.Multiplier);
        var correction = Number(body, "Correction", current.Correction);

        WarThunderAxisSettings? result = null;
        save.Click += (_, _) =>
        {
            try
            {
                result = current with
                {
                    Relative = ToggleValue(relative), KeepValueWhenDisabled = ToggleValue(keepValue),
                    RelativeSensitivity = sensitivity.Read(), RelativeStep = step.Read(),
                    Invert = ToggleValue(invert), DeadZone = deadZone.Read(), Nonlinearity = nonlinearity.Read(),
                    Multiplier = multiplier.Read(), Correction = correction.Read()
                };
                window.DialogResult = true;
            }
            catch (FormatException problem)
            {
                error.Text = problem.Message;
                error.Visibility = Visibility.Visible;
            }
        };
        window.Loaded += (_, _) => relative.Focus();
        return window.ShowDialog() == true ? result : null;
    }

    private static ComboBox Toggle(StackPanel body, string label, bool? value)
    {
        var choice = new ComboBox
        {
            ItemsSource = new[] { "Game default", "No", "Yes" },
            SelectedIndex = value switch { false => 1, true => 2, _ => 0 }
        };
        AddRow(body, label, choice, null);
        return choice;
    }

    private static bool? ToggleValue(ComboBox choice) => choice.SelectedIndex switch { 1 => false, 2 => true, _ => null };

    private static NumberSetting Number(StackPanel body, string label, double? value, string? unit = null)
    {
        double scale = unit == "%" ? 100 : 1;
        string shown = value is { } number ? (number * scale).ToString("G15", CultureInfo.CurrentCulture) : "";
        var input = new TextBox { Text = shown, VerticalContentAlignment = VerticalAlignment.Center };
        AddRow(body, label, input, unit);
        return new NumberSetting(label, input, shown, value, scale);
    }

    private static void AddRow(StackPanel body, string label, Control input, string? unit)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(134) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(23) });
        row.Children.Add(new TextBlock
        {
            Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0)
        });
        AutomationProperties.SetName(input, unit == "%" ? $"{label} in percent" : label);
        Grid.SetColumn(input, 1);
        row.Children.Add(input);
        if (unit is not null)
        {
            var suffix = new TextBlock { Text = unit, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            Grid.SetColumn(suffix, 2);
            row.Children.Add(suffix);
        }
        body.Children.Add(row);
    }

    private static TextBlock Secondary(string text)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6) };
        label.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryText");
        return label;
    }

    private sealed record NumberSetting(string Label, TextBox Input, string OriginalText, double? OriginalValue, double Scale)
    {
        public double? Read()
        {
            string text = Input.Text.Trim();
            if (text == OriginalText)
                return OriginalValue;
            if (text.Length == 0)
                return null;
            if (Scale == 100 && text.EndsWith('%'))
                text = text[..^1].TrimEnd();
            if ((double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) ||
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) && double.IsFinite(value))
                return value / Scale;
            Input.Focus();
            Input.SelectAll();
            throw new FormatException($"Enter a valid number for {Label.ToLower(CultureInfo.CurrentCulture)}.");
        }
    }
}
