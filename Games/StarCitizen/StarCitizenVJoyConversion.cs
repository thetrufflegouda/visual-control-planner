using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using VisualControlsBinder.Inputs;

namespace VisualControlsBinder.Games;

internal sealed record StarCitizenPhysicalBinding(int Slot, InputSignal Signal, GameBinding Binding);

internal sealed class StarCitizenVJoyConversion
{
    private const string FilePrefix = "layout_";
    private const string FileSuffix = "_exported";
    private static readonly string VirtualProduct = $"vJoy Device  {{{StarCitizenVJoyBindings.ProductId.ToString().ToUpperInvariant()}}}";
    private static readonly Regex JoystickInput = new(@"^js([1-9][0-9]*)_(.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex JoystickReference = new(@"(?<![A-Za-z0-9])js[0-9]+_", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly XDocument _source;
    private readonly IReadOnlyDictionary<int, StarCitizenDevice> _registered;

    private StarCitizenVJoyConversion(string path, XDocument source)
    {
        SourcePath = path;
        _source = StarCitizenProfile.ExportDocument(source);
        var root = _source.Root!;

        var issues = new List<string>();
        var registered = new Dictionary<int, StarCitizenDevice>();
        foreach (var option in JoystickOptions(root))
        {
            if (!TrySlot(option.Attribute("instance")?.Value, out int slot))
            {
                issues.Add("A joystick device option has an invalid game slot.");
                continue;
            }
            var product = option.Attribute("Product")?.Value ?? "";
            if (!registered.TryAdd(slot, new StarCitizenDevice(slot, product)))
                issues.Add($"Joystick slot js{slot} is registered more than once.");
        }

        var rows = new List<StarCitizenPhysicalBinding>();
        foreach (var rebind in Rebindings(root))
        {
            var input = rebind.Attribute("input")?.Value;
            if (input is null || !JoystickReference.IsMatch(input))
                continue;
            var map = rebind.Parent?.Parent?.Attribute("name")?.Value;
            var action = rebind.Parent?.Attribute("name")?.Value;
            if (string.IsNullOrWhiteSpace(map) || string.IsNullOrWhiteSpace(action))
            {
                issues.Add("A joystick binding has an unnamed action or action map.");
                continue;
            }
            if (!TryInput(input, out int slot, out var signal))
            {
                issues.Add($"Unsupported joystick input on {map} / {action}: {input.Trim()}.");
                continue;
            }
            if (signal is null)
                continue;
            string? activation = rebind.Attribute("activationMode")?.Value;
            rows.Add(new StarCitizenPhysicalBinding(slot, signal, new GameBinding(map, action, input)
            {
                NativeActivation = activation,
                Activation = activation switch
                {
                    "tap" => BindingActivation.Tap,
                    "double_tap" => BindingActivation.DoubleTap,
                    "delayed_press" => BindingActivation.Hold,
                    _ => BindingActivation.Default
                }
            }));
        }

        foreach (var attribute in root.DescendantsAndSelf().Attributes().Where(attribute =>
            !(attribute.Parent?.Name == "rebind" && attribute.Name.LocalName is "input" or "defaultInput") &&
            attribute.Name.LocalName is "input" or "defaultInput" &&
            JoystickReference.IsMatch(attribute.Value)))
            issues.Add($"Unsupported joystick reference in {attribute.Parent!.Name.LocalName}/@{attribute.Name.LocalName}.");

        _registered = registered;
        bool IsVirtualSlot(int slot) => registered.GetValueOrDefault(slot)?.ProductGuid == StarCitizenVJoyBindings.ProductId;
        ExistingVirtualSlots = registered.Values.Where(device => IsVirtualSlot(device.Instance)).OrderBy(device => device.Instance).ToArray();
        ExistingVirtualBindings = rows.Where(row => IsVirtualSlot(row.Slot)).ToArray();
        PhysicalBindings = rows.Where(row => !IsVirtualSlot(row.Slot)).ToArray();
        PhysicalSlots = PhysicalBindings.Select(row => row.Slot).Distinct().Order()
            .Select(slot => registered.GetValueOrDefault(slot) ?? new StarCitizenDevice(slot, "")).ToArray();
        foreach (var row in ExistingVirtualBindings.Where(row => row.Signal.Kind == "hat"))
            issues.Add($"The existing vJoy slot js{row.Slot} uses {row.Signal.Token}. This conversion requires existing vJoy buttons and axes.");
        Issues = issues.Distinct(StringComparer.Ordinal).ToArray();
    }

    public string SourcePath { get; }
    public IReadOnlyList<StarCitizenDevice> PhysicalSlots { get; }
    public IReadOnlyList<StarCitizenPhysicalBinding> PhysicalBindings { get; }
    public IReadOnlyList<StarCitizenDevice> ExistingVirtualSlots { get; }
    public IReadOnlyList<StarCitizenPhysicalBinding> ExistingVirtualBindings { get; }
    public IReadOnlyList<string> Issues { get; }

    public static StarCitizenVJoyConversion Read(string path)
    {
        path = Path.GetFullPath(path);
        using var file = File.OpenRead(path);
        using var xml = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        return new StarCitizenVJoyConversion(path, XDocument.Load(xml, LoadOptions.PreserveWhitespace));
    }

    public NativeBindingWrite CreateWrite(string copyPath,
        IReadOnlyDictionary<(int Slot, string Token), GremlinOutput> routes,
        IReadOnlyDictionary<int, int> virtualSlots)
    {
        if (Issues.Count > 0)
            throw new InvalidDataException(string.Join(Environment.NewLine, Issues));
        copyPath = Path.GetFullPath(copyPath);
        if (copyPath.Equals(SourcePath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a new Star Citizen profile filename.", nameof(copyPath));
        string filename = Path.GetFileNameWithoutExtension(copyPath);
        if (!Path.GetExtension(copyPath).Equals(".xml", StringComparison.OrdinalIgnoreCase) ||
            !filename.StartsWith(FilePrefix, StringComparison.OrdinalIgnoreCase) ||
            !filename.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase) ||
            filename.Length <= FilePrefix.Length + FileSuffix.Length ||
            string.IsNullOrWhiteSpace(filename[FilePrefix.Length..^FileSuffix.Length]))
            throw new ArgumentException("Use the Star Citizen export filename format layout_Name_exported.xml.", nameof(copyPath));

        ValidateRoutes(routes, virtualSlots);
        var destinationsBySource = routes.GroupBy(route => route.Key.Slot).ToDictionary(group => group.Key,
            group => group.Select(route => virtualSlots[route.Value.DeviceId]).Distinct().Order().ToArray());
        var targetSlots = virtualSlots.Values.Order().ToArray();
        var boundSlots = destinationsBySource.Values.SelectMany(slots => slots).Distinct().Order().ToArray();

        var copy = new XDocument(_source);
        var root = copy.Root!;
        string name = filename[FilePrefix.Length..^FileSuffix.Length];
        root.SetAttributeValue("profileName", name);
        var header = root.Element("CustomisationUIHeader");
        header?.SetAttributeValue("label", name);
        RewriteOptions(root, destinationsBySource, targetSlots);
        RewriteDeviceOptions(root, routes);
        if (header is not null)
            RewriteHeaderDevices(header, destinationsBySource, targetSlots);
        RewriteBindings(root, routes, virtualSlots, destinationsBySource, boundSlots);

        using var bytes = new MemoryStream();
        using (var xml = XmlWriter.Create(bytes, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false), OmitXmlDeclaration = copy.Declaration is null, NewLineHandling = NewLineHandling.None
        }))
            copy.Save(xml);
        return new NativeBindingWrite(copyPath, null, bytes.ToArray());
    }

    private void ValidateRoutes(IReadOnlyDictionary<(int Slot, string Token), GremlinOutput> routes,
        IReadOnlyDictionary<int, int> virtualSlots)
    {
        var bindings = PhysicalBindings.Concat(ExistingVirtualBindings).DistinctBy(row => (row.Slot, row.Signal.Token)).ToArray();
        if (bindings.Length == 0)
            throw new InvalidDataException("The source profile has no supported joystick bindings to convert.");
        if (virtualSlots.Any(slot => slot.Key is < 1 or > 16) ||
            !virtualSlots.OrderBy(slot => slot.Key).Select(slot => slot.Value).SequenceEqual(Enumerable.Range(1, virtualSlots.Count)))
            throw new InvalidDataException("Star Citizen vJoy slots must start at 1 and follow ascending vJoy device IDs.");
        var outputs = new HashSet<GremlinOutput>();
        foreach (var binding in bindings)
        {
            if (!routes.TryGetValue((binding.Slot, binding.Signal.Token), out var output) || output is null ||
                !virtualSlots.ContainsKey(output.DeviceId) || !MatchesKind(binding.Signal, output))
                throw new InvalidDataException($"Choose a compatible vJoy output for js{binding.Slot}_{binding.Signal.Token}.");
            if (_registered.GetValueOrDefault(binding.Slot)?.ProductGuid == StarCitizenVJoyBindings.ProductId &&
                output.InputId != binding.Signal.Index)
                throw new InvalidDataException($"The existing virtual input js{binding.Slot}_{binding.Signal.Token} would be renumbered.");
            if (!outputs.Add(output))
                throw new InvalidDataException($"{output} is already mapped to a different joystick input.");
        }
        if (routes.Count != bindings.Length)
            throw new InvalidDataException("The converted routes must match the source joystick bindings.");
        foreach (var virtualGroup in ExistingVirtualBindings.GroupBy(row => row.Slot))
            if (virtualGroup.Select(row => routes[(row.Slot, row.Signal.Token)].DeviceId).Distinct().Skip(1).Any())
                throw new InvalidDataException($"Existing virtual slot js{virtualGroup.Key} must keep one vJoy device.");
    }

    private static bool MatchesKind(InputSignal signal, GremlinOutput output) => signal.Kind == "axis"
        ? output is { Kind: "axis", InputId: >= 1 and <= 8 }
        : output is { Kind: "button", InputId: >= 1 and <= 128 };

    private static void RewriteBindings(XElement root,
        IReadOnlyDictionary<(int Slot, string Token), GremlinOutput> routes, IReadOnlyDictionary<int, int> virtualSlots,
        IReadOnlyDictionary<int, int[]> destinationsBySource, int[] targetSlots)
    {
        foreach (var action in root.Elements("actionmap").Elements("action"))
        {
            var blanks = new List<(XElement Row, int[] Slots)>();
            var boundSlots = new HashSet<int>();
            foreach (var rebind in action.Elements("rebind").ToArray())
            {
                if (rebind.Attribute("defaultInput") is { } original && JoystickReference.IsMatch(original.Value))
                {
                    if (!TryInput(original.Value, out int defaultSlot, out var defaultSignal) || defaultSignal is null ||
                        !routes.TryGetValue((defaultSlot, defaultSignal.Token), out var defaultOutput))
                        throw new InvalidDataException("A joystick defaultInput reference cannot be matched to a converted control.");
                    original.Value = DestinationInput(defaultOutput, virtualSlots);
                }

                var input = rebind.Attribute("input");
                if (input is null || !TryInput(input.Value, out int sourceSlot, out var signal))
                    continue;
                if (signal is null)
                {
                    blanks.Add((rebind, destinationsBySource.GetValueOrDefault(sourceSlot) ?? targetSlots));
                    continue;
                }
                var output = routes[(sourceSlot, signal.Token)];
                input.Value = DestinationInput(output, virtualSlots);
                boundSlots.Add(virtualSlots[output.DeviceId]);
            }

            var keptBlanks = new Dictionary<int, XElement>();
            foreach (var (row, slots) in blanks)
            {
                foreach (int slot in slots.Where(slot => !boundSlots.Contains(slot)))
                {
                    var blank = new XElement(row);
                    blank.SetAttributeValue("input", $"js{slot}_ ");
                    if (keptBlanks.TryGetValue(slot, out var earlier))
                    {
                        if (!SameOptions(earlier, blank))
                            throw new InvalidDataException($"Joystick unbind entries for {action.Attribute("name")?.Value} conflict in js{slot}.");
                        continue;
                    }
                    row.AddBeforeSelf(blank);
                    keptBlanks.Add(slot, blank);
                }
                row.Remove();
            }
        }
    }

    private static string DestinationInput(GremlinOutput output, IReadOnlyDictionary<int, int> virtualSlots) =>
        $"js{virtualSlots[output.DeviceId]}_{DestinationSignal(output).Token}";

    private static InputSignal DestinationSignal(GremlinOutput output) => output.Kind == "axis"
        ? InputSignal.Axis(output.InputId) : InputSignal.Button(output.InputId);

    private static void RewriteOptions(XElement root, IReadOnlyDictionary<int, int[]> destinations, int[] targetSlots)
    {
        var old = JoystickOptions(root).ToArray();
        var replacement = targetSlots.Select(slot =>
        {
            var result = new XElement("options", new XAttribute("type", "joystick"), new XAttribute("instance", slot),
                new XAttribute("Product", VirtualProduct));
            var incoming = old.Where(option => IsSourceFor(option, destinations, slot));
            foreach (var source in incoming)
                MergeDeviceElement(result, source, ["type", "instance", "Product"], $"joystick settings for js{slot}");
            return result;
        }).ToArray();
        ReplaceElements(root, old, replacement, root.Elements("actionmap").FirstOrDefault());
    }

    private static void RewriteHeaderDevices(XElement header, IReadOnlyDictionary<int, int[]> destinations, int[] targetSlots)
    {
        var devices = header.Element("devices");
        if (devices is null)
        {
            devices = new XElement("devices");
            header.AddFirst(devices);
        }
        var old = devices.Elements("joystick").ToArray();
        var replacement = targetSlots.Select(slot =>
        {
            var result = new XElement("joystick", new XAttribute("instance", slot));
            foreach (var source in old.Where(option => IsSourceFor(option, destinations, slot)))
                MergeDeviceElement(result, source, ["instance"], $"joystick header settings for js{slot}");
            return result;
        }).ToArray();
        ReplaceElements(devices, old, replacement, null);
    }

    private static bool IsSourceFor(XElement option, IReadOnlyDictionary<int, int[]> destinations, int target) =>
        TrySlot(option.Attribute("instance")?.Value, out int original) && destinations.GetValueOrDefault(original)?.Contains(target) == true;

    private static void ReplaceElements(XElement parent, XElement[] old, XElement[] replacement, XElement? before)
    {
        if ((old.FirstOrDefault() ?? before) is { } anchor)
            anchor.AddBeforeSelf(replacement);
        else
            parent.Add(replacement);
        foreach (var element in old)
            element.Remove();
    }

    private static void MergeDeviceElement(XElement target, XElement source, string[] identity, string label)
    {
        foreach (var attribute in source.Attributes().Where(attribute => !identity.Contains(attribute.Name.LocalName)))
        {
            if (target.Attribute(attribute.Name) is { } previous && previous.Value != attribute.Value)
                throw new InvalidDataException($"The source profile has conflicting {label} ({attribute.Name.LocalName}).");
            target.SetAttributeValue(attribute.Name, attribute.Value);
        }

        foreach (var child in source.Elements())
        {
            var previous = target.Element(child.Name);
            if (previous is null)
                target.Add(new XElement(child));
            else if (!SameOptions(previous, child))
                throw new InvalidDataException($"The source profile has conflicting {label} ({child.Name.LocalName}). Use separate vJoy devices for those source slots.");
        }

        if (source.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value)))
            throw new InvalidDataException($"The source profile has unsupported text in {label}.");
    }

    private void RewriteDeviceOptions(XElement root, IReadOnlyDictionary<(int Slot, string Token), GremlinOutput> routes)
    {
        var options = root.Elements("deviceoptions").ToArray();
        var virtualOptions = new List<XElement>();
        var calibration = new Dictionary<(int Slot, string Token), List<XElement>>();
        foreach (var option in options)
        {
            string name = option.Attribute("name")?.Value ?? "";
            var identity = new StarCitizenDevice(0, name).ProductGuid;
            var exact = _registered.Values.Where(device => device.Product.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
            var matches = exact.Length > 0 ? exact : _registered.Values.Where(device =>
                identity.HasValue && device.ProductGuid == identity).ToArray();
            if (identity == StarCitizenVJoyBindings.ProductId ||
                matches.Any(device => device.ProductGuid == StarCitizenVJoyBindings.ProductId))
                virtualOptions.Add(option);
            if (matches.Length == 0)
                continue;

            foreach (var entry in option.Elements("option"))
            {
                if (InputSignal.Parse(entry.Attribute("input")?.Value) is not { Kind: "axis" } signal)
                    continue;
                foreach (var device in matches)
                {
                    if (!calibration.TryGetValue((device.Instance, signal.Token), out var entries))
                        calibration.Add((device.Instance, signal.Token), entries = []);
                    entries.Add(entry);
                }
            }
        }

        var target = new XElement("deviceoptions", new XAttribute("name", VirtualProduct));
        foreach (var option in virtualOptions)
        {
            var preserved = new XElement(option);
            preserved.Elements("option").Where(entry => InputSignal.Parse(entry.Attribute("input")?.Value)?.Kind == "axis").Remove();
            foreach (var child in preserved.Elements("option").ToArray())
            {
                if (!target.Elements("option").Any(previous => SameOptions(previous, child)))
                    target.Add(new XElement(child));
                child.Remove();
            }
            MergeDeviceElement(target, preserved, ["name"], "vJoy device settings");
        }

        var mappedAxes = routes.Where(route => route.Value.Kind == "axis").ToLookup(route => route.Value.InputId);
        foreach (var axis in mappedAxes)
        {
            string token = InputSignal.Axis(axis.Key).Token;
            var choices = axis.Select(route => (calibration.GetValueOrDefault(route.Key) ?? [])
                .Select(option => WithInput(option, token)).ToArray()).ToArray();
            if (choices.Skip(1).Any(choice => !SameOptionSet(choices[0], choice)))
                throw new InvalidDataException($"More than one vJoy device uses axis {token.ToUpperInvariant()} with different Star Citizen calibration. Use distinct virtual axis inputs.");
            target.Add(choices[0]);
        }

        foreach (var entry in virtualOptions.SelectMany(option => option.Elements("option")))
        {
            if (InputSignal.Parse(entry.Attribute("input")?.Value) is { Kind: "axis" } signal &&
                !mappedAxes.Contains(signal.Index) && !target.Elements("option").Any(previous => SameOptions(previous, entry)))
                target.Add(new XElement(entry));
        }
        XElement[] replacement = target.HasElements || target.Attributes().Count() > 1 ? [target] : [];
        ReplaceElements(root, virtualOptions.ToArray(), replacement, root.Elements("actionmap").FirstOrDefault());
    }

    private static XElement WithInput(XElement source, string input)
    {
        var copy = new XElement(source);
        copy.SetAttributeValue("input", input);
        return copy;
    }

    private static bool SameOptionSet(XElement[] first, XElement[] second) =>
        first.Select(CanonicalOption).Order(StringComparer.Ordinal)
            .SequenceEqual(second.Select(CanonicalOption).Order(StringComparer.Ordinal), StringComparer.Ordinal);

    private static bool SameOptions(XElement first, XElement second) =>
        string.Equals(CanonicalOption(first), CanonicalOption(second), StringComparison.Ordinal);

    private static string CanonicalOption(XElement source) =>
        Normalize(source).ToString(SaveOptions.DisableFormatting);

    private static XElement Normalize(XElement source) => new(source.Name,
        source.Attributes().OrderBy(attribute => attribute.Name.ToString(), StringComparer.Ordinal),
        source.Nodes().Where(node => node is not XText text || !string.IsNullOrWhiteSpace(text.Value))
            .Select(node => node is XElement element ? Normalize(element) : node));

    private static IEnumerable<XElement> JoystickOptions(XElement root) => root.Elements("options")
        .Where(element => string.Equals(element.Attribute("type")?.Value, "joystick", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<XElement> Rebindings(XElement root) => root.Elements("actionmap").Elements("action").Elements("rebind");

    private static bool TryInput(string input, out int slot, out InputSignal? signal)
    {
        slot = 0;
        signal = null;
        var match = JoystickInput.Match(input.Trim());
        if (!match.Success || !TrySlot(match.Groups[1].Value, out slot))
            return false;
        string token = match.Groups[2].Value;
        return token.Length == 0 || (signal = InputSignal.Parse(token)) is not null &&
            signal.Token.Equals(token, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TrySlot(string? value, out int slot) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out slot) && slot > 0;
}
