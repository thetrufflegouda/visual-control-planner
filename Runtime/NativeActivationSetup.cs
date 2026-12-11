namespace VisualControlsBinder.Runtime;

internal sealed class NativeActivationSetup(Func<bool> gameIsRunning)
{
    private readonly List<string> deferred = [];

    public bool CanApply(string step)
    {
        if (!gameIsRunning())
            return true;
        if (!deferred.Contains(step, StringComparer.Ordinal))
            deferred.Add(step);
        return false;
    }

    public string DeferredMessage => deferred.Count == 0 ? "" :
        $" Activate with the game closed to apply {string.Join(", ", deferred)}.";

    public void RequireClosed(string step)
    {
        if (!CanApply(step))
            throw new GameOpenedException(step);
    }

    public sealed class GameOpenedException(string step) : InvalidOperationException($"The game opened before applying {step}.");
}
