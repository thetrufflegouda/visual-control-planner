using System.Globalization;

namespace VisualControlsBinder.Games;

internal sealed record RewiredActionLabels(bool UserAssignable, string Positive, string Negative);
internal sealed record RewiredSavedBinding(int ActionId, int MapCategory, bool IsAxis, int Range, int Contribution);

internal static class RewiredBindingSlots
{
    internal static IEnumerable<GameAction> Expand(UnityActionCatalog.Catalog catalog, IReadOnlyList<RewiredSavedBinding> saved)
    {
        var observed = saved.ToLookup(binding => binding.ActionId);
        foreach (var action in catalog.Actions)
        {
            if (!int.TryParse(action.Id, NumberStyles.None, CultureInfo.InvariantCulture, out int id))
                continue;
            var labels = catalog.Labels.GetValueOrDefault(id);
            if (labels?.UserAssignable == false && !observed.Contains(id))
                continue;

            yield return action;
            if (action.Rewired is not { } native)
                continue;

            var slots = new HashSet<RewiredBindingSlot>();
            if (action.IsAxis)
            {
                slots.Add(new(false, 1, 0));
                slots.Add(new(false, 1, 1));
            }
            foreach (var binding in observed[id])
                if (binding.MapCategory == native.MapCategory && FromSaved(action.IsAxis, binding.IsAxis, binding.Range, binding.Contribution) is { } slot)
                    slots.Add(slot);

            foreach (var slot in slots.OrderBy(slot => slot.IsAxis).ThenBy(slot => slot.AxisRange).ThenBy(slot => slot.Contribution))
            {
                string name = Name(action.Name, slot, labels);
                string slotId = FormattableString.Invariant($"{action.Id}/{(slot.IsAxis ? "axis" : "button")}/{slot.AxisRange}/{slot.Contribution}");
                yield return action with { Id = slotId, Name = name, IsAxis = slot.IsAxis, Rewired = native with { Slot = slot } };
            }
        }
    }

    internal static RewiredBindingSlot? FromSaved(bool actionIsAxis, bool inputIsAxis, int range, int contribution)
    {
        if (!IsValid(new(inputIsAxis, inputIsAxis ? range : 1, contribution)))
            return null;
        if (inputIsAxis)
            return actionIsAxis && range == 0 && contribution == 0 ? null : new(true, range, contribution);
        return actionIsAxis ? new(false, 1, contribution) : null;
    }

    internal static bool IsValid(RewiredBindingSlot slot) => slot.Contribution is 0 or 1 &&
        (slot.IsAxis ? slot.AxisRange is >= 0 and <= 2 : slot.AxisRange == 1);

    private static string Name(string action, RewiredBindingSlot slot, RewiredActionLabels? labels)
    {
        if (slot.IsAxis)
        {
            string range = slot.AxisRange switch { 1 => " +", 2 => " −", _ => "" };
            return $"{action} (Axis{range}{(slot.Contribution == 1 ? ", negative" : "")})";
        }
        string? direction = slot.Contribution == 0 ? labels?.Positive : labels?.Negative;
        string sign = slot.Contribution == 0 ? "+" : "−";
        return direction is { Length: > 0 and <= 96 } && !direction.Contains('_') && !direction.Any(char.IsControl) &&
            !direction.Equals(action, StringComparison.OrdinalIgnoreCase) && direction is not "+" and not "-" and not "−"
            ? $"{action} ({direction}) {sign}" : $"{action} {sign}";
    }
}
