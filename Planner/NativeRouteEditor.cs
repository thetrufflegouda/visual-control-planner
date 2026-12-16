using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using VisualControlsBinder.Games;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder.Planner;

internal sealed class NativeRouteEditor : Window
{
    private static readonly string[] Axes = Enumerable.Range(1, 8).Select(index => InputSignal.Axis(index).Token).ToArray();
    private static readonly string[] Buttons = Enumerable.Range(1, 128).Select(index => InputSignal.Button(index).Token).ToArray();
    private static readonly string[] Hats = Enumerable.Range(1, 4).Select(index => $"hat{index}").ToArray();
    private static readonly string[] Directions = ["up", "right", "down", "left"];
    private static readonly string[] DigitalInputs = [.. Buttons, .. Hats.SelectMany(hat => Directions.Select(direction => $"{hat}_{direction}"))];
    private static readonly RuntimeOutputKind[] DigitalOutputs = [RuntimeOutputKind.Button, RuntimeOutputKind.Keyboard, RuntimeOutputKind.Hat];
    private static readonly RuntimeOutputKind[] AxisOutput = [RuntimeOutputKind.Axis];
    private static readonly CultureInfo NumberCulture = CultureInfo.InvariantCulture;

    private readonly ComboBox kind;
    private readonly ComboBox mode;
    private readonly RuntimeSource? fixedPrimarySource;
    private readonly TextBox label = new();
    private readonly SourceFields source;
    private readonly SourceFields secondary;
    private readonly OutputFields output;
    private readonly OutputFields secondaryOutput;
    private readonly CheckBox useSecondSource = new()
    {
        Content = "Use a second input to decrease",
        ToolTip = "Choose a separate physical input to move the same vJoy axis in the opposite direction."
    };
    private readonly CheckBox useSecondOutput = new()
    {
        Content = "Use a second output",
        ToolTip = "Send the opposite side of this axis to a separate output."
    };
    private readonly ComboBox buttonSide = Choices(new[]
    {
        new Choice<RuntimeAxisButtonDirection>("High side · above center", RuntimeAxisButtonDirection.High),
        new Choice<RuntimeAxisButtonDirection>("Low side · below center", RuntimeAxisButtonDirection.Low)
    });
    private readonly ComboBox primaryAxisActivation = AxisActivationChoices();
    private readonly ComboBox secondaryAxisActivation = AxisActivationChoices();
    private readonly ComboBox merge = Choices(Enum.GetValues<RuntimeAxisMerge>().Select(value => new Choice<RuntimeAxisMerge>(MergeLabel(value), value)));
    private readonly TextBox split = new();
    private readonly TextBox center = new();
    private readonly TextBox threshold = new();
    private readonly TextBox release = new();
    private readonly TextBox secondaryThreshold = new();
    private readonly TextBox secondaryRelease = new();
    private readonly TextBox step = new();
    private readonly TextBox rate = new();
    private readonly TextBox initial = new();
    private readonly TextBox hold = new();
    private readonly TextBox pulse = new();
    private readonly TextBox period = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 12, 0) };
    private readonly TextBlock primarySourceLabel;
    private readonly TextBlock secondarySourceLabel;
    private readonly TextBlock primaryOutputLabel;
    private readonly TextBlock secondaryOutputLabel;
    private readonly TextBlock thresholdLabel;
    private readonly TextBlock releaseLabel;
    private readonly TextBlock secondaryThresholdLabel;
    private readonly TextBlock secondaryReleaseLabel;
    private readonly TextBlock rateLabel;
    private readonly TextBlock pulseLabel;
    private readonly TextBlock pulseHelp = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 9),
        Text = "For games that read this control as on or off. The output jumps to the end of the axis in the direction you push, " +
            "for a share of each period that grows as you push further. Use the response curve below for a dead zone and to make small movements count more." };
    private readonly TextBlock axisHoldHelp = new() { Margin = new Thickness(0, 0, 0, 9) };
    private readonly Func<double?>? readCurveAxis;
    private CurveFields curve;
    private readonly StackPanel body = new();
    private readonly StackPanel secondarySourceRow;
    private readonly StackPanel secondaryOutputRow;
    private readonly StackPanel buttonSideRow;
    private readonly StackPanel primaryAxisActivationRow;
    private readonly StackPanel secondaryAxisActivationRow;
    private readonly StackPanel mergeRow;
    private readonly StackPanel splitRow;
    private readonly StackPanel centerRow;
    private readonly StackPanel thresholdRow;
    private readonly StackPanel releaseRow;
    private readonly StackPanel secondaryThresholdRow;
    private readonly StackPanel secondaryReleaseRow;
    private readonly StackPanel stepRow;
    private readonly StackPanel rateRow;
    private readonly StackPanel initialRow;
    private readonly StackPanel holdRow;
    private readonly StackPanel pulseRow;
    private readonly StackPanel periodRow;
    private TextBox? capturingKey;
    private Button? captureButton;
    private RuntimeRoute? result;
    private bool updatingOptions;

    public static RuntimeRoute? Edit(Window owner, RuntimeRoute? route, IReadOnlyDictionary<string, string> devices,
        IReadOnlyList<string> modes, string? preferredDeviceSlot = null, RuntimeSource? fixedPrimarySource = null,
        Func<RuntimeSource, double?>? readAxis = null, Func<double?>? readStepAxis = null, bool stackStep = false)
    {
        var window = new NativeRouteEditor(owner, route, devices, modes, preferredDeviceSlot, fixedPrimarySource,
            readAxis, readStepAxis, stackStep);
        return window.ShowDialog() == true ? window.result : null;
    }

    public static RuntimeAxisCurve? EditCurve(Window owner, RuntimeAxisCurve curve, Func<double?>? readAxis)
    {
        var fields = new CurveFields(curve, readAxis, curveOnly: true);
        RuntimeAxisCurve? result = null;
        var scroll = new ScrollViewer { Content = fields.Content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        return ReviewWindow.Show(owner, "Response curve", scroll, "Save curve", 620, 635, validate: () =>
        {
            try { result = fields.Read(); }
            catch (InvalidDataException error) { return error.Message; }
            return null;
        }) ? result : null;
    }

    public static RuntimeOutput? EditAxisOutput(Window owner, RuntimeOutput current)
    {
        var device = Choices(Enumerable.Range(1, 16).Select(number => new Choice<int>($"vJoy {number}", number)));
        var axis = VJoyAxisChoices();
        Select(device, current.DeviceId);
        Select(axis, current.Index);
        var fields = new StackPanel();
        fields.Children.Add(CreateRow("Device", device, out _));
        fields.Children.Add(CreateRow("Axis", axis, out _));
        return ReviewWindow.Show(owner, "Axis output", fields, "Save output", 430, 280)
            ? new RuntimeOutput(Selected<int>(device), RuntimeOutputKind.Axis, Selected<int>(axis)) : null;
    }

    public static RuntimeShift? EditShift(Window owner, RuntimeShift? shift, IReadOnlyDictionary<string, string> devices,
        IReadOnlyList<string> modes)
    {
        if (devices.Count == 0 || modes.Count == 0)
            return null;
        var source = new SourceFields(devices, shift?.Source);
        source.SetInputs(DigitalInputs);
        var shiftKinds = Choices(new[]
        {
            new Choice<RuntimeShiftKind>("Hold to switch temporarily", RuntimeShiftKind.Hold),
            new Choice<RuntimeShiftKind>("Toggle between modes", RuntimeShiftKind.Toggle),
            new Choice<RuntimeShiftKind>("Switch on press", RuntimeShiftKind.Switch)
        });
        Select(shiftKinds, shift?.Kind ?? RuntimeShiftKind.Hold);
        var targets = Choices(modes.Select(name => new Choice<string>(name, name)));
        Select(targets, shift?.TargetMode);
        var sources = Choices(new[] { new Choice<string?>("Any mode", null) }.Concat(modes.Select(name => new Choice<string?>(name, name))));
        Select(sources, shift?.SourceMode);

        var panel = new StackPanel();
        panel.Children.Add(CreateRow("Input", source.Content, out _));
        panel.Children.Add(CreateRow("Mode switch", shiftKinds, out _));
        panel.Children.Add(CreateRow("Target mode", targets, out _));
        panel.Children.Add(CreateRow("Available from", sources, out _));
        return ReviewWindow.Show(owner, shift is null ? "Add mode switch" : "Edit mode switch", panel, "Save switch", 490, 400)
            ? new RuntimeShift(source.Read(), Selected<string>(targets), Selected<RuntimeShiftKind>(shiftKinds)) { SourceMode = Selected<string?>(sources) }
            : null;
    }

    private NativeRouteEditor(Window owner, RuntimeRoute? route, IReadOnlyDictionary<string, string> devices,
        IReadOnlyList<string> modes, string? preferredDeviceSlot, RuntimeSource? fixedPrimarySource,
        Func<RuntimeSource, double?>? readAxis, Func<double?>? readStepAxis, bool stackStep)
    {
        this.fixedPrimarySource = fixedPrimarySource;
        Owner = owner;
        Title = stackStep ? "Edit step" : route is null ? "Add route" : "Edit route";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        Background = owner.Background;
        Width = 600;
        Height = 710;
        MinWidth = 480;
        MinHeight = 440;

        var layout = new DockPanel { Margin = new Thickness(20) };
        var header = new TextBlock { Text = Title, FontSize = 21, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = true };
        DockPanel.SetDock(footer, Dock.Bottom);
        var save = new Button { Content = stackStep ? "Save step" : "Save route", IsDefault = true };
        save.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        save.Click += (_, _) => SaveRoute();
        DockPanel.SetDock(save, Dock.Right);
        footer.Children.Add(save);
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(cancel, Dock.Right);
        footer.Children.Add(cancel);
        status.SetResourceReference(TextBlock.ForegroundProperty, "ShiftAccent");
        footer.Children.Add(status);
        layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = layout;

        var modeItems = new List<Choice<string?>> { new("Base mode", null) };
        modeItems.AddRange(modes.Distinct(StringComparer.Ordinal).Select(value => new Choice<string?>(value, value)));
        mode = Choices(modeItems);
        kind = Choices(RouteKindsFor(fixedPrimarySource).Select(value => new Choice<RuntimeRouteKind>(KindLabel(value), value)));
        Select(mode, route?.Mode);
        Select(kind, route?.Kind ?? RuntimeRouteKind.PassThrough);
        label.Text = route?.Label ?? "";
        body.Children.Add(CreateRow("Route type", kind, out _));
        if (!stackStep)
        {
            body.Children.Add(CreateRow("Mode", mode, out _));
            body.Children.Add(CreateRow("Label (optional)", label, out _));
        }
        source = new SourceFields(devices, fixedPrimarySource ?? route?.Source, preferredDeviceSlot);
        secondary = new SourceFields(devices, route?.Secondary);
        var primarySourceRow = CreateRow("Input", source.Content, out primarySourceLabel);
        Visible(primarySourceRow, fixedPrimarySource is null);
        secondarySourceRow = CreateRow("Second input", secondary.Content, out secondarySourceLabel);
        body.Children.Add(primarySourceRow);
        body.Children.Add(primaryAxisActivationRow = CreateRow("Increase axis rest position", primaryAxisActivation, out _));
        useSecondSource.IsChecked = route?.Secondary is not null;
        StyleToggle(useSecondSource);
        body.Children.Add(useSecondSource);
        body.Children.Add(secondarySourceRow);
        body.Children.Add(secondaryAxisActivationRow = CreateRow("Decrease axis rest position", secondaryAxisActivation, out _));
        output = new OutputFields(this, route?.Output);
        secondaryOutput = new OutputFields(this, route?.SecondaryOutput);
        var primaryOutputRow = CreateRow("Output", output.Content, out primaryOutputLabel);
        secondaryOutputRow = CreateRow("Second output", secondaryOutput.Content, out secondaryOutputLabel);
        body.Children.Add(buttonSideRow = CreateRow("What side holds the output?", buttonSide, out _));
        body.Children.Add(primaryOutputRow);
        useSecondOutput.IsChecked = route?.SecondaryOutput is not null;
        StyleToggle(useSecondOutput);
        body.Children.Add(useSecondOutput);
        body.Children.Add(secondaryOutputRow);

        var defaults = route ?? new RuntimeRoute(new RuntimeSource("", ""), RuntimeRouteKind.PassThrough,
            new RuntimeOutput(1, RuntimeOutputKind.Button, 1));
        Select(merge, defaults.Merge);
        Select(buttonSide, defaults.AxisButtonDirection);
        Select(primaryAxisActivation, defaults.AxisActivation);
        Select(secondaryAxisActivation, defaults.SecondaryAxisActivation);
        split.Text = Format(defaults.SplitPoint);
        center.Text = Format(defaults.AxisCenter);
        threshold.Text = Format(defaults.Threshold);
        release.Text = Format(defaults.ReleaseThreshold);
        secondaryThreshold.Text = defaults.SecondaryThreshold is { } secondPress ? Format(secondPress) : "";
        secondaryRelease.Text = defaults.SecondaryReleaseThreshold is { } secondRelease ? Format(secondRelease) : "";
        step.Text = Format(defaults.Step);
        rate.Text = Format(defaults.Rate);
        initial.Text = Format(defaults.InitialValue);
        hold.Text = Format(defaults.HoldMilliseconds);
        pulse.Text = Format(defaults.PulseMilliseconds);
        period.Text = Format(defaults.PulsePeriodMilliseconds);
        body.Children.Add(mergeRow = CreateRow("Combine axes by", merge, out _));
        body.Children.Add(splitRow = CreateRow("Split position (−1 to 1)", split, out _));
        body.Children.Add(centerRow = CreateRow("Threshold center (−1 to 1)", center, out _));
        axisHoldHelp.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryText");
        body.Children.Add(axisHoldHelp);
        body.Children.Add(thresholdRow = CreateRow("Press threshold", threshold, out thresholdLabel));
        body.Children.Add(releaseRow = CreateRow("Release threshold (0 to 1)", release, out releaseLabel));
        body.Children.Add(secondaryThresholdRow = CreateRow("Second press threshold", secondaryThreshold, out secondaryThresholdLabel));
        body.Children.Add(secondaryReleaseRow = CreateRow("Second release threshold", secondaryRelease, out secondaryReleaseLabel));
        body.Children.Add(stepRow = CreateRow("Step per press (0 to 2)", step, out _));
        body.Children.Add(rateRow = CreateRow("Change per second", rate, out rateLabel));
        body.Children.Add(initialRow = CreateRow("Initial axis position (−1 to 1)", initial, out _));
        body.Children.Add(holdRow = CreateRow("Hold delay (ms)", hold, out _));
        pulseHelp.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryText");
        body.Children.Add(pulseHelp);
        body.Children.Add(periodRow = CreateRow("Pulse period (ms)", period, out _));
        body.Children.Add(pulseRow = CreateRow("Pulse length (ms)", pulse, out pulseLabel));
        readCurveAxis = readStepAxis ?? (readAxis is null ? null : () =>
            (fixedPrimarySource ?? source.Selection) is { } input ? readAxis(input) : null);
        curve = new CurveFields(route?.Curve, readCurveAxis);
        body.Children.Add(curve.Content);
        kind.SelectionChanged += (_, _) =>
        {
            if (RouteKind == RuntimeRouteKind.PulsedAxis && route?.Kind != RuntimeRouteKind.PulsedAxis)
                UsePulsedAxisDefaults();
            Refresh();
        };
        buttonSide.SelectionChanged += (_, _) => Refresh();
        useSecondSource.Click += (_, _) => Refresh();
        useSecondOutput.Click += (_, _) => Refresh();
        output.KindChanged += (_, _) => RefreshInputAndHat();
        source.InputChanged += (_, _) => RefreshInputAndHat();
        PreviewKeyDown += CaptureKey;
        Refresh();
    }

    private RuntimeRouteKind RouteKind => Selected<RuntimeRouteKind>(kind);

    private void UsePulsedAxisDefaults()
    {
        threshold.Text = Format(RuntimePulsedAxis.DefaultFullOutput);
        pulse.Text = Format(RuntimePulsedAxis.DefaultMinimumPulseMilliseconds);
        period.Text = Format(RuntimePulsedAxis.DefaultPeriodMilliseconds);
        if (curve.Read() is not null)
            return;
        // Short pulses barely move the aircraft, so small deflections need a steep start to be felt.
        int index = body.Children.IndexOf(curve.Content);
        body.Children.Remove(curve.Content);
        curve = new CurveFields(RuntimePulsedAxis.DefaultCurve, readCurveAxis);
        body.Children.Insert(index, curve.Content);
    }

    private void Refresh()
    {
        var routeKind = RouteKind;
        bool heldOutput = routeKind == RuntimeRouteKind.AxisToButtons;
        bool dualRelative = routeKind == RuntimeRouteKind.AxesToRelativeAxis;
        bool digitalThreshold = heldOutput || routeKind == RuntimeRouteKind.AxisDeltaToButtons;
        bool usesSecondSource = routeKind == RuntimeRouteKind.MergeAxes || dualRelative ||
            routeKind == RuntimeRouteKind.ButtonsToAxis && useSecondSource.IsChecked == true;
        bool usesSecondOutput = routeKind is RuntimeRouteKind.SplitAxis or RuntimeRouteKind.TapHold ||
            digitalThreshold && useSecondOutput.IsChecked == true;
        Visible(useSecondSource, routeKind == RuntimeRouteKind.ButtonsToAxis);
        Visible(useSecondOutput, digitalThreshold);
        Visible(secondarySourceRow, usesSecondSource);
        Visible(secondaryOutputRow, usesSecondOutput);
        Visible(buttonSideRow, heldOutput);
        Visible(primaryAxisActivationRow, dualRelative);
        Visible(secondaryAxisActivationRow, dualRelative);
        Visible(mergeRow, routeKind == RuntimeRouteKind.MergeAxes);
        Visible(splitRow, routeKind == RuntimeRouteKind.SplitAxis);
        Visible(centerRow, heldOutput);
        Visible(axisHoldHelp, heldOutput || dualRelative);
        bool pulsed = routeKind == RuntimeRouteKind.PulsedAxis;
        Visible(thresholdRow, digitalThreshold || dualRelative || pulsed);
        Visible(releaseRow, heldOutput || dualRelative);
        Visible(secondaryThresholdRow, dualRelative || heldOutput && usesSecondOutput);
        Visible(secondaryReleaseRow, dualRelative || heldOutput && usesSecondOutput);
        Visible(stepRow, routeKind == RuntimeRouteKind.ButtonsToAxis);
        bool rateAxis = dualRelative || routeKind is RuntimeRouteKind.ButtonsToAxis or RuntimeRouteKind.RelativeAxis;
        Visible(rateRow, rateAxis);
        Visible(initialRow, rateAxis);
        Visible(holdRow, routeKind is RuntimeRouteKind.TapHold or RuntimeRouteKind.ButtonsToAxis);
        Visible(pulseRow, pulsed || routeKind is RuntimeRouteKind.TapHold or RuntimeRouteKind.AxisDeltaToButtons);
        Visible(periodRow, pulsed);
        Visible(pulseHelp, pulsed);
        pulseLabel.Text = pulsed ? "Shortest pulse (ms)" : "Pulse length (ms)";

        bool low = Selected<RuntimeAxisButtonDirection>(buttonSide) == RuntimeAxisButtonDirection.Low;
        string mainSide = low ? "Low" : "High";
        string otherSide = low ? "High" : "Low";
        useSecondOutput.Content = heldOutput ? $"Also hold an output on the {otherSide.ToLowerInvariant()} side" : "Use a second output";
        primarySourceLabel.Text = routeKind == RuntimeRouteKind.ButtonsToAxis ? "Increase input" : dualRelative ? "Increase axis" : "Input";
        secondarySourceLabel.Text = routeKind == RuntimeRouteKind.ButtonsToAxis ? "Decrease input" : dualRelative ? "Decrease axis" : "Second axis";
        primaryOutputLabel.Text = routeKind switch
        {
            RuntimeRouteKind.SplitAxis => "High output",
            RuntimeRouteKind.AxisToButtons => $"{mainSide} output while held",
            RuntimeRouteKind.AxisDeltaToButtons => "Increase output",
            RuntimeRouteKind.TapHold => "Tap output",
            _ => "Output"
        };
        secondaryOutputLabel.Text = routeKind switch
        {
            RuntimeRouteKind.TapHold => "Hold output",
            RuntimeRouteKind.AxisDeltaToButtons => "Decrease output",
            RuntimeRouteKind.AxisToButtons => $"{otherSide} output while held",
            _ => "Low output"
        };
        axisHoldHelp.Text = dualRelative
            ? "Holding either axis past its threshold moves the output at the set speed. Holding both keeps it still."
            : "Use a fraction of the travel from center to each end. The output stays held until the axis returns to its release point.";
        string mainThreshold = dualRelative ? "Increase" : mainSide;
        string otherThreshold = dualRelative ? "Decrease" : otherSide;
        thresholdLabel.Text = routeKind switch
        {
            RuntimeRouteKind.AxisDeltaToButtons => "Axis movement per pulse (0 to 2)",
            RuntimeRouteKind.PulsedAxis => "Held fully from deflection (0 to 1)",
            _ => $"{mainThreshold} press threshold (0 to 1)"
        };
        releaseLabel.Text = $"{mainThreshold} release threshold (0 to 1)";
        secondaryThresholdLabel.Text = $"{otherThreshold} press threshold (blank uses {mainThreshold.ToLowerInvariant()})";
        secondaryReleaseLabel.Text = $"{otherThreshold} release threshold (blank uses {mainThreshold.ToLowerInvariant()})";
        rateLabel.Text = dualRelative ? "Speed (axis units per second)" : "Change per second";
        curve.Label = dualRelative ? "Increase axis curve and dead zones" : "Response curve and dead zones";
        var primaryKinds = routeKind switch
        {
            RuntimeRouteKind.PassThrough when fixedPrimarySource is { Input: var token } =>
                Axes.Contains(token) ? AxisOutput : Hats.Contains(token) ? [RuntimeOutputKind.Hat] : DigitalOutputs,
            RuntimeRouteKind.PassThrough => Enum.GetValues<RuntimeOutputKind>(),
            RuntimeRouteKind.AxisToButtons or RuntimeRouteKind.AxisDeltaToButtons or RuntimeRouteKind.TapHold => DigitalOutputs,
            _ => AxisOutput
        };
        updatingOptions = true;
        try
        {
            output.SetKinds(primaryKinds);
            secondaryOutput.SetKinds(routeKind == RuntimeRouteKind.SplitAxis ? AxisOutput : DigitalOutputs);
            secondary.SetInputs(routeKind == RuntimeRouteKind.MergeAxes || dualRelative ? Axes : DigitalInputs);
        }
        finally { updatingOptions = false; }
        RefreshInputAndHat();
    }

    private void RefreshInputAndHat()
    {
        if (updatingOptions)
            return;
        string[] inputs = RouteKind switch
        {
            RuntimeRouteKind.ButtonsToAxis or RuntimeRouteKind.TapHold => DigitalInputs,
            RuntimeRouteKind.PassThrough => output.Kind switch
            {
                RuntimeOutputKind.Axis => Axes,
                RuntimeOutputKind.Hat => [.. Hats, .. DigitalInputs],
                _ => DigitalInputs
            },
            _ => Axes
        };
        if (fixedPrimarySource is null)
            source.SetInputs(inputs);
        var token = fixedPrimarySource?.Input ?? source.Input;
        output.ShowHatDirection(output.Kind == RuntimeOutputKind.Hat && !Hats.Contains(token));
        Visible(curve.Content, Axes.Contains(token));
    }

    private void SaveRoute()
    {
        try
        {
            var routeKind = RouteKind;
            var from = fixedPrimarySource ?? source.Read();
            var to = output.Read();
            var modeName = Selected<string?>(mode);
            string? routeLabel = string.IsNullOrWhiteSpace(label.Text) ? null : label.Text.Trim();
            RuntimeSource? fromSecond = secondarySourceRow.Visibility == Visibility.Visible ? secondary.Read() : null;
            RuntimeOutput? toSecond = secondaryOutputRow.Visibility == Visibility.Visible ? secondaryOutput.Read() : null;
            var route = new RuntimeRoute(from, routeKind, to)
            {
                Label = routeLabel, Mode = modeName, Secondary = fromSecond, SecondaryOutput = toSecond,
                Curve = curve.Content.Visibility == Visibility.Visible ? curve.Read() : null
            };
            result = routeKind switch
            {
                RuntimeRouteKind.MergeAxes => route with { Merge = Selected<RuntimeAxisMerge>(merge) },
                RuntimeRouteKind.SplitAxis => route with { SplitPoint = Number(split, "Split position", -0.999999, 0.999999) },
                RuntimeRouteKind.AxisToButtons => ReadThresholdRoute(route) with
                {
                    AxisButtonDirection = Selected<RuntimeAxisButtonDirection>(buttonSide), AxisCenter = Number(center, "Threshold center", -1, 1)
                },
                RuntimeRouteKind.AxisDeltaToButtons => route with { Threshold = Number(threshold, "Axis movement", 0.001, 2), PulseMilliseconds = Milliseconds(pulse, "Pulse length", 10) },
                RuntimeRouteKind.ButtonsToAxis => route with { Step = Number(step, "Step per press", 0, 2), Rate = Number(rate, "Change per second", 0, 100), InitialValue = Number(initial, "Initial position", -1, 1), HoldMilliseconds = Milliseconds(hold, "Hold delay", 0) },
                RuntimeRouteKind.RelativeAxis => route with { Rate = Number(rate, "Change per second", 0, 100), InitialValue = Number(initial, "Initial position", -1, 1) },
                RuntimeRouteKind.AxesToRelativeAxis => ReadDualAxisRoute(route),
                RuntimeRouteKind.TapHold => route with { HoldMilliseconds = Milliseconds(hold, "Hold delay", 0), PulseMilliseconds = Milliseconds(pulse, "Pulse length", 10) },
                RuntimeRouteKind.PulsedAxis => route with
                {
                    Threshold = PositiveNumber(threshold, "Held fully from deflection", 1),
                    PulseMilliseconds = Milliseconds(pulse, "Shortest pulse", 10),
                    PulsePeriodMilliseconds = Milliseconds(period, "Pulse period", RuntimePulsedAxis.MinimumPeriodMilliseconds)
                },
                _ => route
            };
            _ = new RuntimeEvaluator(new RuntimeProfile { BaseMode = modeName ?? "Default", Routes = [result] });
            DialogResult = true;
        }
        catch (InvalidDataException error)
        {
            status.Text = error.Message;
        }
    }

    private RuntimeRoute ReadThresholdRoute(RuntimeRoute route)
    {
        double press = PositiveNumber(threshold, "Press threshold", 1);
        double unpress = Number(release, "Release threshold", 0, press);
        double? secondPress = null;
        double? secondRelease = null;
        if (secondaryThresholdRow.Visibility == Visibility.Visible)
        {
            if (!string.IsNullOrWhiteSpace(secondaryThreshold.Text))
                secondPress = PositiveNumber(secondaryThreshold, "Second press threshold", 1);
            if (!string.IsNullOrWhiteSpace(secondaryRelease.Text))
                secondRelease = Number(secondaryRelease, "Second release threshold", 0, secondPress ?? press);
            if ((secondRelease ?? unpress) > (secondPress ?? press))
                throw new InvalidDataException("The second release threshold must be at or below its press threshold. Enter a separate release value.");
        }
        return route with { Threshold = press, ReleaseThreshold = unpress, SecondaryThreshold = secondPress, SecondaryReleaseThreshold = secondRelease };
    }

    private RuntimeRoute ReadDualAxisRoute(RuntimeRoute route) => ReadThresholdRoute(route) with
    {
        AxisActivation = Selected<RuntimeAxisActivation>(primaryAxisActivation),
        SecondaryAxisActivation = Selected<RuntimeAxisActivation>(secondaryAxisActivation),
        Rate = PositiveNumber(rate, "Speed", 100), InitialValue = Number(initial, "Initial position", -1, 1)
    };

    private void BeginKeyCapture(TextBox target, Button trigger)
    {
        StopKeyCapture();
        capturingKey = target;
        captureButton = trigger;
        trigger.Content = "Press a key…";
        Keyboard.Focus(trigger);
    }

    private void StopKeyCapture()
    {
        if (captureButton is not null)
            captureButton.Content = "Capture keys";
        captureButton = null;
        capturingKey = null;
    }

    private void CaptureKey(object sender, KeyEventArgs e)
    {
        if (capturingKey is not { } target)
            return;
        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            StopKeyCapture();
            return;
        }
        Key[] modifiers = [Key.LeftCtrl, Key.RightCtrl, Key.LeftShift, Key.RightShift, Key.LeftAlt, Key.RightAlt, Key.LWin, Key.RWin];
        if (modifiers.Contains(key))
            return;
        var chord = modifiers.Where(Keyboard.IsKeyDown).Append(key).Select(ToScanCode).ToArray();
        if (chord.Any(item => item is null))
        {
            status.Text = "Windows did not report a supported scan code for that key.";
            return;
        }
        target.Text = WriteKeys(chord.Select(item => item!.Value));
        status.Text = "";
        StopKeyCapture();
    }

    private static RuntimeKey? ToScanCode(Key key)
    {
        uint scan = MapVirtualKey((uint)KeyInterop.VirtualKeyFromKey(key), 4);
        int code = (int)(scan & 0xff);
        return code is >= 1 and <= 127 && (scan >> 8) is 0 or 0xe0 ? new RuntimeKey(code, (scan >> 8) == 0xe0) : null;
    }

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    private static IReadOnlyList<RuntimeKey> ReadKeys(string text)
    {
        var keys = new List<RuntimeKey>();
        foreach (var word in text.Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(word, NumberStyles.HexNumber, NumberCulture, out int scan) || (scan & 0xff) is < 1 or > 127 ||
                (scan >> 8) is not (0 or 0xe0))
                throw new InvalidDataException("Enter hexadecimal scan codes such as 1E and E04D, or use Capture keys.");
            keys.Add(new RuntimeKey(scan & 0xff, (scan >> 8) == 0xe0));
        }
        return keys.Count > 0 ? keys.Distinct().ToArray() : throw new InvalidDataException("Capture a keyboard key or enter its scan code.");
    }

    private static string WriteKeys(IEnumerable<RuntimeKey> keys) => string.Join(", ", keys.Select(key => $"{(key.Extended ? "E0" : "")}{key.Code:X2}"));

    private static string Format(double value) => value.ToString("G", NumberCulture);

    private static double Number(TextBox field, string name, double minimum, double maximum)
    {
        if (double.TryParse(field.Text, NumberStyles.Float, NumberCulture, out double value) && double.IsFinite(value) &&
            value >= minimum && value <= maximum)
            return value;
        throw new InvalidDataException($"Enter a number from {Format(minimum)} to {Format(maximum)} for {name.ToLowerInvariant()}.");
    }

    private static double PositiveNumber(TextBox field, string name, double maximum)
    {
        var value = Number(field, name, 0, maximum);
        return value > 0 ? value : throw new InvalidDataException($"Enter a {name.ToLowerInvariant()} greater than zero.");
    }

    private static int Milliseconds(TextBox field, string name, int minimum)
    {
        if (int.TryParse(field.Text, NumberStyles.None, NumberCulture, out int value) && value >= minimum && value <= 10_000)
            return value;
        throw new InvalidDataException($"Enter a whole number from {minimum} to 10000 for {name.ToLowerInvariant()}.");
    }

    private static string KindLabel(RuntimeRouteKind value) => value switch
    {
        RuntimeRouteKind.PassThrough => "Direct remap",
        RuntimeRouteKind.MergeAxes => "Merge two axes",
        RuntimeRouteKind.SplitAxis => "Split an axis",
        RuntimeRouteKind.AxisToButtons => "Hold buttons or keys by axis position",
        RuntimeRouteKind.AxisDeltaToButtons => "Axis movement to button or key pulses",
        RuntimeRouteKind.ButtonsToAxis => "Buttons increase or decrease an axis",
        RuntimeRouteKind.RelativeAxis => "Relative axis",
        RuntimeRouteKind.AxesToRelativeAxis => "Two axes increase or decrease one axis",
        RuntimeRouteKind.TapHold => "Tap or hold",
        RuntimeRouteKind.PulsedAxis => "Pulse an on/off axis by deflection",
        _ => value.ToString()
    };

    private static string MergeLabel(RuntimeAxisMerge value) => value switch
    {
        RuntimeAxisMerge.MaximumDeflection => "Maximum deflection",
        RuntimeAxisMerge.ClosestToCenter => "Closest to center",
        _ => value.ToString()
    };

    private static ComboBox AxisActivationChoices() => Choices(new[]
    {
        new Choice<RuntimeAxisActivation>("Rest at minimum, move higher", RuntimeAxisActivation.FromMinimum),
        new Choice<RuntimeAxisActivation>("Rest at maximum, move lower", RuntimeAxisActivation.FromMaximum),
        new Choice<RuntimeAxisActivation>("Rest at center, move higher", RuntimeAxisActivation.FromCenterHigh),
        new Choice<RuntimeAxisActivation>("Rest at center, move lower", RuntimeAxisActivation.FromCenterLow)
    });

    private static RuntimeRouteKind[] RouteKindsFor(RuntimeSource? source)
    {
        if (source is null)
            return Enum.GetValues<RuntimeRouteKind>();
        if (Axes.Contains(source.Input))
            return Enum.GetValues<RuntimeRouteKind>().Where(kind => kind is not (RuntimeRouteKind.ButtonsToAxis or RuntimeRouteKind.TapHold)).ToArray();
        if (Hats.Contains(source.Input))
            return [RuntimeRouteKind.PassThrough];
        return [RuntimeRouteKind.PassThrough, RuntimeRouteKind.ButtonsToAxis, RuntimeRouteKind.TapHold];
    }

    private static StackPanel CreateRow(string title, FrameworkElement control, out TextBlock heading)
    {
        var row = new StackPanel { Margin = new Thickness(0, 0, 6, 9) };
        heading = new TextBlock { Text = title, Margin = new Thickness(0, 0, 0, 3) };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        row.Children.Add(heading);
        row.Children.Add(control);
        AutomationProperties.SetName(control, title);
        return row;
    }

    private static void StyleToggle(CheckBox toggle)
    {
        toggle.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        toggle.Margin = new Thickness(0, 4, 0, 9);
    }

    private static FrameworkElement Columns(FrameworkElement first, FrameworkElement second)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        first.Margin = new Thickness(0, 0, 6, 0);
        grid.Children.Add(first);
        Grid.SetColumn(second, 1);
        grid.Children.Add(second);
        return grid;
    }

    private static void Visible(UIElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private static ComboBox Choices<T>(IEnumerable<Choice<T>> values) => new() { ItemsSource = values.ToArray(), SelectedIndex = 0 };

    private static ComboBox VJoyAxisChoices() =>
        Choices(Enumerable.Range(1, 8).Select(index => new Choice<int>(GremlinOutput.AxisLabel(index), index)));

    private static T Selected<T>(ComboBox combo) => combo.SelectedItem is Choice<T> choice ? choice.Value : default!;

    private static void Select<T>(ComboBox combo, T value)
    {
        combo.SelectedItem = combo.Items.OfType<Choice<T>>().FirstOrDefault(choice => EqualityComparer<T>.Default.Equals(choice.Value, value));
        if (combo.SelectedIndex == -1 && combo.Items.Count > 0)
            combo.SelectedIndex = 0;
    }

    private sealed record Choice<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    private sealed class SourceFields
    {
        private readonly ComboBox device;
        private readonly ComboBox input = new();
        private string[] currentInputs = [];
        private string? pendingInput;

        public FrameworkElement Content { get; }

        public string Input => Selected<string>(input) ?? "";
        public event SelectionChangedEventHandler InputChanged { add => input.SelectionChanged += value; remove => input.SelectionChanged -= value; }

        public SourceFields(IReadOnlyDictionary<string, string> devices, RuntimeSource? selected, string? preferredDeviceSlot = null)
        {
            var deviceChoices = devices.Select(item => new Choice<string>(item.Value, item.Key)).ToList();
            if (selected is not null && !devices.ContainsKey(selected.DeviceSlot))
                deviceChoices.Insert(0, new Choice<string>(selected.DeviceSlot, selected.DeviceSlot));
            device = Choices(deviceChoices);
            Select(device, selected?.DeviceSlot ?? preferredDeviceSlot);
            pendingInput = selected?.Input;
            AutomationProperties.SetName(device, "Device");
            AutomationProperties.SetName(input, "Control input");
            Content = Columns(device, input);
        }

        public void SetInputs(string[] allowed)
        {
            if (currentInputs.SequenceEqual(allowed, StringComparer.Ordinal))
                return;
            currentInputs = allowed;
            string selected = pendingInput ?? Input;
            pendingInput = null;
            input.ItemsSource = allowed.Select(token => new Choice<string>(InputLabel(token), token)).ToArray();
            Select(input, selected);
        }

        public RuntimeSource? Selection => Selected<string>(device) is { Length: > 0 } slot && Input.Length > 0
            ? new RuntimeSource(slot, Input) : null;

        public RuntimeSource Read() => Selection ?? throw new InvalidDataException("Choose a controller and control for each input.");

        private static string InputLabel(string token) => InputSignal.Parse(token)?.ToString() ?? $"POV {token.AsSpan(3)}";
    }

    private sealed class OutputFields
    {
        private readonly ComboBox kind = new();
        private readonly ComboBox device = Choices(Enumerable.Range(1, 16).Select(number => new Choice<int>($"vJoy {number}", number)));
        private readonly ComboBox axis = VJoyAxisChoices();
        private readonly TextBox index = new() { Text = "1" };
        private readonly TextBox keys = new();
        private readonly ComboBox playback = new() { ItemsSource = new[] { "Hold keys with input", "Macro · once per press",
            "Macro · repeat while held", "Macro · repeat a set number of times" } };
        private readonly TextBox repeats = new() { Text = "2", ToolTip = "Number of plays per press (1–100)" };
        private readonly StackPanel sequence = new();

        private void AddMacroStep(NativeRouteEditor owner, MacroStep? step = null)
        {
            if (sequence.Children.Count >= 64)
                return;
            var row = new StackPanel { Margin = new Thickness(0, 4, 0, 6) };
            var codes = new TextBox { Text = WriteKeys(step?.Keys ?? []), ToolTip = "Capture a key combination or enter scan codes." };
            var capture = new Button { Content = "Capture keys" };
            capture.Click += (_, _) => owner.BeginKeyCapture(codes, capture);
            capture.LostKeyboardFocus += (_, _) => { if (owner.captureButton == capture) owner.StopKeyCapture(); };
            var hold = new TextBox { Text = (step?.HoldMs ?? 80).ToString(), Width = 60 };
            var pause = new TextBox { Text = (step?.PauseMs ?? 80).ToString(), Width = 60 };
            var up = new Button { Content = "↑", ToolTip = "Move step up" };
            var down = new Button { Content = "↓", ToolTip = "Move step down" };
            var remove = new Button { Content = "×", ToolTip = "Remove step" };
            void Move(int offset)
            {
                int next = sequence.Children.IndexOf(row) + offset;
                if (next < 0 || next >= sequence.Children.Count) return;
                sequence.Children.Remove(row);
                sequence.Children.Insert(next, row);
            }
            up.Click += (_, _) => Move(-1);
            down.Click += (_, _) => Move(1);
            remove.Click += (_, _) => sequence.Children.Remove(row);
            var line = new DockPanel();
            DockPanel.SetDock(capture, Dock.Right);
            line.Children.Add(capture);
            line.Children.Add(codes);
            row.Children.Add(line);
            row.Children.Add(new WrapPanel { Children = { new Label { Content = "Hold ms" }, hold,
                new Label { Content = "Pause ms" }, pause, up, down, remove } });
            row.Tag = (Func<MacroStep>)(() => new MacroStep(ReadKeys(codes.Text),
                Duration(hold, 10, 60000), Duration(pause, 0, 60000)));
            sequence.Children.Add(row);
        }

        private static int Duration(TextBox field, int min, int max) =>
            int.TryParse(field.Text, out int number) && number >= min && number <= max ? number :
                throw new InvalidDataException($"Enter a whole number between {min} and {max}.");

        private RuntimeOutput KeyboardOutput()
        {
            var output = new RuntimeOutput(0, RuntimeOutputKind.Keyboard, 0);
            if (playback.SelectedIndex == 0)
                return output with { Keys = ReadKeys(keys.Text) };
            var steps = sequence.Children.Cast<StackPanel>().Select(row => ((Func<MacroStep>)row.Tag)()).ToArray();
            if (steps.Length == 0)
                throw new InvalidDataException("Add a step to the keyboard macro.");
            int count = playback.SelectedIndex switch { 2 => 0, 3 => Duration(repeats, 1, 100), _ => 1 };
            return output with { Macro = new KeyboardMacro(steps, count) };
        }
        private readonly ComboBox hatAngle = Choices(Directions.Select((direction, index) => new Choice<int>(direction, index * 9000)));
        private readonly StackPanel vjoy;
        private readonly StackPanel keyboard;
        private RuntimeOutputKind[] currentKinds = [];
        private RuntimeOutputKind? pendingKind;

        public FrameworkElement Content { get; }
        public RuntimeOutputKind Kind => Selected<RuntimeOutputKind>(kind);
        public event SelectionChangedEventHandler KindChanged { add => kind.SelectionChanged += value; remove => kind.SelectionChanged -= value; }

        public OutputFields(NativeRouteEditor owner, RuntimeOutput? selected)
        {
            pendingKind = selected?.Kind ?? RuntimeOutputKind.Button;
            Select(device, selected?.DeviceId ?? 1);
            Select(hatAngle, selected?.HatAngle ?? 0);
            if (selected is { Kind: RuntimeOutputKind.Axis } savedAxis)
                Select(axis, savedAxis.Index);
            else if (selected is { Index: > 0 } savedInput)
                index.Text = savedInput.Index.ToString(NumberCulture);
            keys.Text = WriteKeys(selected?.Keys ?? []);
            var capture = new Button { Content = "Capture keys", Margin = new Thickness(5, 0, 0, 0),
                ToolTip = "Press the key or key combination that VCP should send for this input." };
            capture.Click += (_, _) => owner.BeginKeyCapture(keys, capture);
            capture.LostKeyboardFocus += (_, _) => { if (owner.captureButton == capture) owner.StopKeyCapture(); };
            keys.ToolTip = "Hexadecimal scan codes, for example 1E, E04D";
            AutomationProperties.SetName(keys, "Keyboard scan codes");
            AutomationProperties.SetName(kind, "Output type");
            AutomationProperties.SetName(device, "vJoy device");
            AutomationProperties.SetName(axis, "vJoy axis");
            AutomationProperties.SetName(index, "vJoy input number");
            AutomationProperties.SetName(hatAngle, "POV direction");
            var channel = new Grid { Children = { index, axis } };
            vjoy = new StackPanel { Margin = new Thickness(0, 4, 0, 0), Children = { Columns(device, channel), hatAngle } };
            var keyEntry = new DockPanel();
            DockPanel.SetDock(capture, Dock.Right);
            keyEntry.Children.Add(capture);
            keyEntry.Children.Add(keys);
            var add = new Button { Content = "+ Add step", ToolTip = "Add a key combination, hold duration and pause." };
            add.Click += (_, _) => AddMacroStep(owner);
            var count = new DockPanel { Children = { new Label { Content = "Plays per press" }, repeats } };
            if (selected?.Macro is { } macro)
            {
                foreach (var step in macro.Steps)
                    AddMacroStep(owner, step);
                repeats.Text = Math.Max(2, macro.Repetitions).ToString();
            }
            playback.SelectionChanged += (_, _) =>
            {
                bool enabled = playback.SelectedIndex != 0;
                Visible(keyEntry, !enabled);
                Visible(sequence, enabled);
                Visible(add, enabled);
                Visible(count, playback.SelectedIndex == 3);
                if (enabled && sequence.Children.Count == 0)
                    AddMacroStep(owner, selected?.Keys is { Count: > 0 } initial ? new MacroStep(initial, 80, 80) : null);
            };
            playback.SelectedIndex = selected?.Macro?.Repetitions switch { null => 0, 1 => 1, 0 => 2, _ => 3 };
            keyboard = new StackPanel { Margin = new Thickness(0, 4, 0, 0), Children = { playback, keyEntry, count, sequence, add } };
            Content = new StackPanel { Children = { kind, vjoy, keyboard } };
            kind.SelectionChanged += (_, _) => Refresh();
            Refresh();
        }

        public void SetKinds(RuntimeOutputKind[] allowed)
        {
            if (currentKinds.SequenceEqual(allowed))
                return;
            currentKinds = allowed;
            var selected = pendingKind ?? Kind;
            pendingKind = null;
            kind.ItemsSource = allowed.Select(value => new Choice<RuntimeOutputKind>(value switch
            {
                RuntimeOutputKind.Axis => "vJoy axis",
                RuntimeOutputKind.Button => "vJoy button",
                RuntimeOutputKind.Hat => "vJoy POV",
                RuntimeOutputKind.Keyboard => "Keyboard",
                _ => value.ToString()
            }, value)).ToArray();
            Select(kind, selected);
        }

        public void ShowHatDirection(bool visible) => Visible(hatAngle, visible);

        public RuntimeOutput Read()
        {
            if (Kind == RuntimeOutputKind.Keyboard)
                return KeyboardOutput();
            if (Kind == RuntimeOutputKind.Axis)
                return new RuntimeOutput(Selected<int>(device), Kind, Selected<int>(axis));
            int limit = Kind == RuntimeOutputKind.Hat ? 4 : 128;
            if (!int.TryParse(index.Text, NumberStyles.None, NumberCulture, out var number) || number < 1 || number > limit)
                throw new InvalidDataException($"Choose a vJoy {Kind.ToString().ToLowerInvariant()} number from 1 to {limit}.");
            return new RuntimeOutput(Selected<int>(device), Kind, number) { HatAngle = Selected<int>(hatAngle) };
        }

        private void Refresh()
        {
            Visible(vjoy, Kind != RuntimeOutputKind.Keyboard);
            Visible(axis, Kind == RuntimeOutputKind.Axis);
            Visible(index, Kind != RuntimeOutputKind.Axis);
            Visible(keyboard, Kind == RuntimeOutputKind.Keyboard);
            Visible(hatAngle, Kind == RuntimeOutputKind.Hat);
        }
    }

    private sealed class CurveFields
    {
        private readonly CheckBox enabled = new() { Content = "Response curve and dead zones",
            ToolTip = "Apply the graph and dead zones to change how physical axis movement becomes output." };
        private readonly CheckBox invert = new() { Content = "Invert output", ToolTip = "Reverse the direction of the axis output." };
        private readonly CheckBox symmetric = new() { Content = "Symmetric",
            ToolTip = "Mirror point changes across the center of the graph. Clear this to edit each side independently." };
        private readonly TextBlock symmetryError = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        private readonly ComboBox kind = Choices(Enum.GetValues<RuntimeCurveKind>().Select(value => new Choice<RuntimeCurveKind>(value switch
        {
            RuntimeCurveKind.CubicSpline => "Cubic spline",
            RuntimeCurveKind.CubicBezier => "Cubic Bézier",
            _ => "Linear"
        }, value)));
        private readonly TextBox minimum = new();
        private readonly TextBox lower = new();
        private readonly TextBox upper = new();
        private readonly TextBox maximum = new();
        private readonly StackPanel details = new();
        private readonly NativeCurveGraph graph;

        public FrameworkElement Content { get; }
        public string Label { set => enabled.Content = value; }

        public CurveFields(RuntimeAxisCurve? configured, Func<double?>? readAxis, bool curveOnly = false)
        {
            enabled.IsChecked = configured is not null;
            var value = configured ?? new RuntimeAxisCurve();
            graph = new NativeCurveGraph(value) { Margin = new Thickness(0, 0, 6, 5) };
            symmetric.IsChecked = graph.Symmetric;
            Select(kind, value.Kind);
            invert.IsChecked = value.Invert;
            minimum.Text = Format(value.Minimum);
            lower.Text = Format(value.LowerDeadzone);
            upper.Text = Format(value.UpperDeadzone);
            maximum.Text = Format(value.Maximum);
            StyleToggle(enabled);
            StyleToggle(invert);
            StyleToggle(symmetric);
            AutomationProperties.SetHelpText(symmetric, "Link points across the center of the graph.");
            details.Children.Add(CreateRow("Curve type", kind, out _));
            details.Children.Add(symmetric);
            symmetryError.SetResourceReference(TextBlock.ForegroundProperty, "ShiftAccent");
            AutomationProperties.SetLiveSetting(symmetryError, AutomationLiveSetting.Polite);
            details.Children.Add(symmetryError);
            details.Children.Add(graph);
            if (readAxis is not null)
            {
                var live = new TextBlock { Margin = new Thickness(0, 0, 0, 6) };
                live.SetResourceReference(TextBlock.ForegroundProperty, "GremlinShiftAccent");
                details.Children.Add(live);
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
                timer.Tick += (_, _) =>
                {
                    double? value = readAxis();
                    graph.SetLiveInput(value);
                    live.Text = value is { } input ? $"Live input  {input:+0.00;-0.00;0.00}" : "Live input unavailable";
                };
                details.IsVisibleChanged += (_, _) =>
                {
                    if (details.IsVisible)
                        timer.Start();
                    else
                        timer.Stop();
                };
                details.Unloaded += (_, _) => timer.Stop();
            }
            var help = new TextBlock
            {
                Text = "Click to add a point, drag to move it, or press Delete to remove it. Symmetric mode mirrors each edit and fixes the center.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 6, 9)
            };
            help.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryText");
            details.Children.Add(help);
            details.Children.Add(Columns(CreateRow("Minimum input", minimum, out _), CreateRow("Maximum input", maximum, out _)));
            details.Children.Add(Columns(CreateRow("Low dead zone", lower, out _), CreateRow("High dead zone", upper, out _)));
            details.Children.Add(invert);
            enabled.Click += (_, _) => Refresh();
            invert.Click += (_, _) => Refresh();
            symmetric.Click += (_, _) => ChangeSymmetry();
            kind.SelectionChanged += (_, _) =>
            {
                try
                {
                    graph.SetKind(Selected<RuntimeCurveKind>(kind));
                    kind.ToolTip = null;
                }
                catch (InvalidOperationException error)
                {
                    Select(kind, graph.Curve.Kind);
                    kind.ToolTip = error.Message;
                }
            };
            foreach (var field in new[] { minimum, lower, upper, maximum })
                field.TextChanged += (_, _) => Refresh();
            Content = curveOnly ? details : new StackPanel { Children = { enabled, details } };
            Refresh();
        }

        private void ChangeSymmetry()
        {
            symmetryError.Visibility = Visibility.Collapsed;
            bool enabled = symmetric.IsChecked == true;
            bool keepPositive = true;
            if (enabled && !graph.HasMirroredPoints())
            {
                const string positive = "Keep the positive side (right)";
                const string negative = "Keep the negative side (left)";
                var owner = Window.GetWindow(symmetric);
                var choice = owner is null ? null :
                    ReviewWindow.Pick(owner, "Choose which side of the curve to keep", new[] { positive, negative }, width: 510);
                if (choice is null)
                {
                    symmetric.IsChecked = graph.Symmetric;
                    return;
                }
                keepPositive = choice == positive;
            }

            try { graph.SetSymmetric(enabled, keepPositive); }
            catch (InvalidOperationException error)
            {
                symmetryError.Visibility = Visibility.Visible;
                symmetryError.Text = error.Message;
            }
            symmetric.IsChecked = graph.Symmetric;
        }

        public RuntimeAxisCurve? Read()
        {
            if (enabled.IsChecked != true)
                return null;
            var curve = graph.Curve with
            {
                Invert = invert.IsChecked == true,
                Minimum = Number(minimum, "Minimum input", -1, 0), Maximum = Number(maximum, "Maximum input", 0, 1),
                LowerDeadzone = Number(lower, "Low dead zone", -1, 0), UpperDeadzone = Number(upper, "High dead zone", 0, 1)
            };
            _ = new RuntimeAxisTransfer(curve);
            return curve;
        }

        private void Refresh()
        {
            Visible(details, enabled.IsChecked == true);
            try
            {
                if (Read() is not { } curve)
                    return;
                graph.SetCalibration(curve.Invert, curve.Minimum, curve.LowerDeadzone, curve.UpperDeadzone, curve.Maximum);
            }
            catch (InvalidDataException) { }
        }
    }
}
