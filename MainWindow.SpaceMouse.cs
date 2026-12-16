using System.Text.RegularExpressions;
using VisualControlsBinder.Games;
using VisualControlsBinder.Inputs;
using VisualControlsBinder.Planner;

namespace VisualControlsBinder;

public partial class MainWindow
{
    // Axis actions that usually stay where the player sets them. The SpaceMouse cap springs back to centre.
    private static readonly Regex HeldPositionAction = new(
        @"\b(throttle|thrust|collective|mixture|propeller|zoom|flaps?|trim|power|speed limit\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private bool IsSpaceMouseSlot(string slot)
    {
        if (PlannedLayouts().FirstOrDefault(layout => layout.Id == slot) is { } layout &&
            string.Equals(layout.Manufacturer, "3Dconnexion", StringComparison.OrdinalIgnoreCase))
            return true;
        return _plan.Devices.FirstOrDefault(device => device.Id == slot) is { InstanceId: { } instance } &&
            _connected.FirstOrDefault(device => device.Id == instance) is { } connected && SpaceMouseAxes.IsSpaceMouse(connected);
    }

    private bool PlanHasSpaceMouse() => _plan.Devices.Any(device => IsSpaceMouseSlot(device.Id));

    private bool IsSpaceMouseAxis(ControlAddress address) =>
        _control?.Kind.Equals("axis", StringComparison.OrdinalIgnoreCase) == true && IsSpaceMouseSlot(address.Device);

    // DirectInput reports the cap as a running total, so only VCP's own reader gives the game usable values.
    private const string SpaceMouseNeedsVJoy =
        "The SpaceMouse cap reaches games only through VCP. Choose Virtual joystick (vJoy) as the output to assign its axes.";

    private static string? SpaceMouseHeldPositionWarning(GameAction action) =>
        action.IsAxis && HeldPositionAction.IsMatch(action.Name)
            ? $"{action.Name} returns to zero when you let go of the SpaceMouse cap. To hold a setting, use a Relative axis route instead."
            : null;
}
