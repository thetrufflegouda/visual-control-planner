namespace VisualControlsBinder.Inputs;

internal static class LatchingInput
{
    public static readonly TimeSpan SettleInterval = TimeSpan.FromMilliseconds(300);

    public static IReadOnlyList<InputSignal> CandidatesAtRest(
        IReadOnlyCollection<InputSignal> presses, Func<InputSignal, bool> isHeld)
    {
        if (presses.Count < 2)
            return presses.ToArray();
        var held = presses.Where(isHeld).ToArray();
        return held.Length == 1 ? held : presses.ToArray();
    }
}
