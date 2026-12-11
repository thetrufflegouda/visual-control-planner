using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;
using VisualControlsBinder.Hardware;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder;

public partial class MainWindow
{
    private const string SetupPreferenceKey = @"Software\VisualControlsBinder";
    private const string SetupOffered = "PlanSetupOffered";
    private bool _vjoyDriverMissing;
    private RoutedEventHandler? _setupAction;
    private PlanSetupWindow? _planSetup;

    private async void BeginPlannerSetup(bool restoredPlan)
    {
        if (_closed)
            return;
        try
        {
            RefreshDriverAvailability();
            var pendingDrivers = DriverInstallation.ResumeAfterRestart();
            if (pendingDrivers.Length > 0)
                ShowDriverSetup(pendingDrivers, resume: true);

            using var preferences = Registry.CurrentUser.CreateSubKey(SetupPreferenceKey);
            bool separateSession = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VCP_WORKING_PLAN_PATH"));
            if (!separateSession && !restoredPlan && !_workingPlanUnreadable && preferences.GetValue(SetupOffered) is null)
            {
                await ShowPlanSetup(firstLaunch: true);
                preferences.SetValue(SetupOffered, 1);
            }
        }
        catch (Exception error) { Notify($"Setup could not be opened. {error.Message}"); }
    }

    private async Task ShowPlanSetup(bool firstLaunch)
    {
        var setup = new PlanSetupWindow(this, GamePicker.Items.OfType<GameTarget>().ToArray(), SelectedGame, firstLaunch,
            (owner, plan) => AddControllerLayouts(owner, plan).Select(item => item.Name).ToArray(),
            AddDetectedSetupControllers,
            plan => DetectedSetupControllers(plan).Select(item => item.Device.Name).ToArray());
        try
        {
            _planSetup = setup;
            if (setup.ShowDialog() != true)
                return;
        }
        finally { _planSetup = null; }
        if (setup.Game is not { } game)
            return;
        if (!await ReplacePlan(setup.Plan, null, game))
            return;
        if (setup.Output == OutputMode.VcpNative)
            OfferDriverSetup();
    }

    private (JoystickDevice Device, HardwareDefinition Layout)[] DetectedSetupControllers(BindingPlan plan)
    {
        var layouts = LibraryLayouts().Where(layout => !layout.IsAssemblyPart && !layout.GripOnly &&
            layout.CompatibleBaseIds.Count == 0).ToArray();
        return _connected.Where(device => !IsVJoy(device) && plan.Devices.All(slot => slot.InstanceId != device.Id))
            .Select(device => (Device: device, Matches: layouts.Where(layout => MatchesLayout(layout, device)).Take(2).ToArray()))
            .Where(item => item.Matches.Length == 1 && plan.Devices.All(slot => slot.LayoutId != item.Matches[0].Id || slot.InstanceId is not null))
            .Select(item => (item.Device, item.Matches[0])).ToArray();
    }

    private IReadOnlyList<string> AddDetectedSetupControllers(BindingPlan plan)
    {
        var added = new List<string>();
        foreach (var (device, layout) in DetectedSetupControllers(plan))
        {
            var slot = plan.AddDevice(layout.Id);
            plan.Devices[^1] = slot with { InstanceId = device.Id, ProductId = device.Product };
            added.Add(PlannedLayout(slot, layout).Name);
        }
        return added;
    }

    private void RefreshDriverAvailability()
    {
        _vjoyDriverMissing = DriverInstallation.MissingDrivers().Contains("vJoy");
        UpdateSetupGuide();
    }

    private void OfferDriverSetup()
    {
        try
        {
            var missing = DriverInstallation.MissingDrivers();
            if (missing.Length > 0)
                ShowDriverSetup(missing, resume: false);
            else
                RefreshDriverAvailability();
        }
        catch (Exception error) { Notify($"Could not open driver setup. {error.Message}"); }
    }

    private void ShowDriverSetup(string[] missing, bool resume)
    {
        new DriverSetupWindow(this, missing, resume).ShowDialog();
        RefreshDriverAvailability();
        ScanDevices();
    }

    private void SetupGuideActionClicked(object sender, RoutedEventArgs e) => _setupAction?.Invoke(sender, e);

    private void OpenAttachedMenu(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private void UpdateSetupGuide()
    {
        if (SetupGuide is null)
            return;
        AutoMapInputsButton.IsEnabled = _plan.Devices.Count > 0 && !_autoMapInProgress &&
            !_startingNative && !_exportInProgress && !IsGuidedLearning;
        SetupGuide.Visibility = Visibility.Collapsed;
        _setupAction = null;
        if (_readingDiagramSources || SelectedGame is not { } game || _hardware is null || _startingNative ||
            _exportInProgress || IsGuidedLearning)
            return;

        if (game.UsesFileActionCatalog && _actions.Count == 0)
            Show("Choose the game executable so VCP can look for its controls.", "Find game controls…", DiscoverCustomGameActions);
        else if (UsesVirtualRoutes(game) && NativeSettings(game) is { } settings &&
            settings.Profile.Routes.Count == 0 && settings.ReservedOutputs.Count == 0)
            Show("Create vJoy outputs for your controllers, then assign game actions.");
        else if (UsesVirtualRoutes(game) && _vjoyDriverMissing)
            Show("You can keep binding offline. Install vJoy when you’re ready to play.", "Set up vJoy…", (_, _) => OfferDriverSetup());
        else if (_control is null && !_plan.Edits.Any(edit => edit.Game == ScopeOf(game)) &&
            NativeSettings(game).GameBindings.Count == 0)
            Show("Pick a control on the controller image, then choose a game action.");

        void Show(string text, string? label = null, RoutedEventHandler? action = null)
        {
            SetupGuideText.Text = text;
            SetupGuideButton.Content = label;
            SetupGuideButton.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
            _setupAction = action;
            SetupGuide.Visibility = Visibility.Visible;
        }
    }
}
