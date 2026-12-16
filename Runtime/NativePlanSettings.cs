using System.IO;
using System.Text.Json.Serialization;
using VisualControlsBinder.Games;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder.Runtime;

internal sealed record XboxMapping(ControlAddress Address, int Target, bool Invert = false);
internal sealed record NativeDevicePair(Guid InstanceId, Guid ProductId);
internal sealed record ClassicShortcut(ControlAddress Address, GameAction Action, string Shortcut);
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
    public IReadOnlyList<XboxMapping> Xbox { get; init; } = [];
    public IReadOnlyList<ClassicShortcut> Shortcuts { get; init; } = [];
    public IReadOnlyList<BindingEdit> GameBindings { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<int, int>? StarCitizenVJoySlots { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? GameVJoyDeviceId { get; init; }
    public IReadOnlyList<string> HiddenSlots { get; init; } = [];
    public IReadOnlyList<string> HiddenInstances { get; init; } = [];
    // Close 3DxWare while a plan that reads a SpaceMouse is active, so its keyboard and mouse emulation stays out of the game.
    public bool PauseThreeDxWare { get; init; } = true;
    public string? GameExecutable { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CustomBindingFile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CustomActionSource? CustomActionOrigin { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GameAction>? ImportedActions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LearnedBinding>? LearnedBindings { get; init; }

    public bool HasDeviceReferences(string slot) => Xbox.Any(item => item.Address.Device == slot) || Shortcuts.Any(item => item.Address.Device == slot) || HiddenSlots.Contains(slot) ||
        ReservedOutputs.Any(reservation => reservation.Address.Device == slot) ||
        Profile.Scripts.Any(s => s.Inputs.Values.Any(input => input.DeviceSlot == slot)) ||
        Profile.Routes.Any(route => RuntimeStack.Sources(route).Any(source => source.DeviceSlot == slot)) ||
        Profile.Shifts.Any(shift => shift.Source.DeviceSlot == slot) || GameBindings.Any(edit => edit.Address.Device == slot);

    public NativePlanSettings WithoutDevice(string slot) => this with
    {
        Profile = Profile with
        {
            Scripts = Profile.Scripts.Where(s => s.Inputs.Values.All(input => input.DeviceSlot != slot)).ToArray(),
            Routes = Profile.Routes.Where(route => RuntimeStack.Sources(route).All(source => source.DeviceSlot != slot)).ToArray(),
            Shifts = Profile.Shifts.Where(shift => shift.Source.DeviceSlot != slot).ToArray()
        },
        HiddenSlots = HiddenSlots.Where(id => id != slot).ToArray(),
        ReservedOutputs = ReservedOutputs.Where(reservation => reservation.Address.Device != slot).ToArray(),
        Xbox = Xbox.Where(item => item.Address.Device != slot).ToArray(),
        Shortcuts = Shortcuts.Where(item => item.Address.Device != slot).ToArray(),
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
        Profile.Scripts is not null && Profile.Scripts.All(ValidScript) &&
        Profile.Routes.All(route => route is not null && ValidRouteShape(route)) &&
        Profile.Modes.All(mode => mode is not null && !string.IsNullOrWhiteSpace(mode.Name)) &&
        Profile.Shifts.All(shift => shift?.Source is not null && ValidSource(shift.Source) && !string.IsNullOrWhiteSpace(shift.TargetMode)) &&
        ExtraDevices is not null && ExtraPairings is not null && VirtualDevices is not null &&
        ReservedOutputs is not null && ReservedOutputs.All(reservation => reservation is
            { Address: { } address, Output: { DeviceId: >= 1 and <= 16 } output } &&
            output is { Kind: "axis", InputId: >= 1 and <= 8 } or { Kind: "button", InputId: >= 1 and <= 128 } or { Kind: "hat", InputId: >= 1 and <= 4, Direction.Length: > 0 } &&
            !string.IsNullOrWhiteSpace(address.Device) && !string.IsNullOrWhiteSpace(address.Control) &&
            !string.IsNullOrWhiteSpace(address.Layer)) &&
        ReservedOutputs.Select(reservation => reservation.Address).Distinct().Count() == ReservedOutputs.Count &&
        ReservedOutputs.Select(reservation => reservation.Output).Distinct().Count() == ReservedOutputs.Count &&
        Xbox is not null && Xbox.All(item => item is { Address: not null, Target: >= 1 and <= 21 }) &&
        Xbox.Select(item => item.Address).Distinct().Count() == Xbox.Count &&
        Xbox.Select(item => item.Target).Distinct().Count() == Xbox.Count &&
        Shortcuts is not null && Shortcuts.All(item => item is { Address: not null, Action: not null, Shortcut.Length: > 0 }
            && ClassicShortcuts.Keys(item.Shortcut).Length > 0) &&
        HiddenSlots is not null && HiddenInstances is not null && DisabledVirtualDevices is not null && GameBindings is not null &&
        (StarCitizenVJoySlots is null || StarCitizenVJoyBindings.ValidSlotMappings(StarCitizenVJoySlots)) &&
        (GameVJoyDeviceId is null or >= 1 and <= 16) &&
        GameBindings.All(edit => edit is { Address: not null, Action: not null, ViaVJoy: true,
            RoutedOutput: { DeviceId: >= 1 and <= 16, Kind: "axis" or "button" or "hat", InputId: >= 1 } }) &&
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

    private static bool ValidScript(RuntimeScript s) =>
        s is { Code.Length: > 0 and <= 100000, Name.Length: > 0 and <= 100, Inputs: not null, Outputs: not null, Settings: not null }
        && s.Inputs.Values.All(input => input != null && ValidSource(input))
        && s.Outputs.Values.All(output => output != null && output.Kind != RuntimeOutputKind.Keyboard);

    private static bool ValidRouteShape(RuntimeRoute route) => route.Source is not null && ValidSource(route.Source) &&
        (route.Script == null || ValidScript(route.Script)) && route.Output?.Keys is not null && route.Output.Macro?.Valid != false && (route.Secondary is null || ValidSource(route.Secondary)) &&
        (route.SecondaryOutput is null || route.SecondaryOutput.Keys is not null && route.SecondaryOutput.Macro?.Valid != false) &&
        (route.Curve is null || route.Curve.Points is not null) &&
        route.Stack is not null && ValidSteps(route.Stack);

    private static bool ValidSteps(IReadOnlyList<RuntimeStackStep> steps) => steps.Count <= 128 &&
        steps.All(step => step?.Transform is { Stack.Count: 0 } transform && ValidRouteShape(transform) &&
            step.SecondaryBranch is not null && ValidSteps(step.SecondaryBranch));

    private static bool ValidSource(RuntimeSource source) => !string.IsNullOrWhiteSpace(source.DeviceSlot) && !string.IsNullOrWhiteSpace(source.Input);
}
