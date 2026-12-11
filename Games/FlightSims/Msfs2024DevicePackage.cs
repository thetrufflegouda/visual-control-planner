using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using VisualControlsBinder.Inputs;

namespace VisualControlsBinder.Games;

internal static class Msfs2024DevicePackage
{
    private const string PackageName = "visual-control-planner-vjoy";
    private const string Creator = "Visual Control Planner";
    private const string Title = "Visual Control Planner vJoy";
    private static readonly string[] AircraftCategories = ["Airplane", "Helicopter", "Glider", "LighterThanAir", "Other"];
    private static readonly HashSet<string> GeneralContexts = new(
        ("3RD_PARTY ACTION_CAMERA ALWAYS ATC COCKPIT_CAMERA COCKPIT_GLOBAL_CAMERA COCKPIT_GLOBAL_CAMERA_TRANSLATE " +
        "COCKPIT_INTERACTIONS COCKPIT_INTERACTIONS_LOCK COCKPIT_VR_CAMERA CURSOR CURSOR_LOCK CURSOR_MODE_SWITCHES " +
        "DEBUG DEVMODE DEVMODECAMERA DRONE DRONE_GLOBAL EDITOR_CAMERA EDITOR_LOCK_FREE EDITOR_LOCK_ROTATION " +
        "EDITOR_LOCK_TRANSLATION EDITOR_TRANSVERSAL EFB EFB_CORE EXTERNAL_CAMERA FIXED_CAMERA GAME HANGAR_CAMERA " +
        "INGAME_UI INPUT_EVENTS INSTRUMENTS_CAMERA MENU MENU_CORE MENU_GLOBAL MENU_MOUSE MISSION_FLOW_TOOLS MODE_INTERACTION " +
        "MODE_PAUSE MODES PC_MODE_SWITCHES PHOTO_MODE_ACTIONS PHOTO_MODE_ROTATION PHOTO_MODE_SWITCHES PLAYER_CHARACTER_FPV " +
        "PLAYER_CHARACTER_INTERACTION PLAYER_CHARACTER_MOVEMENT REPLAY RTC SIM_SHORTCUT SLEW SMART_CAMERA SPECTATOR " +
        "TOOLBAR TOUCHSCREEN_INTERACTIONS TRUE_COCKPIT USER_CAMERA VIEW_MODE_SWITCHES WORLDMAP_COMMON WORLDMAP_PAD").Split(' '),
        StringComparer.Ordinal);

    internal static bool Exists(string communityFolder) => File.Exists(Path.Combine(communityFolder, PackageName, "manifest.json"));

    internal static IReadOnlyList<NativeBindingWrite> Prepare(string communityFolder, JoystickDevice device,
        IReadOnlyList<(GameAction Action, InputSignal Signal)> bindings)
    {
        string folder = Path.Combine(communityFolder, PackageName);
        if (bindings.Count == 0 && !Directory.Exists(folder))
            return [];
        byte[]? originalManifest = Snapshot("manifest.json");
        if (originalManifest is not null)
        {
            using var manifest = ReadJson(originalManifest, "manifest");
            if (manifest.RootElement.ValueKind != JsonValueKind.Object ||
                !manifest.RootElement.TryGetProperty("creator", out var creator) || creator.ValueKind != JsonValueKind.String || creator.GetString() != Creator ||
                !manifest.RootElement.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String || title.GetString() != Title)
                throw new InvalidOperationException("The Flight Simulator Community folder already has a package with VCP's name.");
        }
        else if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            throw new InvalidOperationException("The Flight Simulator Community folder already has a package with VCP's name.");

        string productId = (BitConverter.ToUInt32(device.Product.ToByteArray()) >> 16).ToString("X4", CultureInfo.InvariantCulture);
        var profiles = bindings.SelectMany(binding =>
        {
            string[] categories = Categories(binding.Action.Map);
            if (categories.Length == 0 || !binding.Action.Id.StartsWith("KEY_", StringComparison.Ordinal))
                throw new InvalidOperationException($"{binding.Action.Name} requires a saved aircraft-specific preset in Flight Simulator.");
            return categories.Select(category => (Category: category, binding.Action, binding.Signal));
        }).ToLookup(row => row.Category);

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (profiles.Count > 0)
        {
            files.Add("InputProfiles/DeviceConfig.xml", Xml(new XElement("DeviceConfig", new XElement("Device",
                new XAttribute("ProductId", "0x" + productId), new XAttribute("DisplayName", device.Name), new XAttribute("Platform", "PC")))));
        }
        foreach (var profile in profiles.OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var controller = new XElement("Device", new XAttribute("DeviceName", $"VCP vJoy {profile.Key}"),
                new XAttribute("GUID", device.Id.ToString("D")), new XAttribute("ProductID", productId), new XAttribute("CompositeID", 0),
                new XAttribute("HWVer", "1.0.0.0"), new XElement("Axes"));
            foreach (var context in profile.GroupBy(row => row.Action.Map).OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                var section = new XElement("Context", new XAttribute("ContextName", context.Key));
                foreach (var group in context.GroupBy(row => row.Action.Id).OrderBy(group => group.Key, StringComparer.Ordinal))
                {
                    var inputs = group.Select(row => row.Signal).Distinct().ToArray();
                    if (inputs.Length > 2 || inputs.Select(input => input.Kind == "axis").Distinct().Skip(1).Any())
                        throw new InvalidOperationException($"{group.First().Action.Name} accepts at most two inputs of the same type in Flight Simulator.");
                    var action = new XElement("Action", new XAttribute("ActionName", group.Key),
                        new XAttribute("Flag", inputs[0].Kind == "axis" ? 4 : 2), new XAttribute("ValueEvent", 0));
                    for (int i = 0; i < inputs.Length; i++)
                    {
                        var (code, information) = MsfsBindingProfile.Encode(inputs[i]);
                        action.Add(new XElement(i == 0 ? "Primary" : "Secondary", new XElement("KEY", new XAttribute("Information", information), code)));
                    }
                    section.Add(action);
                }
                controller.Add(section);
            }
            // The installed game packages use this spelling for packaged defaults.
            var definition = new XElement("DefaulftInput", new XAttribute("Primary", 1), new XAttribute("PlatformAvailability", "PC"),
                new XElement("Version", new XAttribute("Num", 0)), controller);
            files.Add($"InputProfiles/Categories/{profile.Key}/VCP_vJoy_{profile.Key}.xml", Xml(definition));
        }

        byte[]? originalLayout = Snapshot("layout.json");
        var previousDates = ReadDates(originalLayout);
        long now = DateTime.UtcNow.ToFileTimeUtc();
        var writes = new List<NativeBindingWrite>();
        var entries = files.Select(file =>
        {
            byte[]? original = Snapshot(file.Key);
            bool changed = original is null || !original.AsSpan().SequenceEqual(file.Value);
            if (changed)
                writes.Add(new(Path.Combine(folder, file.Key), original, file.Value));
            return new { path = file.Key, size = file.Value.Length, date = changed ? now : previousDates.GetValueOrDefault(file.Key, now) };
        }).ToArray();
        Stage("layout.json", originalLayout, JsonSerializer.SerializeToUtf8Bytes(new { content = entries }));
        Stage("manifest.json", originalManifest, JsonSerializer.SerializeToUtf8Bytes(new
        {
            dependencies = Array.Empty<string>(), content_type = "MISC", title = Title, creator = Creator,
            manufacturer = "", package_version = "1.0.0", minimum_game_version = "1.0.0", package_order_hint = "INPUT",
            export_type = "Community", total_package_size = files.Values.Sum(content => content.Length).ToString(CultureInfo.InvariantCulture)
        }));
        return writes;

        void Stage(string relative, byte[]? original, byte[] content)
        {
            if (original is null || !original.AsSpan().SequenceEqual(content))
                writes.Add(new(Path.Combine(folder, relative), original, content));
        }

        byte[]? Snapshot(string relative)
        {
            string path = Path.Combine(folder, relative);
            for (string? item = path; item is not null && !string.Equals(item, communityFolder, StringComparison.OrdinalIgnoreCase); item = Path.GetDirectoryName(item))
                if ((Directory.Exists(item) || File.Exists(item)) && (File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("The VCP Flight Simulator package contains a link to another location.");
            if (!File.Exists(path))
                return null;
            if (new FileInfo(path).Length > 16 * 1024 * 1024)
                throw new InvalidDataException("An existing VCP Flight Simulator package file is too large.");
            return File.ReadAllBytes(path);
        }
    }

    private static byte[] Xml(XElement element) =>
        Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + element);

    private static Dictionary<string, long> ReadDates(byte[]? layout)
    {
        if (layout is null)
            return new(StringComparer.Ordinal);
        using var document = ReadJson(layout, "layout");
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The VCP Flight Simulator package layout is invalid.");
        var dates = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var entry in content.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("path", out var path) ||
                path.ValueKind != JsonValueKind.String || !entry.TryGetProperty("date", out var date) ||
                date.ValueKind != JsonValueKind.Number || !date.TryGetInt64(out long timestamp) || !dates.TryAdd(path.GetString()!, timestamp))
                throw new InvalidDataException("The VCP Flight Simulator package layout is invalid.");
        }
        return dates;
    }

    private static JsonDocument ReadJson(byte[] bytes, string name)
    {
        try { return JsonDocument.Parse(bytes); }
        catch (JsonException error) { throw new InvalidDataException($"The VCP Flight Simulator package {name} is invalid.", error); }
    }

    private static string[] Categories(string context) => context switch
    {
        "AIRCRAFT" => ["Airplane", "Helicopter", "Glider", "LighterThanAir"],
        "AIRCRAFT_ACTIVE_INTERACTION" or "BASIC_CONTROL" or "INSTRUMENTS_CONTROL" or "RUDDER_AXIS" or "SURFACES" or "THROTTLE" => AircraftCategories,
        "PLANE" => ["Airplane"],
        "AIRCRAFT_PC" or "BASIC_CONTROL_HELICOPTER" or "HELICOPTER" or "HELICOPTER_ACTIVE_INTERACTION" or "SURFACES_HELICOPTER" => ["Helicopter"],
        "GLIDER" => ["Glider"],
        "BASIC_CONTROL_LIGHTER_THAN_AIR" or "LIGHTER_THAN_AIR" or "SURFACES_LIGHTER_THAN_AIR" => ["LighterThanAir"],
        _ => GeneralContexts.Contains(context) ? ["Transversal"] : []
    };
}
