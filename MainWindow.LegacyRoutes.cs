using System.IO;
using System.Xml;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private (NativePlanSettings Settings, GremlinImportResult Import) ReadGremlinPlan(string path, NativePlanSettings settings)
    {
        var names = new Dictionary<string, string>(settings.ExtraDevices, StringComparer.Ordinal);
        var pairs = new Dictionary<string, NativeDevicePair>(settings.ExtraPairings, StringComparer.Ordinal);
        IReadOnlyList<JoystickDevice> connected;
        try { connected = RefreshConnectedDevices(); }
        catch { connected = []; }
        var slots = new Dictionary<Guid, string>();
        var used = _plan.Devices.Select(device => device.Id).Concat(names.Keys).ToHashSet(StringComparer.Ordinal);

        foreach (var device in GremlinPlanImporter.GetDevices(path))
        {
            string? slot = _plan.Devices.FirstOrDefault(planned => planned.InstanceId == device.InstanceId)?.Id;
            slot ??= pairs.FirstOrDefault(pair => pair.Value.InstanceId == device.InstanceId).Key;
            if (slot is null)
            {
                int index = 1;
                do { slot = $"controller-{index++}"; } while (!used.Add(slot));
                names[slot] = device.Name;
                if (connected.FirstOrDefault(item => item.Id == device.InstanceId) is { } physical)
                    pairs[slot] = new NativeDevicePair(physical.Id, physical.Product);
            }
            slots.Add(device.InstanceId, slot);
        }
        var import = GremlinPlanImporter.Read(path, slots);
        return (settings with { Profile = import.Profile, ExtraDevices = names, ExtraPairings = pairs }, import);
    }

    private string? MigrateLegacyRouting(GameTarget game)
    {
        string scope = ScopeOf(game);
        if (_plan.NativeRuntime?.ContainsKey(scope) == true)
            return null;

        var staged = _plan.VirtualRoutes.Where(route => route.Game == scope && route.Output is not null).ToArray();
        var removed = _plan.RemovedVirtualRoutes?.Where(route => route.Game == scope && !route.Applied).ToArray() ?? [];
        bool gremlinOutput = _plan.OutputModes.GetValueOrDefault(game.Id) == OutputMode.JoystickGremlin;
        var source = _plan.GremlinProfiles.GetValueOrDefault(game.Id) ??
            (gremlinOutput ? GremlinProfilePath(game) : "");

        if (staged.Length == 0 && removed.Length == 0 && string.IsNullOrWhiteSpace(source))
            return null;

        var settings = _plan.NativeSettings(scope);
        int unresolved = 0;
        string? sourceProblem = null;
        if (source.Length > 0)
        {
            if (!Path.IsPathFullyQualified(source) || source.StartsWith(@"\\") || source.StartsWith("//") || !File.Exists(source))
                sourceProblem = "The Gremlin profile could not be opened automatically. Use Import Gremlin in vJoy Settings to choose it.";
            else
                try
                {
                    var (updated, import) = ReadGremlinPlan(source, settings);
                    settings = updated;
                    unresolved = import.Notices.Count;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException
                    or ArgumentException or InvalidOperationException)
                {
                    sourceProblem = $"The Gremlin profile needs review in vJoy Settings. {error.Message}";
                }
        }

        var profile = settings.Profile;
        var routes = profile.Routes.ToList();
        var mapped = new Dictionary<(RuntimeSource Source, string Mode), RuntimeOutput>();
        string PlanMode(ControlAddress address) => address.Layer == GremlinShiftLayer ? NativeShiftMode : profile.BaseMode;
        foreach (var change in removed)
        {
            var signal = InputSignal.Parse(change.InputToken) ?? KnownSignal(change.Address);
            if (signal is null)
            {
                unresolved++;
                continue;
            }
            var input = new RuntimeSource(change.Address.Device, signal.Token);
            string mode = change.NativeMode ?? PlanMode(change.Address);
            routes.RemoveAll(route => route.Source == input && (route.Mode ?? profile.BaseMode) == mode &&
                route.Kind is RuntimeRouteKind.PassThrough or RuntimeRouteKind.RelativeAxis &&
                VirtualOutput(route.Output) == change.Output);
        }

        foreach (var route in staged)
        {
            if (route.Output is not { } output || KnownSignal(route.Address) is not { } signal || signal.Kind != output.Kind)
            {
                unresolved++;
                continue;
            }
            var sourceInput = new RuntimeSource(route.Address.Device, signal.Token);
            string mode = PlanMode(route.Address);
            var destination = new RuntimeOutput(output.DeviceId, output.Kind == "axis" ? RuntimeOutputKind.Axis : RuntimeOutputKind.Button, output.InputId);
            if (!mapped.TryAdd((sourceInput, mode), destination))
            {
                if (mapped[(sourceInput, mode)] != destination)
                    unresolved++;
                continue;
            }
            var index = routes.FindIndex(existing => existing.Source == sourceInput && (existing.Mode ?? profile.BaseMode) == mode &&
                existing.Kind is RuntimeRouteKind.PassThrough or RuntimeRouteKind.RelativeAxis && existing.Output.Kind == destination.Kind);
            if (index >= 0)
                routes[index] = routes[index] with { Output = destination };
            else
                routes.Add(new RuntimeRoute(sourceInput, RuntimeRouteKind.PassThrough, destination) { Mode = mode });
        }

        // A missing external profile can still leave usable routes in the plan.
        if (routes.Count > 0 || sourceProblem is null)
        {
            _plan.SetNativeSettings(scope, settings with { Profile = profile with { Routes = routes } });
            if (gremlinOutput)
                _plan.OutputModes[game.Id] = OutputMode.VcpNative;
        }

        if (sourceProblem is not null)
            return sourceProblem;
        if (unresolved > 0)
            return $"Migrated vJoy routes. {unresolved} legacy inputs or actions need review in vJoy Settings.";
        return routes.Count > 0 ? $"Migrated {routes.Count} routes to vJoy." : null;
    }
}
