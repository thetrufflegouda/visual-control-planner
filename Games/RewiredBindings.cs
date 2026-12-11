using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using VisualControlsBinder.Inputs;

namespace VisualControlsBinder.Games;

internal sealed record RewiredVJoyAssignment(RewiredActionAddress Address, string Name, GremlinOutput Output);
internal sealed record RewiredPhysicalAssignment(RewiredActionAddress Address, RewiredPhysicalInput Input, bool Remove);

internal sealed class RewiredBindings
{
    private const string Hardware = "WindowsRawInputvJoy-VirtualJoystickBEAD1234";
    private static readonly string UnknownGuid = Guid.Empty.ToString();
    private static readonly XNamespace Rewired = "http://guavaman.com/rewired";
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly string _path;
    private readonly byte[] _original;
    private readonly int _bom;
    private readonly JsonNode _document;
    private readonly JsonObject _mapping;
    private readonly string _prefix;
    private readonly UnityActionCatalog.Player _player;
    private readonly UnityActionCatalog.RawInputElements _elements;
    private readonly string _knownActions;
    private readonly IReadOnlyDictionary<int, RewiredVJoyDevice> _devices;
    private readonly ILookup<int, GameAction> _actions;
    private readonly Dictionary<int, int> _duplicates = [];
    private bool _changed;

    public RewiredBindings(string path, UnityActionCatalog.Catalog catalog, IReadOnlyList<RewiredVJoyDevice> devices)
    {
        if (catalog.Players is not [var player] || catalog.RawInput is not { } elements)
            throw new InvalidDataException("The game's Rewired assets must identify a single player and a Windows Raw Input controller layout.");
        _player = player;
        _elements = elements;
        _knownActions = string.Join(',', catalog.Actions.Select(action => action.Id).Distinct(StringComparer.Ordinal));
        _actions = catalog.Actions.Where(action => action.Rewired is not null).ToLookup(action => action.Rewired!.ActionId);
        _devices = devices.GroupBy(device => device.Id).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single());
        _path = path;
        var file = new FileInfo(path);
        if (file.Length is <= 0 or > 16 * 1024 * 1024)
            throw new InvalidDataException("Choose a Rewired controls file no larger than 16 MB.");
        _original = File.ReadAllBytes(path);
        _bom = _original.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        using var json = JsonDocument.Parse(_original.AsMemory(_bom));
        var location = RewiredBindingStorage.FindMapping(json.RootElement) ??
            throw new InvalidDataException("Choose a save containing a single Rewired controls table.");
        _document = JsonNode.Parse(json.RootElement.GetRawText())!;
        JsonNode? controls = _document;
        foreach (string segment in location)
            controls = controls?[segment];
        _mapping = controls as JsonObject ?? throw new InvalidDataException("The Rewired controls table couldn't be read.");
        var prefixes = _mapping.Select(entry => entry.Key).Where(RewiredBindingStorage.IsControllerMap)
            .Select(key => key[..key.IndexOf('|')]).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (prefixes is not [var prefix])
            throw new InvalidDataException("This file contains more than one Rewired controls profile.");
        _prefix = prefix;
    }

    public NativeBindingWrite? Prepare(IReadOnlyList<RewiredVJoyAssignment> desired, IReadOnlyList<RewiredVJoyAssignment> previous)
    {
        var conflicts = desired.GroupBy(item => (item.Address.MapCategory, item.Output))
            .FirstOrDefault(group => group.Select(item => item.Address).Distinct().Skip(1).Any());
        if (conflicts is not null)
            throw new InvalidOperationException($"{conflicts.Key.Output} has multiple actions in the same game control category. Give them separate vJoy outputs.");
        var active = desired.Concat(previous.Where(item => _devices.ContainsKey(item.Output.DeviceId)))
            .Select(item => item.Output.DeviceId).Distinct().Order().ToArray();
        if (active.Length == 0)
            return null;
        LinkDevices(active);
        var changes = desired.Select(item => (item.Address, item.Output)).ToHashSet();
        foreach (var item in previous.Where(item => _duplicates.ContainsKey(item.Output.DeviceId) &&
            !changes.Contains((item.Address, item.Output))))
            Apply(item, remove: true);
        foreach (var item in desired.Distinct())
            Apply(item, remove: false);
        return Write();
    }

    public NativeBindingWrite? PreparePhysical(IReadOnlyList<RewiredPhysicalAssignment> desired)
    {
        if (desired.Where(item => !item.Remove).GroupBy(item => (item.Address.MapCategory, item.Input))
            .Any(group => group.Select(item => item.Address).Distinct().Skip(1).Any()))
            throw new InvalidOperationException("A physical input has more than one action in the same game control category.");
        if (desired.GroupBy(item => item.Input.Hardware).Any(group => group.Key.Length > 0 &&
            group.Select(item => item.Input.Instance).Distinct().Skip(1).Any()))
            throw new InvalidOperationException("Two controllers have the same game device name. Use vJoy to assign identical controllers separately.");
        foreach (var item in desired.OrderBy(item => !item.Remove))
        {
            var device = PhysicalController(item.Input, register: !item.Remove) ??
                throw new InvalidOperationException("Save controls in the game with this controller connected so VCP can identify its native device map.");
            if (!PhysicalElements(item.Input).TryGetValue(item.Input.Index, out int element))
                throw new InvalidOperationException("This control isn't defined in the game's Windows Raw Input layout.");
            ApplyMap(item.Address, device.Hardware, device.Duplicate, element, item.Input.Kind == "axis", item.Remove);
        }
        return Write();
    }

    public IReadOnlyList<RewiredActionAddress> ReadPhysical(RewiredPhysicalInput input)
    {
        if (PhysicalController(input) is not { } device ||
            !PhysicalElements(input).TryGetValue(input.Index, out int element))
            return [];
        var addresses = new List<RewiredActionAddress>();
        foreach (var map in _mapping.Where(entry => IsPlayerJoystickMap(entry.Key) &&
            RewiredBindingStorage.Setting(entry.Key, "hardwareIdentifier") == device.Hardware &&
            RewiredBindingStorage.Setting(entry.Key, "duplicate") == device.Duplicate.ToString(CultureInfo.InvariantCulture)))
        {
            if (map.Value is not JsonValue value || !value.TryGetValue<string>(out var xml) ||
                !int.TryParse(RewiredBindingStorage.Setting(map.Key, "categoryId"), NumberStyles.None, CultureInfo.InvariantCulture, out int category))
                continue;
            var group = ReadMap(xml).Root?.Element(Rewired + (input.Kind == "axis" ? "axisMaps" : "buttonMaps"));
            if (group is null)
                continue;
            foreach (var row in group.Elements(Rewired + "ActionElementMap"))
                if (Field(row, "elementIdentifierId") == element && Field(row, "actionId") is int action)
                {
                    var definition = _actions[action].FirstOrDefault(candidate => candidate.Rewired?.MapCategory == category);
                    var slot = definition is null ? null : RewiredBindingSlots.FromSaved(definition.IsAxis, input.Kind == "axis",
                        Field(row, "axisRange") ?? (input.Kind == "axis" ? 0 : 1), Field(row, "axisContribution") ?? 0);
                    addresses.Add(new RewiredActionAddress(action, category) { Slot = slot });
                }
        }
        return addresses.Distinct().ToArray();
    }

    private IReadOnlyDictionary<int, int> PhysicalElements(RewiredPhysicalInput input) =>
        input.Kind == "axis" ? _elements.Axes : _elements.Buttons;

    private (string Hardware, int Duplicate)? PhysicalController(RewiredPhysicalInput input, bool register = false)
    {
        string key = _prefix + "_ControllerAssignments";
        if (_mapping[key] is not JsonValue saved ||
            !saved.TryGetValue<string>(out var data) || JsonNode.Parse(data)?["players"] is not JsonArray players)
            return null;
        var player = players.OfType<JsonObject>().Where(row => Number(row, "id") is >= 0 and < 9999999).ToArray();
        if (player is not [var controllerOwner] || controllerOwner["joysticks"] is not JsonArray joystickList)
            return null;
        var joysticks = joystickList.OfType<JsonObject>().ToArray();
        int index = Array.FindIndex(joysticks, joystick => Guid.TryParse(Value(joystick, "instanceGuid"), out var guid) && guid == input.Instance);
        string? hardware = index >= 0 ? Value(joysticks[index], "hardwareIdentifier") : input.Hardware;
        if (hardware is null || !hardware.StartsWith("WindowsRawInput", StringComparison.Ordinal) || hardware == Hardware ||
            hardware.Contains('|'))
            return null;
        var possible = joysticks.Where(joystick => Value(joystick, "hardwareIdentifier") == hardware).ToArray();
        // Identical models require an explicit native device-order association when one may be offline.
        if (possible.Length != (index >= 0 ? 1 : 0))
            return null;
        var maps = _mapping.Where(entry => IsPlayerJoystickMap(entry.Key) &&
            RewiredBindingStorage.Setting(entry.Key, "hardwareIdentifier") == hardware).ToArray();
        var definitions = maps
            .Select(entry => RewiredBindingStorage.Setting(entry.Key, "hardwareGuid")).Distinct().ToArray();
        if (definitions is not [var native] || native != UnknownGuid ||
            maps.Any(entry => RewiredBindingStorage.Setting(entry.Key, "duplicate") != "0"))
            return null;
        if (register && index < 0)
        {
            var ids = players.OfType<JsonObject>().SelectMany(owner => (owner["joysticks"] as JsonArray ?? []).OfType<JsonObject>())
                .Select(joystick => Number(joystick, "id")).ToHashSet();
            int id = 0;
            while (ids.Contains(id))
                id++;
            joystickList.Add(new JsonObject { ["instanceGuid"] = input.Instance.ToString(), ["hardwareIdentifier"] = hardware, ["id"] = id });
            _mapping[key] = players.Root.ToJsonString(JsonOptions);
            _changed = true;
        }
        return (hardware, 0);
    }

    private bool IsPlayerJoystickMap(string key) => RewiredBindingStorage.IsControllerMap(key) &&
        RewiredBindingStorage.Setting(key, "playerName") == _player.Name &&
        RewiredBindingStorage.Setting(key, "layoutId") == "0" &&
        RewiredBindingStorage.Setting(key, "controllerMapType") == "JoystickMap";

    private NativeBindingWrite? Write()
    {
        if (!_changed)
            return null;
        var content = JsonSerializer.SerializeToUtf8Bytes(_document, JsonOptions);
        return new NativeBindingWrite(_path, _original, _bom == 0 ? content : [.. _original.AsSpan(0, _bom), .. content]);
    }

    private void LinkDevices(IReadOnlyList<int> active)
    {
        foreach (int id in active)
            if (!_devices.ContainsKey(id))
                throw new InvalidOperationException($"Windows can't see vJoy {id}. Apply its vJoy settings before writing game bindings.");
        if (_mapping.Any(entry => RewiredBindingStorage.IsControllerMap(entry.Key) &&
                RewiredBindingStorage.Setting(entry.Key, "hardwareIdentifier") is { } hardware &&
                hardware.Contains("vJoy", StringComparison.OrdinalIgnoreCase) &&
                (!hardware.Equals(Hardware, StringComparison.OrdinalIgnoreCase) ||
                    RewiredBindingStorage.Setting(entry.Key, "hardwareGuid") != UnknownGuid)))
            throw new InvalidDataException("This save uses a different vJoy input backend or hardware definition.");

        string key = _prefix + "_ControllerAssignments";
        var data = _mapping[key] is JsonValue saved && saved.TryGetValue<string>(out var text)
            ? JsonNode.Parse(text) as JsonObject : new JsonObject();
        if (data is null)
            throw new InvalidDataException("The game's Rewired controller assignments could not be read.");
        var players = data["players"] as JsonArray ?? new JsonArray();
        if (players.Parent is null)
            data["players"] = players;
        // The saved runtime player ID can differ from the ID in the editor assets.
        var humanPlayers = players.OfType<JsonObject>().Where(player => Number(player, "id") is >= 0 and < 9999999).ToArray();
        if (humanPlayers.Length > 1)
            throw new InvalidDataException("This controls save has multiple game players. Choose a single-player binding profile.");
        var target = humanPlayers.FirstOrDefault();
        if (target is null)
        {
            target = new JsonObject { ["id"] = 0, ["hasKeyboard"] = true, ["hasMouse"] = true };
            players.Add(target);
        }
        var joysticks = target["joysticks"] as JsonArray ?? new JsonArray();
        if (joysticks.Parent is null)
            target["joysticks"] = joysticks;
        var savedVJoys = joysticks.Select((node, index) => (Node: node as JsonObject, Index: index))
            .Where(entry => entry.Node is not null && Value(entry.Node, "hardwareIdentifier") == Hardware).ToArray();
        var byInstance = _devices.Values.ToDictionary(device => device.Instance);
        var savedOrder = savedVJoys.Select((entry, ordinal) =>
            (Node: entry.Node!, Ordinal: ordinal, Device: Guid.TryParse(Value(entry.Node!, "instanceGuid"), out var guid)
                ? byInstance.GetValueOrDefault(guid)?.Id : null)).ToArray();
        if (savedOrder.Where(entry => entry.Device.HasValue).GroupBy(entry => entry.Device).Any(group => group.Skip(1).Any()))
            throw new InvalidDataException("The Rewired profile lists the same vJoy device more than once.");
        var ordered = savedOrder.Where(entry => entry.Device.HasValue).ToList();
        var ids = players.OfType<JsonObject>().SelectMany(player => (player["joysticks"] as JsonArray ?? []).OfType<JsonObject>())
            .Select(item => Number(item, "id")).ToHashSet();
        foreach (int id in active.Where(id => savedOrder.All(entry => entry.Device != id)))
        {
            int nativeId = 0;
            while (!ids.Add(nativeId))
                nativeId++;
            ordered.Add((new JsonObject { ["instanceGuid"] = _devices[id].Instance.ToString(), ["hardwareIdentifier"] = Hardware, ["id"] = nativeId },
                -1, id));
        }
        // Rewired loads the saved instance GUID matches in order before attempting approximate matches.
        ordered.AddRange(savedOrder.Where(entry => !entry.Device.HasValue));
        for (int index = 0; index < ordered.Count; index++)
            if (ordered[index].Device is int device)
                _duplicates.Add(device, index);

        if (ordered.Select((entry, index) => entry.Ordinal != index).Any(changed => changed))
        {
            MoveControllerMaps(ordered.Select((entry, index) => (entry.Ordinal, Index: index))
                .Where(entry => entry.Ordinal >= 0).ToDictionary(entry => entry.Ordinal, entry => entry.Index), ordered.Count);
            var copies = ordered.Select(entry => entry.Node.DeepClone()).ToArray();
            for (int i = 0; i < copies.Length; i++)
                if (i < savedVJoys.Length)
                    joysticks[savedVJoys[i].Index] = copies[i];
                else
                    joysticks.Add(copies[i]);
            _mapping[key] = data.ToJsonString(JsonOptions);
            _changed = true;
        }
    }

    private void MoveControllerMaps(IReadOnlyDictionary<int, int> destination, int next)
    {
        var maps = _mapping.Where(entry => RewiredBindingStorage.Setting(entry.Key, "playerName") == _player.Name &&
            RewiredBindingStorage.Setting(entry.Key, "controllerMapType") == "JoystickMap" &&
            RewiredBindingStorage.Setting(entry.Key, "hardwareIdentifier") == Hardware &&
            RewiredBindingStorage.Setting(entry.Key, "dataType") is "ControllerMap" or "ControllerMap_KnownActionIds")
            .Select(entry => (entry.Key, entry.Value, Duplicate: RewiredBindingStorage.Setting(entry.Key, "duplicate")))
            .Where(entry => int.TryParse(entry.Duplicate, NumberStyles.None, CultureInfo.InvariantCulture, out _)).ToArray();
        var ordinals = new Dictionary<int, int>(destination);
        var moved = new List<(string Old, string New, JsonNode? Value)>();
        foreach (var map in maps)
        {
            int old = int.Parse(map.Duplicate!, CultureInfo.InvariantCulture);
            if (!ordinals.TryGetValue(old, out int updated))
                ordinals.Add(old, updated = next++);
            if (old != updated)
            {
                string key = string.Join('|', map.Key.Split('|').Select(part => part.StartsWith("duplicate=", StringComparison.Ordinal)
                    ? FormattableString.Invariant($"duplicate={updated}") : part));
                moved.Add((map.Key, key, map.Value?.DeepClone()));
            }
        }
        foreach (var map in moved)
            _mapping.Remove(map.Old);
        foreach (var map in moved)
            _mapping.Add(map.New, map.Value);
    }

    private void Apply(RewiredVJoyAssignment assignment, bool remove)
    {
        var output = assignment.Output;
        var control = _devices[output.DeviceId];
        bool axis = output.Kind == "axis";
        var entries = axis ? _elements.Axes : _elements.Buttons;
        if (!entries.TryGetValue(output.InputId, out int element) ||
            (!remove && !(axis ? control.Axes.Contains(output.InputId) : output.Kind == "button" && output.InputId <= control.Buttons)))
        {
            if (remove)
                return;
            throw new InvalidOperationException($"{output} isn't available in the game's Rewired controller layout.");
        }
        ApplyMap(assignment.Address, Hardware, _duplicates[output.DeviceId], element, axis, remove);
    }

    private void ApplyMap(RewiredActionAddress address, string hardware, int duplicate, int element, bool axis, bool remove)
    {
        var slot = address.Slot ?? new RewiredBindingSlot(axis, axis ? 0 : 1, 0);
        if (slot.IsAxis != axis || !RewiredBindingSlots.IsValid(slot))
            throw new InvalidOperationException("The selected input type doesn't match the game's binding slot.");
        int category = address.MapCategory;
        string details = FormattableString.Invariant(
            $"|controllerMapType=JoystickMap|categoryId={category}|layoutId=0|hardwareIdentifier={hardware}|hardwareGuid={UnknownGuid}|duplicate={duplicate}");
        string playerKey = $"{_prefix}|playerName={_player.Name}|dataType=ControllerMap";
        string key = playerKey + details;
        if (remove && _mapping[key] is null)
            return;
        var doc = _mapping[key] is JsonValue value && value.TryGetValue<string>(out string? xml)
            ? ReadMap(xml) : NewMap(category);
        var root = doc.Root!;
        if (root.Name != Rewired + "JoystickMap")
            throw new InvalidDataException("The vJoy controller map has an unexpected format.");
        string groupName = axis ? "axisMaps" : "buttonMaps";
        var group = root.Element(Rewired + groupName);
        if (group is null)
        {
            group = new XElement(Rewired + groupName);
            root.Add(group);
        }
        int action = address.ActionId;
        var matches = group.Elements(Rewired + "ActionElementMap")
            .Where(item => Field(item, "elementIdentifierId") == element && (remove
                ? Field(item, "actionId") == action && MatchSlot(item)
                : !axis || slot.AxisRange == 0 || Field(item, "axisRange") is 0 || Field(item, "axisRange") == slot.AxisRange)).ToArray();
        if (remove ? matches.Length == 0 :
            matches is [var only] && Field(only, "actionId") == action && MatchSlot(only) &&
            (string?)only.Element(Rewired + "enabled") == "true" && (string?)only.Element(Rewired + "invert") == "false")
            return;
        foreach (var match in matches)
            match.Remove();
        if (!remove)
            group.Add(Element("ActionElementMap",
                Element("actionCategoryId", 0), Element("actionId", action), Element("elementType", axis ? 0 : 1),
                Element("elementIdentifierId", element), Element("axisRange", slot.AxisRange), Element("invert", "false"),
                Element("axisContribution", slot.Contribution), Element("keyboardKeyCode", 0), Element("modifierKey1", 0),
                Element("modifierKey2", 0), Element("modifierKey3", 0), Element("enabled", "true")));
        _mapping[key] = doc.Declaration + doc.ToString(SaveOptions.DisableFormatting);
        if (!remove)
        {
            string known = playerKey + "_KnownActionIds" + details;
            _mapping[known] ??= _knownActions;
        }
        _changed = true;

        bool MatchSlot(XElement row) => Field(row, "axisRange") == slot.AxisRange && (Field(row, "axisContribution") ?? 0) == slot.Contribution;
    }

    private XDocument NewMap(int category)
    {
        string value = category.ToString(CultureInfo.InvariantCulture);
        var sample = _mapping.FirstOrDefault(entry => RewiredBindingStorage.IsControllerMap(entry.Key) &&
            RewiredBindingStorage.Setting(entry.Key, "playerName") == _player.Name &&
            RewiredBindingStorage.Setting(entry.Key, "categoryId") == value &&
            RewiredBindingStorage.Setting(entry.Key, "controllerMapType") == "JoystickMap").Value;
        var enabled = sample is JsonValue data && data.TryGetValue<string>(out var xml)
            ? (string?)ReadMap(xml).Root?.Element(Rewired + "enabled") ?? "true" : "true";
        return new XDocument(new XDeclaration("1.0", "utf-16", null), Element("JoystickMap",
            new XAttribute("dataVersion", "2"), new XAttribute("hardwareGuid", UnknownGuid),
            Element("sourceMapId", -1), Element("categoryId", category), Element("layoutId", 0), Element("name"),
            Element("hardwareGuid", UnknownGuid), Element("enabled", enabled), Element("buttonMaps"), Element("axisMaps")));
    }

    private static XDocument ReadMap(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024
        });
        return XDocument.Load(reader);
    }

    private static XElement Element(string name, params object[] content) => new(Rewired + name, content);
    private static int? Field(XElement item, string name) => (int?)item.Element(Rewired + name);
    private static int? Number(JsonObject item, string name) =>
        item[name] is JsonValue value && value.TryGetValue<int>(out int number) ? number : null;
    private static string? Value(JsonObject item, string name) =>
        item[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
