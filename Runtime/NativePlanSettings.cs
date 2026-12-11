using System.IO;
using System.Text.Json.Serialization;
using VisualControlsBinder.Games;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder.Runtime;

internal sealed record NativeDevicePair(Guid InstanceId, Guid ProductId);
internal sealed record NativeOutputReservation(ControlAddress Address, GremlinOutput Output);
internal sealed record NativeReservationResolution(NativeOutputReservation Reservation, string ControlName,
    InputSignal? Signal, RuntimeRoute? Route, string? PendingReason);

internal sealed record NativePlanSettings
{
    public RuntimeProfile Profile { get; init; } = new();
    public Dictionary<string, string> ExtraDevices { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, NativeDevicePair> ExtraPairings { get; init; } = new(StringComparer.Ordinal);
    public IReadOnlyList<DriverVJoyDevice> VirtualDevices { get; init; } = [];
    public IReadOnlyList<NativeOutputReservation> ReservedOutputs { get; init; } = [];
    public IReadOnlyList<int> DisabledVirtualDevices { get; init; } = [];
    public bool? VJoyEnabled { get; init; }
    public IReadOnlyList<BindingEdit> GameBindings { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<int, int>? StarCitizenVJoySlots { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? GameVJoyDeviceId { get; init; }
    public IReadOnlyList<string> HiddenSlots { get; init; } = [];
    public IReadOnlyList<string> HiddenInstances { get; init; } = [];
    public string? GameExecutable { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CustomBindingFile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CustomActionSource? CustomActionOrigin { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GameAction>? ImportedActions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LearnedBinding>? LearnedBindings { get; init; }

    public bool HasDeviceReferences(string slot) => HiddenSlots.Contains(slot) ||
        ReservedOutputs.Any(reservation => reservation.Address.Device == slot) ||
        Profile.Routes.Any(route => RuntimeStack.Sources(route).Any(source => source.DeviceSlot == slot)) ||
        Profile.Shifts.Any(shift => shift.Source.DeviceSlot == slot) || GameBindings.Any(edit => edit.Address.Device == slot);

    public NativePlanSettings WithoutDevice(string slot) => this with
    {
        Profile = Profile with
        {
            Routes = Profile.Routes.Where(route => RuntimeStack.Sources(route).All(source => source.DeviceSlot != slot)).ToArray(),
            Shifts = Profile.Shifts.Where(shift => shift.Source.DeviceSlot != slot).ToArray()
        },
        HiddenSlots = HiddenSlots.Where(id => id != slot).ToArray(),
        ReservedOutputs = ReservedOutputs.Where(reservation => reservation.Address.Device != slot).ToArray(),
        GameBindings = GameBindings.Where(edit => edit.Address.Device != slot).ToArray()
    };

    public NativePlanSettings Shareable() => this with
    {
        ExtraPairings = new(StringComparer.Ordinal),
        HiddenInstances = [],
        GameExecutable = null,
        CustomBindingFile = null,
        CustomActionOrigin = null,
        LearnedBindings = null,
        StarCitizenVJoySlots = null,
        GameBindings = GameBindings.Where(edit => edit.RemoveInput is null)
            .Select(edit => edit with { RoutedProfile = null, NativeActivation = null }).ToArray()
    };

    public bool IsValid() => Profile?.Routes is not null && Profile.Modes is not null && Profile.Shifts is not null &&
        !string.IsNullOrWhiteSpace(Profile.BaseMode) &&
        Profile.Routes.All(route => route is not null && ValidRouteShape(route)) &&
        Profile.Modes.All(mode => mode is not null && !string.IsNullOrWhiteSpace(mode.Name)) &&
        Profile.Shifts.All(shift => shift?.Source is not null && ValidSource(shift.Source) && !string.IsNullOrWhiteSpace(shift.TargetMode)) &&
        ExtraDevices is not null && ExtraPairings is not null && VirtualDevices is not null &&
        ReservedOutputs is not null && ReservedOutputs.All(reservation => reservation is
            { Address: { } address, Output: { DeviceId: >= 1 and <= 16 } output } &&
            output is { Kind: "axis", InputId: >= 1 and <= 8 } or { Kind: "button", InputId: >= 1 and <= 128 } &&
            !string.IsNullOrWhiteSpace(address.Device) && !string.IsNullOrWhiteSpace(address.Control) &&
            !string.IsNullOrWhiteSpace(address.Layer)) &&
        ReservedOutputs.Select(reservation => reservation.Address).Distinct().Count() == ReservedOutputs.Count &&
        ReservedOutputs.Select(reservation => reservation.Output).Distinct().Count() == ReservedOutputs.Count &&
        HiddenSlots is not null && HiddenInstances is not null && DisabledVirtualDevices is not null && GameBindings is not null &&
        (StarCitizenVJoySlots is null || StarCitizenVJoyBindings.ValidSlotMappings(StarCitizenVJoySlots)) &&
        (GameVJoyDeviceId is null or >= 1 and <= 16) &&
        GameBindings.All(edit => edit is { Address: not null, Action: not null, ViaVJoy: true,
            RoutedOutput: { DeviceId: >= 1 and <= 16, Kind: "axis" or "button", InputId: >= 1 } }) &&
        DisabledVirtualDevices.All(id => id is >= 1 and <= 16) &&
        DisabledVirtualDevices.Count == DisabledVirtualDevices.Distinct().Count() &&
        ExtraDevices.All(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value)) &&
        ExtraPairings.All(pair => ExtraDevices.ContainsKey(pair.Key) && pair.Value is { InstanceId: var id, ProductId: var product } &&
            id != Guid.Empty && product != Guid.Empty) &&
        VirtualDevices.All(device => device is { Id: >= 1 and <= 16, Buttons: >= 0 and <= 128, Hats: >= 0 and <= 4 } &&
            device.Axes is not null && device.Axes.All(axis => axis is >= 1 and <= 8) &&
            device.Axes.Count == device.Axes.Distinct().Count()) &&
        VirtualDevices.Select(device => device.Id).Distinct().Count() == VirtualDevices.Count &&
        !VirtualDevices.Any(device => DisabledVirtualDevices.Contains(device.Id)) &&
        HiddenSlots.All(slot => !string.IsNullOrWhiteSpace(slot)) &&
        HiddenInstances.All(id => !string.IsNullOrWhiteSpace(id)) &&
        (CustomBindingFile is null || Path.IsPathFullyQualified(CustomBindingFile)) &&
        (CustomActionOrigin is null || Path.IsPathFullyQualified(CustomActionOrigin.File) &&
            ValidGameExecutable(CustomActionOrigin.Executable)) &&
        (ImportedActions is null || ImportedActions.Count <= 20_000 && ImportedActions.All(action =>
            action is not null && !string.IsNullOrWhiteSpace(action.Id) && !string.IsNullOrWhiteSpace(action.Name)) &&
            ImportedActions.Select(action => action.Id).Distinct(StringComparer.Ordinal).Count() == ImportedActions.Count) &&
        (LearnedBindings is null || LearnedBindings.Count <= 4096 && LearnedBindings.All(binding => binding?.IsValid() == true)) &&
        ValidGameExecutable(GameExecutable);

    private static bool ValidGameExecutable(string? path) => path is null || Path.IsPathFullyQualified(path) &&
        Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase);

    private static bool ValidRouteShape(RuntimeRoute route) => route.Source is not null && ValidSource(route.Source) &&
        route.Output?.Keys is not null && (route.Secondary is null || ValidSource(route.Secondary)) &&
        (route.SecondaryOutput is null || route.SecondaryOutput.Keys is not null) &&
        (route.Curve is null || route.Curve.Points is not null) &&
        route.Stack is not null && ValidSteps(route.Stack);

    private static bool ValidSteps(IReadOnlyList<RuntimeStackStep> steps) => steps.Count <= 128 &&
        steps.All(step => step?.Transform is { Stack.Count: 0 } transform && ValidRouteShape(transform) &&
            step.SecondaryBranch is not null && ValidSteps(step.SecondaryBranch));

    private static bool ValidSource(RuntimeSource source) => !string.IsNullOrWhiteSpace(source.DeviceSlot) && !string.IsNullOrWhiteSpace(source.Input);
}
