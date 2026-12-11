using System.Globalization;

namespace VisualControlsBinder.Games;

internal sealed class WarThunderVJoyBindings
{
    private readonly WarThunderProfile _profile;
    private readonly Dictionary<int, DeviceCapabilities> _capabilities;
    private readonly Dictionary<int, DeviceMapping> _devices = [];
    private readonly int[] _unknownDevices;
    private readonly IReadOnlyList<WarThunderDevice> _pendingRows;
    private readonly WarThunderDevice[] _rows;
    private bool _pendingAdded;

    public WarThunderVJoyBindings(WarThunderProfile profile, IReadOnlyList<GremlinOutput> capabilities,
        int? confirmedDevice = null, IReadOnlyCollection<int>? requiredDevices = null)
    {
        _profile = profile;
        _capabilities = capabilities.Where(output => output.DeviceId is >= 1 and <= 16 && output is
                { Kind: "button", InputId: >= 1 and <= 128 } or { Kind: "axis", InputId: >= 1 and <= 8 })
            .Distinct().GroupBy(output => output.DeviceId).ToDictionary(group => group.Key, outputs => new DeviceCapabilities(
                outputs.ToHashSet(), outputs.Count(output => output.Kind == "button"),
                outputs.Where(output => output.Kind == "axis").Select(output => output.InputId).Order().ToArray()));

        // Match the saved rows against every enabled device before allocating new ranges for requested IDs.
        var unmatched = _capabilities.Keys.ToHashSet();
        foreach (var row in profile.Devices.Where(row => row.Connected &&
            row.VendorId == WarThunderProfile.VJoyVendorId && row.ProductId == WarThunderProfile.VJoyProductId))
        {
            int device = unmatched.Where(id => _capabilities[id].Matches(row))
                .OrderBy(id => id != confirmedDevice).ThenBy(id => id).FirstOrDefault();
            if (device == 0)
                continue;
            _devices.Add(device, new DeviceMapping(row, Saved: true));
            unmatched.Remove(device);
        }

        var requested = (requiredDevices ?? []).Distinct().Order().ToArray();
        _unknownDevices = requested.Where(id => !_capabilities.ContainsKey(id)).ToArray();
        var missing = requested.Where(unmatched.Contains).ToArray();
        _pendingRows = missing.Length == 0 ? [] : profile.PlanVJoyDevices(missing.Select(id =>
            (_capabilities[id].Buttons, _capabilities[id].Axes.Length)).ToArray());
        for (int i = 0; i < missing.Length; i++)
            _devices.Add(missing[i], new DeviceMapping(_pendingRows[i], Saved: false));
        _rows = [.. profile.Devices, .. _pendingRows];
    }

    public IReadOnlyList<int> RegisteredDeviceIds => _devices.Where(pair => pair.Value.Saved || _pendingAdded)
        .Select(pair => pair.Key).Order().ToArray();

    public IReadOnlyDictionary<GremlinOutput, RoutedBindingRead> Read(IReadOnlyCollection<GremlinOutput> outputs,
        IEnumerable<string>? knownAxisIds = null) =>
        RoutedBindingRead.Read(outputs, output =>
        {
            var input = Resolve(output);
            // Proposed ranges can accept assignments, but only registered ranges can hold saved bindings.
            return input.Mapping.Saved || _pendingAdded ? Token(output.Kind, input.Id) : string.Empty;
        }, _profile.ReadBindings(knownAxisIds).Distinct());

    public string Input(GremlinOutput output) => Token(output.Kind, Resolve(output).Id);

    public bool Apply(GameAction action, GremlinOutput output, BindingActivation activation, string? removeInput)
    {
        bool axis = output.Kind == "axis";
        bool axisButton = action.Map == WarThunderAxisButtons.Map;
        if (action.IsAxis != axis || axisButton && output.Kind != "button" ||
            !axisButton && action.Map != (axis ? "axes" : "hotkeys"))
            throw new InvalidOperationException($"{action.Name} needs a vJoy {(action.IsAxis ? "axis" : "button")}.");
        var input = Resolve(output);
        bool remove = removeInput is not null;
        if (remove && !string.Equals(removeInput, Token(output.Kind, input.Id), StringComparison.Ordinal))
            throw new InvalidOperationException("The selected vJoy route changed. Reload this War Thunder control before removing the binding.");
        if (remove && !input.Mapping.Saved && !_pendingAdded)
            return false;
        if (axisButton)
        {
            if (!WarThunderAxisButtons.TryParse(action.Id, out string axisId, out var role))
                throw new InvalidOperationException("Choose a War Thunder axis button role.");
            if (!remove && activation != BindingActivation.Default)
                throw new InvalidOperationException("War Thunder axis buttons use the axis's built-in timing.");
            var nativeActivation = activation == BindingActivation.Default ? BindingActivation.Tap : activation;
            return _profile.ApplyAxisButton(axisId, role, input.Id, remove, activation: nativeActivation);
        }
        return axis ? _profile.ApplyAxisSlot(action.Id, input.Mapping.Row, input.AxisSlot, remove)
            : _profile.ApplyButton(action.Id, input.Id, activation == BindingActivation.Default ? BindingActivation.Tap : activation, remove);
    }

    public IReadOnlyList<NativeBindingWrite> ToWrites(string? copyPath = null)
    {
        if (_unknownDevices.Length > 0)
            throw new InvalidOperationException($"Configure the button and axis layout for {string.Join(", ", _unknownDevices.Select(id => $"vJoy {id}"))} before writing War Thunder bindings.");
        if (_pendingRows.Count > 0 && !_pendingAdded)
        {
            _profile.AddVJoyDevices(_pendingRows);
            _pendingAdded = true;
        }
        return _profile.ToWrites(copyPath);
    }

    public void EnsureGameClosed() => _profile.EnsureGameClosed();

    private (DeviceMapping Mapping, int Id, int AxisSlot) Resolve(GremlinOutput output)
    {
        if (output.Kind is not ("axis" or "button"))
            throw new InvalidOperationException("Choose a vJoy button or axis for this War Thunder action.");
        if (!_capabilities.TryGetValue(output.DeviceId, out var capabilities) || !capabilities.Outputs.Contains(output))
            throw new InvalidOperationException($"vJoy {output.DeviceId} does not have this {output.Kind} in the enabled layout.");
        if (!_devices.TryGetValue(output.DeviceId, out var mapping))
            throw new InvalidOperationException($"The selected War Thunder controls do not register vJoy {output.DeviceId}.");
        bool axis = output.Kind == "axis";
        // vJoy emits its enabled standard HID axis usages in ascending order.
        int axisSlot = axis ? Array.IndexOf(capabilities.Axes, output.InputId) + 1 : 0;
        int id = axis ? mapping.Row.NativeAxisSlot(axisSlot) : mapping.Row.NativeButton(output.InputId);
        if (_rows.Any(other => !ReferenceEquals(other, mapping.Row) && (axis
            ? IsInRange(id, other.AxesOffset, other.AxesCount)
            : IsInRange(id, other.ButtonsOffset, other.ButtonsCount))))
            throw new InvalidOperationException("The saved War Thunder device map gives this input to more than one joystick.");
        return (mapping, id, axisSlot);
    }

    private static string Token(string kind, int id) =>
        $"{(kind == "axis" ? "axisId" : "joyButton")}:{id.ToString(CultureInfo.InvariantCulture)}";

    private static bool IsInRange(int id, int offset, int count) => offset >= 0 && id >= offset && id - offset < count;

    private sealed record DeviceMapping(WarThunderDevice Row, bool Saved);

    private sealed record DeviceCapabilities(HashSet<GremlinOutput> Outputs, int Buttons, int[] Axes)
    {
        public bool Matches(WarThunderDevice row) => Buttons == row.ButtonsCount && Axes.Length == row.AxesCount;
    }
}
