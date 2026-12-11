using System.Text.Json.Serialization;

namespace VisualControlsBinder.Runtime;

internal enum RuntimeOutputKind { Axis, Button, Hat, Keyboard }

internal enum RuntimeRouteKind
{
    PassThrough,
    MergeAxes,
    SplitAxis,
    AxisToButtons,
    AxisDeltaToButtons,
    ButtonsToAxis,
    RelativeAxis,
    TapHold,
    AxesToRelativeAxis
}

internal enum RuntimeAxisMerge
{
    Average, Difference, Sum, Minimum, Maximum, MaximumDeflection, ClosestToCenter
}

internal enum RuntimeCurveKind { Linear, CubicSpline, CubicBezier }

internal enum RuntimeShiftKind { Hold, Toggle, Switch }
internal enum RuntimeAxisActivation { FromMinimum, FromMaximum, FromCenterHigh, FromCenterLow }
internal enum RuntimeAxisButtonDirection { High, Low }

internal readonly record struct RuntimeKey(int Code, bool Extended = false);

internal sealed record RuntimeSource(string DeviceSlot, string Input);

internal sealed record RuntimeOutput(int DeviceId, RuntimeOutputKind Kind, int Index)
{
    public IReadOnlyList<RuntimeKey> Keys { get; init; } = [];
    public int HatAngle { get; init; }
}

internal readonly record struct RuntimeCurvePoint(double X, double Y);

internal sealed record RuntimeAxisCurve
{
    public RuntimeCurveKind Kind { get; init; }
    public IReadOnlyList<RuntimeCurvePoint> Points { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Symmetric { get; init; }
    public bool Invert { get; init; }
    public double Minimum { get; init; } = -1;
    public double LowerDeadzone { get; init; }
    public double UpperDeadzone { get; init; }
    public double Maximum { get; init; } = 1;
}

internal sealed record RuntimeRoute(RuntimeSource Source, RuntimeRouteKind Kind, RuntimeOutput Output)
{
    public string? Label { get; init; }
    public string? Mode { get; init; }
    public RuntimeSource? Secondary { get; init; }
    public RuntimeOutput? SecondaryOutput { get; init; }
    public RuntimeAxisCurve? Curve { get; init; }
    public RuntimeAxisMerge Merge { get; init; }
    public double SplitPoint { get; init; }
    public double AxisCenter { get; init; }
    public RuntimeAxisButtonDirection AxisButtonDirection { get; init; }
    public RuntimeAxisActivation AxisActivation { get; init; }
    public RuntimeAxisActivation SecondaryAxisActivation { get; init; }
    public double Threshold { get; init; } = 0.65;
    public double ReleaseThreshold { get; init; } = 0.55;
    public double? SecondaryThreshold { get; init; }
    public double? SecondaryReleaseThreshold { get; init; }
    public double Step { get; init; } = 0.05;
    public double Rate { get; init; } = 0.75;
    public double InitialValue { get; init; }
    public int HoldMilliseconds { get; init; } = 250;
    public int PulseMilliseconds { get; init; } = 50;
    public IReadOnlyList<RuntimeStackStep> Stack { get; init; } = [];
}

internal sealed record RuntimeStackStep(RuntimeRoute Transform)
{
    public IReadOnlyList<RuntimeStackStep> SecondaryBranch { get; init; } = [];
}

internal static class RuntimeStack
{
    public static IEnumerable<RuntimeSource> Sources(RuntimeRoute route)
    {
        yield return route.Source;
        if (route.Stack.Count == 0)
        {
            if (route.Secondary is { } secondary)
                yield return secondary;
            yield break;
        }
        foreach (RuntimeSource source in SecondarySources(route.Stack))
            yield return source;
    }

    public static IEnumerable<RuntimeOutput> Outputs(RuntimeRoute route) =>
        route.Stack.Count != 0 ? TerminalOutputs(route.Stack) :
        route.SecondaryOutput is { } secondary ? [route.Output, secondary] : [route.Output];

    private static IEnumerable<RuntimeSource> SecondarySources(IReadOnlyList<RuntimeStackStep> steps)
    {
        foreach (RuntimeStackStep step in steps)
        {
            if (step.Transform.Secondary is { } source)
                yield return source;
            foreach (RuntimeSource nested in SecondarySources(step.SecondaryBranch))
                yield return nested;
        }
    }

    private static IEnumerable<RuntimeOutput> TerminalOutputs(IReadOnlyList<RuntimeStackStep> steps)
    {
        for (int index = 0; index < steps.Count; index++)
        {
            RuntimeStackStep step = steps[index];
            if (index == steps.Count - 1)
                yield return step.Transform.Output;
            if (step.SecondaryBranch.Count > 0)
            {
                foreach (RuntimeOutput output in TerminalOutputs(step.SecondaryBranch))
                    yield return output;
            }
            else if (step.Transform.SecondaryOutput is { } secondary)
            {
                yield return secondary;
            }
        }
    }
}

internal sealed record RuntimeMode(string Name, string? Parent = null);

internal sealed record RuntimeShift(RuntimeSource Source, string TargetMode, RuntimeShiftKind Kind)
{
    public string? SourceMode { get; init; }
}

internal sealed record RuntimeProfile
{
    public string BaseMode { get; init; } = "Default";
    public IReadOnlyList<RuntimeMode> Modes { get; init; } = [];
    public IReadOnlyList<RuntimeShift> Shifts { get; init; } = [];
    public IReadOnlyList<RuntimeRoute> Routes { get; init; } = [];
}

internal interface IRuntimeOutputSink : IDisposable
{
    void Start(IReadOnlyCollection<int> vJoyDevices);
    void SetAxis(int device, int axis, double value);
    void SetButton(int device, int button, bool pressed);
    void SetHat(int device, int hat, int angle);
    void SetKey(RuntimeKey key, bool pressed);
    void Stop();
}
